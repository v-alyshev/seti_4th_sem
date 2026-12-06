using System.Net;
using System.Text;
using seti5.Enums;

namespace seti5;

public readonly record struct ConnectRequest(byte Command, IPAddress? Address, string? Host, int Port);

public readonly record struct DatagramHeader(IPAddress? Address, string? Host, int Port, int Length);

public class Socks5Protocol
{
    private const byte ProtocolVersion = 0x05;
    public const byte RequiredMethod = 0x00;
    public const byte MethodNoAcceptable = 0xFF;
    public const byte CmdConnect = 0x01;
    public const byte CmdUdpAssociate = 0x03;
    public const int Ipv4DatagramHeaderLength = 10;
    private const byte NoFragment = 0x00;
    private const byte Reserved = 0x00;
    private const byte AtypIPv4 = 0x01;
    private const byte AtypDomain = 0x03;

    public const byte ReplySucceeded = 0x00;
    public const byte ReplyGeneralFailure = 0x01;
    public const byte ReplyNetworkUnreachable = 0x03;
    public const byte ReplyHostUnreachable = 0x04;
    public const byte ReplyConnectionRefused = 0x05;
    public const byte ReplyCommandNotSupported = 0x07;
    public const byte ReplyAddressTypeNotSupported = 0x08;

    public static ParseRes Parse(ReadOnlySpan<byte> data, out int helloLenght)
    {
        int dataLenght = data.Length;
        helloLenght = 0;
        
        if (dataLenght < 2)
        {
            return ParseRes.NeedMoreData;
        }

        if (data[0] != ProtocolVersion)
        {
            return ParseRes.Invalid;
        }

        if (dataLenght < data[1] + 2)
        {
            return ParseRes.NeedMoreData;
        }

        helloLenght = data[1] + 2;
        var methods = data.Slice(2, data[1]);
        if (methods.Contains(RequiredMethod))
        {
            return ParseRes.Succesfull;
        }
        
        return ParseRes.NoRequiredMethod;
    }

    public static ParseRes ParseRequest(ReadOnlySpan<byte> data, out ConnectRequest request, out int lenght)
    {
        request = default;
        lenght = 0;

        if (data.Length < 4)
        {
            return ParseRes.NeedMoreData;
        }

        if (data[0] != ProtocolVersion)
        {
            return ParseRes.Invalid;
        }

        if (data[2] != Reserved)
        {
            return ParseRes.Invalid;
        }

        if (data[1] != CmdConnect && data[1] != CmdUdpAssociate)
        {
            return ParseRes.UnsupportedCommand;
        }

        ParseRes res = ParseAddress(data, out IPAddress? address, out string? host, out int port, out int total);
        if (res != ParseRes.Succesfull)
        {
            return res;
        }

        request = new ConnectRequest(data[1], address, host, port);
        lenght = total;
        return ParseRes.Succesfull;
    }

    public static bool ParseDatagram(ReadOnlySpan<byte> data, out DatagramHeader header)
    {
        header = default;

        if (data.Length < 4)
        {
            return false;
        }

        if (data[0] != Reserved || data[1] != Reserved || data[2] != NoFragment)
        {
            return false;
        }

        ParseRes res = ParseAddress(data, out IPAddress? address, out string? host, out int port, out int total);
        if (res != ParseRes.Succesfull)
        {
            return false;
        }

        header = new DatagramHeader(address, host, port, total);
        return true;
    }

    private static ParseRes ParseAddress(
        ReadOnlySpan<byte> data, out IPAddress? address, out string? host, out int port, out int total)
    {
        address = null;
        host = null;
        port = 0;
        total = 0;

        byte atyp = data[3];
        int addrLenght;
        if (atyp == AtypIPv4)
        {
            addrLenght = 4;
        }
        else if (atyp == AtypDomain)
        {
            if (data.Length < 5)
            {
                return ParseRes.NeedMoreData;
            }

            addrLenght = 1 + data[4];
        }
        else
        {
            return ParseRes.UnsupportedAddrType;
        }

        int end = 4 + addrLenght + 2;
        if (data.Length < end)
        {
            return ParseRes.NeedMoreData;
        }

        port = (data[end - 2] << 8) | data[end - 1];

        if (atyp == AtypIPv4)
        {
            address = new IPAddress(data.Slice(4, 4));
        }
        else
        {
            if (data[4] == 0)
            {
                return ParseRes.Invalid;
            }

            host = Encoding.ASCII.GetString(data.Slice(5, data[4]));
        }

        total = end;
        return ParseRes.Succesfull;
    }

    public static int WriteAnswer(Span<byte> span, byte method)
    {
        span[0] = ProtocolVersion;
        span[1] = method;
        return 2;
    }

    public static int WriteReply(Span<byte> span, byte code, IPEndPoint? boundEndPoint = null)
    {
        span[..10].Clear();
        span[0] = ProtocolVersion;
        span[1] = code;
        span[3] = AtypIPv4;

        if (boundEndPoint != null)
        {
            boundEndPoint.Address.TryWriteBytes(span.Slice(4, 4), out _);
            span[8] = (byte)(boundEndPoint.Port >> 8);
            span[9] = (byte)boundEndPoint.Port;
        }

        return 10;
    }

    public static int WriteDatagramHeader(Span<byte> span, IPEndPoint source)
    {
        span[..Ipv4DatagramHeaderLength].Clear();
        span[3] = AtypIPv4;
        source.Address.TryWriteBytes(span.Slice(4, 4), out _);
        span[8] = (byte)(source.Port >> 8);
        span[9] = (byte)source.Port;
        return Ipv4DatagramHeaderLength;
    }
}