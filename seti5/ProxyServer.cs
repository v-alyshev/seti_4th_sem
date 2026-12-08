using System.Net;
using System.Net.Sockets;
using seti5.Enums;

namespace seti5;

public class ProxyServer
{
    private const int Backlog = 100;
    private const long AcceptPauseMs = 1000;
    private const long HandshakeTimeoutMs = 10000;
    private const long ConnectTimeoutMs = 15000;
    private const int MaxUdpPayload = 65535;
    private const int MaxDatagramsPerRead = 32;
    private const long UdpCacheMs = 30000;
    private readonly IPAddress _address = IPAddress.Loopback;
    private readonly int _port;
    private Socket _listener;
    private Dictionary<Socket, Connection> _connections;
    private Dictionary<Socket, Connection> _targets;
    private Dictionary<Socket, Connection> _udpSockets;
    private DnsResolver _dns;
    private readonly TimeoutQueue _handshakeTimeouts = new(HandshakeTimeoutMs);
    private readonly TimeoutQueue _connectTimeouts = new(ConnectTimeoutMs);
    private long _acceptResumeAt;
    private readonly byte[] _udpBuffer = new byte[Socks5Protocol.Ipv4DatagramHeaderLength + MaxUdpPayload];

    private readonly HashSet<Socket> _readInterest = new();
    private readonly HashSet<Socket> _writeInterest = new();
    private readonly HashSet<Socket> _errorInterest = new();
    private readonly List<Socket> _readList = new();
    private readonly List<Socket> _writeList = new();
    private readonly List<Socket> _errorList = new();
    
    public ProxyServer(int port, IPEndPoint? dnsServer = null)
    {
        _port = port;
        _connections = new Dictionary<Socket, Connection>();
        _targets = new Dictionary<Socket, Connection>();
        _udpSockets = new Dictionary<Socket, Connection>();
        _listener = CreateListener();
        _dns = new DnsResolver(dnsServer);
        _readInterest.Add(_listener);
        _readInterest.Add(_dns.Socket);
        _errorInterest.Add(_dns.Socket);
    }

    private Socket CreateListener()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Blocking = false;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

