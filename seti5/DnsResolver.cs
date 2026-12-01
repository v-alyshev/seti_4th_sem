using System.Net;
using System.Net.Sockets;
using System.Text;

namespace seti5;

public class DnsResolver
{
    private const int DnsPort = 53;
    private const long TimeoutMs = 2000;
    private const int MaxAttempts = 3;
    private const int MaxSendFailures = 3;
    private const int MaxPending = ushort.MaxValue + 1;
    private const int MaxNameLength = 253;
    private const int MaxPointerJumps = 16;
    private const int TypeA = 1;
    private const int TypeCname = 5;
    private const int ClassIn = 1;

    private readonly Dictionary<ushort, Pending> _pending = new();
    private readonly HashSet<ushort> _unsent = new();
    private readonly byte[] _recvBuffer = new byte[1500];

    private readonly record struct Pending(Connection Conn, string Host, long Deadline, int Attempt, int SendFailures);

    public Socket Socket { get; }

    public DnsResolver(IPEndPoint? server = null)
    {
        server ??= new IPEndPoint(FindNameServer(), DnsPort);
        Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        Socket.Connect(server);
        Socket.Blocking = false;
    }

    private static IPAddress FindNameServer()
    {
        try
        {
            foreach (string line in File.ReadLines("/etc/resolv.conf"))
            {
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && parts[0] == "nameserver"
                    && IPAddress.TryParse(parts[1], out var ip)
                    && ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    return ip;
                }
            }
        }
        catch (IOException e)
        {
            Console.WriteLine($"Не удалось прочитать /etc/resolv.conf: {e.Message}");
        }
        catch (UnauthorizedAccessException e)
        {
            Console.WriteLine($"Нет доступа к /etc/resolv.conf: {e.Message}");
        }

