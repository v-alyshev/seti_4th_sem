using System.Net.Sockets;
using seti5.Enums;

namespace seti5;

public class Connection(Socket socket)
{
    public readonly Socket ClientSocket = socket;
    public Socket? TargetSocket;
    public UdpAssociation? Udp;
    private const int Capacity = 16 * 1024; 
    public RingBuffer ClientTargetBuffer = new RingBuffer(Capacity);
    public RingBuffer TargetClientBufer = new RingBuffer(Capacity);
    public ConnectionState State = ConnectionState.HelloWait;

    public bool ClientReadClosed;
    public bool TargetReadClosed;
    public bool ClientWriteShutdown;
    public bool TargetWriteShutdown;

    public int Port;
    public ushort DnsId;

    public bool WantsClientRead()
    {
        switch (State)
        {
            case ConnectionState.HelloWait:
            case ConnectionState.RequestWait:
                return !ClientTargetBuffer.IsFull();
            case ConnectionState.Resolving:
            case ConnectionState.Connecting:
            case ConnectionState.Relaying:
                return !ClientReadClosed && !ClientTargetBuffer.IsFull();
            case ConnectionState.UdpAssociated:
                return true;
            default:
                return false;
        }
    }

    public bool WantsClientWrite()
    {
        return State != ConnectionState.Closed && !TargetClientBufer.IsEmpty();
    }

    public bool WantsTargetRead()
    {
        return State == ConnectionState.Relaying && !TargetReadClosed && !TargetClientBufer.IsFull();
    }

    public bool WantsTargetWrite()
    {
        return State == ConnectionState.Connecting
               || (State == ConnectionState.Relaying && !ClientTargetBuffer.IsEmpty());
    }
}