        var endPoint = new IPEndPoint(_address, _port);
        socket.Bind(endPoint);
        socket.Listen(Backlog);
        return socket;
    }

    private void AcceptClient()
    {
        Socket clientSocket;
        try
        {
            clientSocket = _listener.Accept();
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.WouldBlock
                                            or SocketError.Interrupted or SocketError.ConnectionAborted)
        {
            return;
        }
        catch (SocketException)
        {
            PauseAccept();
            return;
        }

        try
        {
            clientSocket.Blocking = false;
            var connection = new Connection(clientSocket);

            _connections.Add(clientSocket, connection);
            _handshakeTimeouts.Add(connection);
            UpdateInterest(connection);
        }
        catch (Exception)
        {
            clientSocket.Close();
        }
    }

    private void PauseAccept()
    {
        _acceptResumeAt = Environment.TickCount64 + AcceptPauseMs;
        _readInterest.Remove(_listener);
    }

    private void ResumeAccept()
    {
        _acceptResumeAt = 0;
        _readInterest.Add(_listener);
    }

    private int GetSelectTimeoutMicroseconds()
    {
        int timeout = _dns.GetTimeoutMicroseconds();
        timeout = MinTimeout(timeout, _handshakeTimeouts.GetTimeoutMicroseconds());
        timeout = MinTimeout(timeout, _connectTimeouts.GetTimeoutMicroseconds());

        if (_acceptResumeAt != 0)
        {
            long ms = Math.Max(0, _acceptResumeAt - Environment.TickCount64);
            timeout = MinTimeout(timeout, (int)(ms * 1000));
        }

        return timeout;
    }

    private static int MinTimeout(int left, int right)
    {
        if (left < 0)
        {
            return right;
        }

        if (right < 0)
        {
            return left;
        }

        return Math.Min(left, right);
    }

    private static void SetInterest(HashSet<Socket> interest, Socket socket, bool wanted)
    {
        if (wanted)
        {
            interest.Add(socket);
        }
        else
        {
            interest.Remove(socket);
        }
    }

    private void UpdateInterest(Connection connection)
    {
        if (connection.State == ConnectionState.Closed)
        {
            return;
        }

        SetInterest(_readInterest, connection.ClientSocket, connection.WantsClientRead());
        SetInterest(_writeInterest, connection.ClientSocket, connection.WantsClientWrite());

        if (connection.TargetSocket != null)
        {
            SetInterest(_readInterest, connection.TargetSocket, connection.WantsTargetRead());
            SetInterest(_writeInterest, connection.TargetSocket, connection.WantsTargetWrite());
            SetInterest(_errorInterest, connection.TargetSocket, connection.State == ConnectionState.Connecting);
        }

        if (connection.Udp != null)
        {
            SetInterest(_readInterest, connection.Udp.Socket, connection.State == ConnectionState.UdpAssociated);
        }
    }

    private void RemoveInterest(Socket socket)
    {
        _readInterest.Remove(socket);
        _writeInterest.Remove(socket);
        _errorInterest.Remove(socket);
    }

    private static void FillList(List<Socket> list, HashSet<Socket> interest)
    {
        list.Clear();
        list.AddRange(interest);
    }

    private void Handle(Connection connection, Action<Connection> handler)
    {
        try
        {
            handler(connection);
        }
        catch (Exception)
        {
            CloseConnection(connection);
        }

        UpdateInterest(connection);
    }

    private void FailConnect(Connection connection)
    {
        Fail(connection, Socks5Protocol.ReplyHostUnreachable);
    }

    private void FailResolve(Connection connection)
    {
        if (connection.State == ConnectionState.UdpAssociated)
        {
            DropPendingDatagram(connection.Udp!);
            return;
        }

        Fail(connection, Socks5Protocol.ReplyHostUnreachable);
    }

    public void Run()
    {
        while (true)
        {
            if (_acceptResumeAt != 0 && Environment.TickCount64 >= _acceptResumeAt)
            {
                ResumeAccept();
            }

            SetInterest(_writeInterest, _dns.Socket, _dns.HasUnsent());
            FillList(_readList, _readInterest);
            FillList(_writeList, _writeInterest);
            FillList(_errorList, _errorInterest);

            Socket.Select(_readList, _writeList, _errorList, GetSelectTimeoutMicroseconds());

            foreach (var socket in _errorList)
            {
                if (socket == _dns.Socket)
                {
                    _dns.ClearSocketError();
                }
                else if (_targets.TryGetValue(socket, out var connection))
                {
                    Handle(connection, FinishConnect);
                }
            }

            foreach (var expired in _dns.TakeExpired())
            {
                Handle(expired, FailResolve);
            }

            foreach (var expired in _handshakeTimeouts.TakeExpired())
            {
                Handle(expired, CloseConnection);
            }

            foreach (var expired in _connectTimeouts.TakeExpired())
            {
                Handle(expired, FailConnect);
            }

            if (_readList.Contains(_listener))
            {
                AcceptClient();
            }

            if (_readList.Contains(_dns.Socket))
            {
                OnDnsReadable();
            }

            if (_writeList.Contains(_dns.Socket))
            {
                foreach (var failed in _dns.FlushUnsent())
                {
                    Handle(failed, FailResolve);
                }
            }
            
            foreach (var client in _readList)
            {
                if (_connections.TryGetValue(client, out var connection))
                {
                    Handle(connection, ReadFromClient);
                }
                else if (_targets.TryGetValue(client, out connection))
                {
                    Handle(connection, ReadFromTarget);
                }
                else if (_udpSockets.TryGetValue(client, out connection))
                {
                    Handle(connection, ReadFromUdp);
                }
            }

            foreach (var socket in _writeList)
            {
                if (_connections.TryGetValue(socket, out var connection))
                {
                    Handle(connection, SendToClient);
                }
                else if (_targets.TryGetValue(socket, out connection))
                {
                    if (connection.State == ConnectionState.Connecting)
                    {
                        Handle(connection, FinishConnect);
                    }
                    else
                    {
                        Handle(connection, SendToTarget);
                    }
                }
            }
        }
    }

    private void ProcessData(Connection connection)
    {
        if (connection.State == ConnectionState.HelloWait)
        {
            ParseRes res = Socks5Protocol.Parse(
                connection.ClientTargetBuffer.GetReadSpan(), out int lenght);

            switch (res)
            {
                case ParseRes.NeedMoreData:
                    break;
                case ParseRes.Invalid:
                    CloseConnection(connection);
                    break;
                case ParseRes.NoRequiredMethod:
                    connection.ClientTargetBuffer.Consume(lenght);
                    QueueHelloAnswer(connection, Socks5Protocol.MethodNoAcceptable);
                    connection.State = ConnectionState.ClosingAfterReply;
                    _handshakeTimeouts.Add(connection);
                    break;
                case ParseRes.Succesfull:
                    connection.ClientTargetBuffer.Consume(lenght);
                    connection.State = ConnectionState.RequestWait;
                    QueueHelloAnswer(connection, Socks5Protocol.RequiredMethod);
                    ProcessData(connection);
                    break;
            }
        }
        else if (connection.State == ConnectionState.RequestWait)
        {
            ParseRes res = Socks5Protocol.ParseRequest(
                connection.ClientTargetBuffer.GetReadSpan(), out ConnectRequest request, out int lenght);

            switch (res)
            {
                case ParseRes.NeedMoreData:
                    break;
                case ParseRes.Invalid:
                    CloseConnection(connection);
                    break;
                case ParseRes.UnsupportedCommand:
                    Fail(connection, Socks5Protocol.ReplyCommandNotSupported);
                    break;
                case ParseRes.UnsupportedAddrType:
                    Fail(connection, Socks5Protocol.ReplyAddressTypeNotSupported);
                    break;
                case ParseRes.Succesfull:
                    connection.ClientTargetBuffer.Consume(lenght);
                    StartRequest(connection, request);
                    break;
            }
        }
    }

    private void QueueHelloAnswer(Connection connection, byte method)
    {
        Span<byte> answer = stackalloc byte[2];
        int length = Socks5Protocol.WriteAnswer(answer, method);
        connection.TargetClientBufer.Write(answer[..length]);
    }

    private void QueueReply(Connection connection, byte code, IPEndPoint? boundEndPoint = null)
    {
        Span<byte> reply = stackalloc byte[10];
        int length = Socks5Protocol.WriteReply(reply, code, boundEndPoint);
        connection.TargetClientBufer.Write(reply[..length]);
    }

    private void StartRequest(Connection connection, ConnectRequest request)
    {
        _handshakeTimeouts.Remove(connection);

        if (request.Command == Socks5Protocol.CmdUdpAssociate)
        {
            StartUdpAssociate(connection, request);
            return;
        }

        connection.Port = request.Port;

        if (request.Address != null)
        {
            StartConnect(connection, request.Address, request.Port);
            return;
        }

        if (_dns.StartQuery(connection, request.Host!))
        {
            connection.State = ConnectionState.Resolving;
        }
        else
        {
            Fail(connection, Socks5Protocol.ReplyHostUnreachable);
        }
    }

    private void StartUdpAssociate(Connection connection, ConnectRequest request)
    {
        var clientEndPoint = (IPEndPoint)connection.ClientSocket.RemoteEndPoint!;
        var localEndPoint = (IPEndPoint)connection.ClientSocket.LocalEndPoint!;

        try
        {
            var relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            connection.Udp = new UdpAssociation(relay, clientEndPoint.Address, request.Port);
            _udpSockets[relay] = connection;
            relay.Blocking = false;
            relay.Bind(new IPEndPoint(IPAddress.Any, 0));

            var relayEndPoint = (IPEndPoint)relay.LocalEndPoint!;
            QueueReply(connection, Socks5Protocol.ReplySucceeded,
                new IPEndPoint(localEndPoint.Address, relayEndPoint.Port));
        }
        catch (SocketException)
        {
            Fail(connection, Socks5Protocol.ReplyGeneralFailure);
            return;
        }

        connection.ClientTargetBuffer.Clear();
        connection.State = ConnectionState.UdpAssociated;
    }

    private void ReadFromUdp(Connection connection)
    {
        var udp = connection.Udp;
        if (connection.State != ConnectionState.UdpAssociated || udp == null)
        {
            return;
        }

        for (int i = 0; i < MaxDatagramsPerRead; i++)
        {
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            int num;
            try
            {
                num = udp.Socket.ReceiveFrom(_udpBuffer, Socks5Protocol.Ipv4DatagramHeaderLength,
                    MaxUdpPayload, SocketFlags.None, ref remote);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
            {
                return;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset
                                                or SocketError.MessageSize or SocketError.Interrupted)
            {
                continue;
            }

            var from = (IPEndPoint)remote;
            if (from.Address.Equals(udp.ClientAddress) && (udp.ClientPort == 0 || from.Port == udp.ClientPort))
            {
                OnClientDatagram(connection, udp, from, num);
            }
            else
            {
                OnRemoteDatagram(udp, from, num);
            }
        }
    }

    private void OnClientDatagram(Connection connection, UdpAssociation udp, IPEndPoint from, int num)
    {
        var data = new ReadOnlySpan<byte>(_udpBuffer, Socks5Protocol.Ipv4DatagramHeaderLength, num);
        if (!Socks5Protocol.ParseDatagram(data, out DatagramHeader header))
        {
            return;
        }

        if (udp.ClientPort == 0)
        {
            udp.ClientPort = from.Port;
        }

        ReadOnlySpan<byte> payload = data[header.Length..];
        if (header.Address != null)
        {
            SendDatagram(udp.Socket, payload, new IPEndPoint(header.Address, header.Port));
            return;
        }

        string host = header.Host!;
        if (udp.CacheAddress != null && string.Equals(udp.CacheHost, host, StringComparison.OrdinalIgnoreCase)
                                     && Environment.TickCount64 < udp.CacheUntil)
        {
            SendDatagram(udp.Socket, payload, new IPEndPoint(udp.CacheAddress, header.Port));
            return;
        }

        if (udp.PendingHost != null || !_dns.StartQuery(connection, host))
        {
            return;
        }

        udp.PendingHost = host;
        udp.PendingPort = header.Port;
        udp.PendingPayload = payload.ToArray();
    }

    private void OnRemoteDatagram(UdpAssociation udp, IPEndPoint from, int num)
    {
        if (udp.ClientPort == 0)
        {
            return;
        }

        int headerLength = Socks5Protocol.WriteDatagramHeader(
            new Span<byte>(_udpBuffer, 0, Socks5Protocol.Ipv4DatagramHeaderLength), from);
        SendDatagram(udp.Socket, new ReadOnlySpan<byte>(_udpBuffer, 0, headerLength + num),
            new IPEndPoint(udp.ClientAddress, udp.ClientPort));
    }

    private void OnUdpResolved(Connection connection, IPAddress? address)
    {
        var udp = connection.Udp!;
        byte[]? payload = udp.PendingPayload;
        string? host = udp.PendingHost;
        DropPendingDatagram(udp);

        if (address == null || payload == null || host == null)
        {
            return;
        }

        udp.CacheHost = host;
        udp.CacheAddress = address;
        udp.CacheUntil = Environment.TickCount64 + UdpCacheMs;
        SendDatagram(udp.Socket, payload, new IPEndPoint(address, udp.PendingPort));
    }

    private static void DropPendingDatagram(UdpAssociation udp)
    {
        udp.PendingPayload = null;
        udp.PendingHost = null;
    }

    private static void SendDatagram(Socket socket, ReadOnlySpan<byte> data, IPEndPoint destination)
    {
        try
        {
            socket.SendTo(data, SocketFlags.None, destination);
        }
        catch (SocketException)
        {
        }
    }

    private void OnDnsReadable()
    {
        if (!_dns.TryReceive(out var connection, out var address) || connection == null)
        {
            return;
        }

        try
        {
            OnResolved(connection, address);
        }
        catch (Exception)
        {
            CloseConnection(connection);
        }

        UpdateInterest(connection);
    }

    private void OnResolved(Connection connection, IPAddress? address)
    {
        if (connection.State == ConnectionState.UdpAssociated)
        {
            OnUdpResolved(connection, address);
            return;
        }

        if (connection.State != ConnectionState.Resolving)
        {
            return;
        }

        if (address == null)
        {
            Fail(connection, Socks5Protocol.ReplyHostUnreachable);
            return;
        }

        StartConnect(connection, address, connection.Port);
    }

    private void StartConnect(Connection connection, IPAddress address, int port)
    {
        try
        {
            var target = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            connection.TargetSocket = target;
            _targets[target] = connection;
            target.Blocking = false;
            connection.State = ConnectionState.Connecting;
            _connectTimeouts.Add(connection);

            target.Connect(new IPEndPoint(address, port));
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
        {
        }
        catch (SocketException e)
        {
            Fail(connection, MapConnectError(e.SocketErrorCode));
        }
    }

    private void FinishConnect(Connection connection)
    {
        if (connection.State != ConnectionState.Connecting)
        {
            return;
        }

        _connectTimeouts.Remove(connection);

        int err = (int)connection.TargetSocket!.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
        if (err != 0)
        {
            Fail(connection, MapConnectError((SocketError)err));
            return;
        }

        var boundEndPoint = (IPEndPoint?)connection.TargetSocket.LocalEndPoint;
        QueueReply(connection, Socks5Protocol.ReplySucceeded, boundEndPoint);
        connection.State = ConnectionState.Relaying;
        UpdateRelay(connection);
    }

    private static byte MapConnectError(SocketError error)
    {
        switch (error)
        {
            case SocketError.ConnectionRefused:
                return Socks5Protocol.ReplyConnectionRefused;
            case SocketError.HostUnreachable:
            case SocketError.TimedOut:
                return Socks5Protocol.ReplyHostUnreachable;
            case SocketError.NetworkUnreachable:
                return Socks5Protocol.ReplyNetworkUnreachable;
            default:
                return Socks5Protocol.ReplyGeneralFailure;
        }
    }

    private void ReadFromClient(Connection connection)
    {
        if (!connection.WantsClientRead())
        {
            return;
        }

        Span<byte> writeSpan = connection.ClientTargetBuffer.GetWriteSpan();
        int num = connection.ClientSocket.Receive(writeSpan, SocketFlags.None, out SocketError errorCode);

        switch (errorCode)
        {
            case SocketError.Success:
                if (num > 0)
                {
                    if (connection.State != ConnectionState.UdpAssociated)
                    {
                        connection.ClientTargetBuffer.Commit(num);
                        ProcessData(connection);
                    }
                }
                else if (connection.State is ConnectionState.Resolving or ConnectionState.Connecting
                         or ConnectionState.Relaying)
                {
                    connection.ClientReadClosed = true;
                    UpdateRelay(connection);
                }
                else
                {
                    CloseConnection(connection);
                }

                break;
            case SocketError.WouldBlock:
                break;
            default:
                CloseConnection(connection);
                break;
        }
    }

    private void ReadFromTarget(Connection connection)
    {
        if (!connection.WantsTargetRead())
        {
            return;
        }

        Span<byte> writeSpan = connection.TargetClientBufer.GetWriteSpan();
        int num = connection.TargetSocket!.Receive(writeSpan, SocketFlags.None, out SocketError errorCode);

        switch (errorCode)
        {
            case SocketError.Success:
                if (num > 0)
                {
                    connection.TargetClientBufer.Commit(num);
                }
                else
                {
                    connection.TargetReadClosed = true;
                    UpdateRelay(connection);
                }

                break;
            case SocketError.WouldBlock:
                break;
            default:
                CloseConnection(connection);
                break;
        }
    }

    private void SendToClient(Connection connection)
    {
        if (!connection.WantsClientWrite())
        {
            return;
        }

        ReadOnlySpan<byte> readSpan = connection.TargetClientBufer.GetReadSpan();
        int num = connection.ClientSocket.Send(readSpan, SocketFlags.None, out SocketError errorCode);

        switch (errorCode)
        {
            case SocketError.Success:
                connection.TargetClientBufer.Consume(num);
                break;
            case SocketError.WouldBlock:
                break;
            default:
                CloseConnection(connection);
                return;
        }

        if (connection.State == ConnectionState.ClosingAfterReply && connection.TargetClientBufer.IsEmpty())
        {
            CloseConnection(connection);
        }
        else
        {
            UpdateRelay(connection);
        }
    }

    private void SendToTarget(Connection connection)
    {
        if (!connection.WantsTargetWrite())
        {
            return;
        }

        ReadOnlySpan<byte> readSpan = connection.ClientTargetBuffer.GetReadSpan();
        int num = connection.TargetSocket!.Send(readSpan, SocketFlags.None, out SocketError errorCode);

        switch (errorCode)
        {
            case SocketError.Success:
                connection.ClientTargetBuffer.Consume(num);
                break;
            case SocketError.WouldBlock:
                break;
            default:
                CloseConnection(connection);
                return;
        }

        UpdateRelay(connection);
    }

    private void UpdateRelay(Connection connection)
    {
        if (connection.State != ConnectionState.Relaying)
        {
            return;
        }

        try
        {
            if (connection.ClientReadClosed && connection.ClientTargetBuffer.IsEmpty()
                                            && !connection.TargetWriteShutdown)
            {
                connection.TargetSocket!.Shutdown(SocketShutdown.Send);
                connection.TargetWriteShutdown = true;
            }

            if (connection.TargetReadClosed && connection.TargetClientBufer.IsEmpty()
                                            && !connection.ClientWriteShutdown)
            {
                connection.ClientSocket.Shutdown(SocketShutdown.Send);
                connection.ClientWriteShutdown = true;
            }
        }
        catch (SocketException)
        {
            CloseConnection(connection);
            return;
        }

        if (connection.ClientReadClosed && connection.TargetReadClosed
                                        && connection.ClientTargetBuffer.IsEmpty()
                                        && connection.TargetClientBufer.IsEmpty())
        {
            CloseConnection(connection);
        }
    }

    private void Fail(Connection connection, byte code)
    {
        if (connection.State == ConnectionState.Closed)
        {
            return;
        }

        _dns.Cancel(connection);
        CloseTarget(connection);
        CloseUdp(connection);
        _connectTimeouts.Remove(connection);
        QueueReply(connection, code);
        connection.State = ConnectionState.ClosingAfterReply;
        _handshakeTimeouts.Add(connection);
    }

    private void CloseTarget(Connection connection)
    {
        if (connection.TargetSocket == null)
        {
            return;
        }

        RemoveInterest(connection.TargetSocket);
        _targets.Remove(connection.TargetSocket);
        connection.TargetSocket.Close();
        connection.TargetSocket = null;
    }

    private void CloseUdp(Connection connection)
    {
        if (connection.Udp == null)
        {
            return;
        }

        RemoveInterest(connection.Udp.Socket);
        _udpSockets.Remove(connection.Udp.Socket);
        connection.Udp.Socket.Close();
        connection.Udp = null;
    }

    private void CloseConnection(Connection connection)
    {
        if (connection.State == ConnectionState.Closed)
        {
            return;
        }

        connection.State = ConnectionState.Closed;
        _handshakeTimeouts.Remove(connection);
        _connectTimeouts.Remove(connection);
        _dns.Cancel(connection);
        CloseTarget(connection);
        CloseUdp(connection);
        RemoveInterest(connection.ClientSocket);
        connection.ClientSocket.Close();
        _connections.Remove(connection.ClientSocket);

        if (_acceptResumeAt != 0)
        {
            ResumeAccept();
        }
    }
}