        throw new InvalidOperationException(
            "В системе не найден IPv4 DNS резолвер");
    }

    public bool StartQuery(Connection conn, string host)
    {
        if (_pending.Count >= MaxPending || !IsValidHost(host))
        {
            return false;
        }

        ushort id = (ushort)Random.Shared.Next(MaxPending);
        while (_pending.ContainsKey(id))
        {
            id++;
        }

        var pending = new Pending(conn, host, 0, 0, 0);
        if (!TrySend(id, pending, Environment.TickCount64))
        {
            return false;
        }

        conn.DnsId = id;
        return true;
    }

    private bool IsValidHost(string host)
    {
        Span<byte> packet = stackalloc byte[512];
        return BuildQuery(packet, 0, host) >= 0;
    }

    private SocketError SendQuery(ushort id, string host)
    {
        Span<byte> packet = stackalloc byte[512];
        int length = BuildQuery(packet, id, host);

        Socket.Send(packet[..length], SocketFlags.None, out SocketError error);
        return error;
    }

    private bool TrySend(ushort id, Pending pending, long now)
    {
        SocketError error = SendQuery(id, pending.Host);
        switch (error)
        {
            case SocketError.Success:
                _unsent.Remove(id);
                _pending[id] = pending with { Deadline = now + TimeoutMs, Attempt = pending.Attempt + 1 };
                return true;
            case SocketError.WouldBlock:
                if (_unsent.Add(id))
                {
                    _pending[id] = pending with { Deadline = now + TimeoutMs };
                }

                return true;
            default:
                _unsent.Remove(id);
                return RegisterSendFailure(id, pending, now);
        }
    }

    private bool RegisterSendFailure(ushort id, Pending pending, long now)
    {
        int failures = pending.SendFailures + 1;
        if (failures >= MaxSendFailures)
        {
            Remove(id);
            return false;
        }

        _pending[id] = pending with { Deadline = now + TimeoutMs, SendFailures = failures };
        return true;
    }

    private void Remove(ushort id)
    {
        _pending.Remove(id);
        _unsent.Remove(id);
    }

    public bool HasUnsent()
    {
        return _unsent.Count > 0;
    }

    public IReadOnlyList<Connection> FlushUnsent()
    {
        long now = Environment.TickCount64;
        var failed = new List<Connection>();
        foreach (ushort id in _unsent.ToArray())
        {
            var p = _pending[id];
            if (!TrySend(id, p, now))
            {
                failed.Add(p.Conn);
            }
            else if (_unsent.Contains(id))
            {
                break;
            }
        }

        return failed;
    }

    public void ClearSocketError()
    {
        Socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error);
    }

    public void Cancel(Connection conn)
    {
        if (_pending.TryGetValue(conn.DnsId, out var p) && p.Conn == conn)
        {
            Remove(conn.DnsId);
        }
    }

    public bool TryReceive(out Connection? conn, out IPAddress? address)
    {
        conn = null;
        address = null;

        int n = Socket.Receive(_recvBuffer, SocketFlags.None, out SocketError error);
        if (error != SocketError.Success || n < 12)
        {
            return false;
        }

        var msg = new ReadOnlySpan<byte>(_recvBuffer, 0, n);
        ushort id = (ushort)((msg[0] << 8) | msg[1]);
        int flags = (msg[2] << 8) | msg[3];

        bool isResponse = (flags & 0x8000) != 0;
        if (!isResponse || !_pending.TryGetValue(id, out var pending))
        {
            return false;
        }

        if (!MatchesQuestion(msg, pending.Host, out int answersPos))
        {
            return false;
        }

        Remove(id);
        conn = pending.Conn;

        int rcode = flags & 0x000F;
        if (rcode == 0)
        {
            address = ParseARecord(msg, pending.Host, answersPos);
        }

        return true;
    }

    public int GetTimeoutMicroseconds()
    {
        if (_pending.Count == 0)
        {
            return -1;
        }

        long earliest = long.MaxValue;
        foreach (var p in _pending.Values)
        {
            earliest = Math.Min(earliest, p.Deadline);
        }

        long ms = Math.Max(0, earliest - Environment.TickCount64);
        return (int)(ms * 1000);
    }

    public IReadOnlyList<Connection> TakeExpired()
    {
        if (_pending.Count == 0)
        {
            return Array.Empty<Connection>();
        }

        long now = Environment.TickCount64;
        var expiredIds = new List<ushort>();
        foreach (var (id, p) in _pending)
        {
            if (p.Deadline <= now)
            {
                expiredIds.Add(id);
            }
        }

        var failed = new List<Connection>();
        foreach (ushort id in expiredIds)
        {
            var p = _pending[id];
            bool alive;
            if (_unsent.Contains(id))
            {
                alive = RegisterSendFailure(id, p, now);
            }
            else if (p.Attempt < MaxAttempts)
            {
                alive = TrySend(id, p, now);
            }
            else
            {
                Remove(id);
                alive = false;
            }

            if (!alive)
            {
                failed.Add(p.Conn);
            }
        }

        return failed;
    }

    private static int BuildQuery(Span<byte> p, ushort id, string host)
    {
        host = host.TrimEnd('.');
        if (host.Length == 0 || host.Length > 253)
        {
            return -1;
        }

        p[0] = (byte)(id >> 8);
        p[1] = (byte)id;
        p[2] = 0x01;
        p[3] = 0x00;
        p[4] = 0x00;
        p[5] = 0x01;
        p[6..12].Clear();

        int pos = 12;
        foreach (string label in host.Split('.'))
        {
            if (label.Length == 0 || label.Length > 63)
            {
                return -1;
            }

            p[pos++] = (byte)label.Length;
            foreach (char ch in label)
            {
                if (ch > 127)
                {
                    return -1;
                }

                p[pos++] = (byte)ch;
            }
        }

        p[pos++] = 0;
        p[pos++] = 0x00;
        p[pos++] = 0x01;
        p[pos++] = 0x00;
        p[pos++] = 0x01;
        return pos;
    }

    private static bool MatchesQuestion(ReadOnlySpan<byte> m, string host, out int pos)
    {
        pos = 12;

        int qdCount = (m[4] << 8) | m[5];
        if (qdCount != 1)
        {
            return false;
        }

        if (!TryReadName(m, ref pos, out string name) || pos + 4 > m.Length)
        {
            return false;
        }

        int type = (m[pos] << 8) | m[pos + 1];
        int cls = (m[pos + 2] << 8) | m[pos + 3];
        pos += 4;

        return type == TypeA && cls == ClassIn && SameName(name, host.TrimEnd('.'));
    }

    private static IPAddress? ParseARecord(ReadOnlySpan<byte> m, string host, int pos)
    {
        int anCount = (m[6] << 8) | m[7];
        var addresses = new List<(string Owner, IPAddress Address)>();
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < anCount; i++)
        {
            if (!TryReadName(m, ref pos, out string owner) || pos + 10 > m.Length)
            {
                break;
            }

            int type = (m[pos] << 8) | m[pos + 1];
            int cls = (m[pos + 2] << 8) | m[pos + 3];
            int rdLength = (m[pos + 8] << 8) | m[pos + 9];
            pos += 10;

            if (pos + rdLength > m.Length)
            {
                break;
            }

            if (cls == ClassIn && type == TypeA && rdLength == 4)
            {
                addresses.Add((owner, new IPAddress(m.Slice(pos, 4))));
            }
            else if (cls == ClassIn && type == TypeCname)
            {
                int dataPos = pos;
                if (TryReadName(m, ref dataPos, out string target) && dataPos == pos + rdLength)
                {
                    aliases[owner] = target;
                }
            }

            pos += rdLength;
        }

        string current = host.TrimEnd('.');
        for (int step = 0; step <= aliases.Count; step++)
        {
            foreach (var (owner, address) in addresses)
            {
                if (SameName(owner, current))
                {
                    return address;
                }
            }

            if (!aliases.TryGetValue(current, out string? next))
            {
                break;
            }

            current = next;
        }

        return null;
    }

    private static bool SameName(string left, string right)
    {
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadName(ReadOnlySpan<byte> m, ref int pos, out string name)
    {
        name = string.Empty;
        var builder = new StringBuilder();
        int current = pos;
        int end = -1;
        int jumps = 0;

        while (true)
        {
            if (current >= m.Length)
            {
                return false;
            }

            byte b = m[current];
            if (b == 0)
            {
                break;
            }

            if ((b & 0xC0) == 0xC0)
            {
                if (current + 1 >= m.Length || ++jumps > MaxPointerJumps)
                {
                    return false;
                }

                if (end < 0)
                {
                    end = current + 2;
                }

                current = ((b & 0x3F) << 8) | m[current + 1];
                continue;
            }

            if ((b & 0xC0) != 0 || current + 1 + b > m.Length)
            {
                return false;
            }

            ReadOnlySpan<byte> label = m.Slice(current + 1, b);
            if (label.Contains((byte)'.'))
            {
                return false;
            }

            if (builder.Length > 0)
            {
                builder.Append('.');
            }

            builder.Append(Encoding.Latin1.GetString(label));
            if (builder.Length > MaxNameLength)
            {
                return false;
            }

            current += 1 + b;
        }

        pos = end < 0 ? current + 1 : end;
        name = builder.ToString();
        return true;
    }
}