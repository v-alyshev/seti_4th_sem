using System.Net;
using System.Net.Sockets;

namespace seti5;

public class UdpAssociation(Socket socket, IPAddress clientAddress, int clientPort)
{
    public readonly Socket Socket = socket;
    public readonly IPAddress ClientAddress = clientAddress;
    public int ClientPort = clientPort;

    public byte[]? PendingPayload;
    public string? PendingHost;
    public int PendingPort;

    public string? CacheHost;
    public IPAddress? CacheAddress;
    public long CacheUntil;
}