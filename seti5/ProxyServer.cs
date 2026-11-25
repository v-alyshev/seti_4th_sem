using System.Net;
using System.Net.Sockets;
using seti5.Enums;

namespace seti5;

public class ProxyServer
{
    private const int Backlog = 100;
    private readonly IPAddress _address = IPAddress.Loopback;
    private readonly int _port;
    private Socket _listener;
    private Dictionary<Socket, Connection> _connections;
    private Dictionary<Socket, Connection> _targets;
    private DnsResolver _dns;
    
    public ProxyServer(int port, IPEndPoint? dnsServer = null)
    {
        _port = port;
        _connections = new Dictionary<Socket, Connection>();
        _targets = new Dictionary<Socket, Connection>();
        _listener = CreateListener();
        _dns = new DnsResolver(dnsServer);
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
        catch (SocketException e)
        {
            Console.WriteLine($"Ошибка при аццепте:{e.Message}");
            return;
        }
        
        clientSocket.Blocking = false;
        var connection = new Connection(clientSocket);
        
        _connections.Add(clientSocket, connection);
        Console.WriteLine($"Новый клиент с эндпоинтом: {clientSocket.RemoteEndPoint}");
    }
    
    public void Run()
    {
        while (true)
        {
            var readList = new List<Socket> {_listener, _dns.Socket};
            var writeList = new List<Socket>();
            foreach (var connectionsValue in  _connections.Values)
            {
                if (connectionsValue.WantsClientRead())
                {
                    readList.Add(connectionsValue.ClientSocket);
                }

                if (connectionsValue.WantsClientWrite())
                {
                    writeList.Add(connectionsValue.ClientSocket);
                }

                if (connectionsValue.WantsTargetRead())
                {
                    readList.Add(connectionsValue.TargetSocket!);
                }

                if (connectionsValue.WantsTargetWrite())
                {
                    writeList.Add(connectionsValue.TargetSocket!);
                }
            }
            
            Socket.Select(readList, writeList, null, _dns.GetTimeoutMicroseconds());

            foreach (var expired in _dns.TakeExpired())
            {
                Console.WriteLine("DNS: нет ответа после всех попыток");
                Fail(expired, Socks5Protocol.ReplyHostUnreachable);
            }

            if (readList.Contains(_listener))
            {
                AcceptClient();
            }

            if (readList.Contains(_dns.Socket))
            {
                OnDnsReadable();
            }
            
            foreach (var client in readList)
            {
                if (_connections.TryGetValue(client, out var connection))
                {
                    ReadFromClient(connection);
                }
                else if (_targets.TryGetValue(client, out connection))
                {
                    ReadFromTarget(connection);
                }
            }

            foreach (var socket in writeList)
            {
                if (_connections.TryGetValue(socket, out var connection))
                {
                    SendToClient(connection);
                }
                else if (_targets.TryGetValue(socket, out connection))
                {
                    if (connection.State == ConnectionState.Connecting)
                    {
                        FinishConnect(connection);
                    }
                    else
                    {
                        SendToTarget(connection);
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
                    Console.WriteLine("Версия не socks5 или пришел мусор");
                    CloseConnection(connection);
                    break;
                case ParseRes.NoRequiredMethod:
                    Console.WriteLine("Нет нужного метода (без лоигна, пароля)");
                    connection.ClientTargetBuffer.Consume(lenght);
                    QueueHelloAnswer(connection, Socks5Protocol.MethodNoAcceptable);
                    connection.State = ConnectionState.ClosingAfterReply;
                    break;
                case ParseRes.Succesfull:
                    Console.WriteLine("Приветствие принято");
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
                    Console.WriteLine("Версия не socks5 или пришел мусор");
                    CloseConnection(connection);
                    break;
                case ParseRes.UnsupportedCommand:
                    Console.WriteLine("Команда не поддерживается (нужен только CONNECT)");
                    Fail(connection, Socks5Protocol.ReplyCommandNotSupported);
                    break;
                case ParseRes.UnsupportedAddrType:
                    Console.WriteLine("Тип адреса не поддерживается (нужны IPv4 и домен)");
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

    private void QueueReply(Connection connection, byte code)
    {
        Span<byte> reply = stackalloc byte[10];
        int length = Socks5Protocol.WriteReply(reply, code);
        connection.TargetClientBufer.Write(reply[..length]);
    }

    private void StartRequest(Connection connection, ConnectRequest request)
    {
        connection.Port = request.Port;

        if (request.Address != null)
        {
            Console.WriteLine($"CONNECT {request.Address}:{request.Port}");
            StartConnect(connection, request.Address, request.Port);
            return;
        }

        Console.WriteLine($"CONNECT {request.Host}:{request.Port}");
        if (_dns.StartQuery(connection, request.Host!))
        {
            connection.State = ConnectionState.Resolving;
        }
        else
        {
            Console.WriteLine("Не удалось отправить DNS-запрос");
            Fail(connection, Socks5Protocol.ReplyHostUnreachable);
        }
    }

    private void OnDnsReadable()
    {
        if (!_dns.TryReceive(out var connection, out var address) || connection == null)
        {
            return;
        }

        if (connection.State != ConnectionState.Resolving)
        {
            return;
        }

        if (address == null)
        {
            Console.WriteLine("DNS: имя не разрешилось");
            Fail(connection, Socks5Protocol.ReplyHostUnreachable);
            return;
        }

        StartConnect(connection, address, connection.Port);
    }

    private void StartConnect(Connection connection, IPAddress address, int port)
    {
        var target = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        target.Blocking = false;
        connection.TargetSocket = target;
        _targets[target] = connection;
        connection.State = ConnectionState.Connecting;

        try
        {
            target.Connect(new IPEndPoint(address, port));
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
        {
        }
        catch (SocketException e)
        {
            Console.WriteLine($"Ошибка подключения: {e.SocketErrorCode}");
            Fail(connection, MapConnectError(e.SocketErrorCode));
        }
    }

    private void FinishConnect(Connection connection)
    {
        if (!connection.WantsTargetWrite())
        {
            return;
        }

        int err = (int)connection.TargetSocket!.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
        if (err != 0)
        {
            Console.WriteLine($"Ошибка подключения: {(SocketError)err}");
            Fail(connection, MapConnectError((SocketError)err));
            return;
        }

        QueueReply(connection, Socks5Protocol.ReplySucceeded);
        connection.State = ConnectionState.Relaying;
    }

    private static byte MapConnectError(SocketError error)
    {
        switch (error)
        {
            case SocketError.ConnectionRefused:
                return Socks5Protocol.ReplyConnectionRefused;
            case SocketError.HostUnreachable:
                return Socks5Protocol.ReplyHostUnreachable;
            case SocketError.NetworkUnreachable:
                return Socks5Protocol.ReplyNetworkUnreachable;
            case SocketError.TimedOut:
                return Socks5Protocol.ReplyTtlExpired;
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
                    connection.ClientTargetBuffer.Commit(num);
                    ProcessData(connection);
                    //Console.WriteLine($"Получено {num} байт");
                }
                else if (connection.State == ConnectionState.Relaying)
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
                Console.WriteLine($"Ошибка чтения: {errorCode}");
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
                Console.WriteLine($"Ошибка чтения: {errorCode}");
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
                Console.WriteLine($"Ошибка записи: {errorCode}");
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
                Console.WriteLine($"Ошибка записи: {errorCode}");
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
        catch (SocketException e)
        {
            Console.WriteLine($"Ошибка shutdown: {e.SocketErrorCode}");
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
        QueueReply(connection, code);
        connection.State = ConnectionState.ClosingAfterReply;
    }

    private void CloseTarget(Connection connection)
    {
        if (connection.TargetSocket == null)
        {
            return;
        }

        _targets.Remove(connection.TargetSocket);
        connection.TargetSocket.Close();
        connection.TargetSocket = null;
    }

    private void CloseConnection(Connection connection)
    {
        if (connection.State == ConnectionState.Closed)
        {
            return;
        }

        connection.State = ConnectionState.Closed;
        _dns.Cancel(connection);
        CloseTarget(connection);
        connection.ClientSocket.Close();
        _connections.Remove(connection.ClientSocket);
    }
}