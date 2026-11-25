using System.Net;
using System.Net.Sockets;

namespace seti5;

public class DnsResolver
{
    private const int DnsPort = 53;
    private const long TimeoutMs = 2000;
    private const int MaxAttempts = 3;

    private readonly Dictionary<ushort, Pending> _pending = new();
    private readonly byte[] _recvBuffer = new byte[1500];

    private readonly record struct Pending(Connection Conn, string Host, long Deadline, int Attempt);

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

        return IPAddress.Parse("8.8.8.8");
    }

    public bool StartQuery(Connection conn, string host)
    {
        ushort id = (ushort)Random.Shared.Next(0x10000);
        while (_pending.ContainsKey(id))
        {
            id = (ushort)Random.Shared.Next(0x10000);
        }

        if (!SendQuery(id, host))
        {
            return false;
        }

        _pending[id] = new Pending(conn, host, Environment.TickCount64 + TimeoutMs, 1);
        conn.DnsId = id;
        return true;
    }

    private bool SendQuery(ushort id, string host)
    {
        Span<byte> packet = stackalloc byte[512];
        int length = BuildQuery(packet, id, host);
        if (length < 0)
        {
            return false;
        }

        Socket.Send(packet[..length], SocketFlags.None, out SocketError error);
        return error == SocketError.Success;
    }

    public void Cancel(Connection conn)
    {
        if (_pending.TryGetValue(conn.DnsId, out var p) && p.Conn == conn)
        {
            _pending.Remove(conn.DnsId);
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

        _pending.Remove(id);
        conn = pending.Conn;

        int rcode = flags & 0x000F;
        if (rcode == 0)
        {
            address = ParseFirstARecord(msg);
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
            if (p.Attempt < MaxAttempts)
            {
                SendQuery(id, p.Host);
                _pending[id] = p with { Deadline = now + TimeoutMs, Attempt = p.Attempt + 1 };
                Console.WriteLine($"DNS: повтор запроса {p.Host}, попытка {p.Attempt + 1}/{MaxAttempts}");
            }
            else
            {
                _pending.Remove(id);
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

    private static IPAddress? ParseFirstARecord(ReadOnlySpan<byte> m)
    {
        int qdCount = (m[4] << 8) | m[5];
        int anCount = (m[6] << 8) | m[7];
        int pos = 12;

        for (int i = 0; i < qdCount; i++)
        {
            pos = SkipName(m, pos);
            if (pos < 0 || pos + 4 > m.Length)
            {
                return null;
            }

            pos += 4;
        }

        for (int i = 0; i < anCount; i++)
        {
            pos = SkipName(m, pos);
            if (pos < 0 || pos + 10 > m.Length)
            {
                return null;
            }

            int type = (m[pos] << 8) | m[pos + 1];
            int cls = (m[pos + 2] << 8) | m[pos + 3];
            int rdLength = (m[pos + 8] << 8) | m[pos + 9];
            pos += 10;

            if (pos + rdLength > m.Length)
            {
                return null;
            }

            if (type == 1 && cls == 1 && rdLength == 4)
            {
                return new IPAddress(m.Slice(pos, 4));
            }

            pos += rdLength;
        }

        return null;
    }

    private static int SkipName(ReadOnlySpan<byte> m, int pos)
    {
        while (true)
        {
            if (pos >= m.Length)
            {
                return -1;
            }

            byte b = m[pos];
            if (b == 0)
            {
                return pos + 1;
            }

            if ((b & 0xC0) == 0xC0)
            {
                return pos + 2 <= m.Length ? pos + 2 : -1;
            }

            if ((b & 0xC0) != 0)
            {
                return -1;
            }

            pos += 1 + b;
        }
    }
}