namespace seti5.Enums;

public enum ConnectionState
{
    HelloWait,
    RequestWait,
    Resolving,
    Connecting,
    Relaying,
    UdpAssociated,
    ClosingAfterReply,
    Closed
}