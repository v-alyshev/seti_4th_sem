using System.Net;
using System.Text;
using seti5.Enums;

namespace seti5;

public readonly record struct ConnectRequest(IPAddress? Address, string? Host, int Port);

public class Socks5Protocol
{
    private const byte ProtocolVersion = 0x05;
    public const byte RequiredMethod = 0x00;
    public const byte MethodNoAcceptable = 0xFF;
    private const byte CmdConnect = 0x01;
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

        if (data[1] != CmdConnect)
        {
            return ParseRes.UnsupportedCommand;
        }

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

        int total = 4 + addrLenght + 2;
        if (data.Length < total)
        {
            return ParseRes.NeedMoreData;
        }

        int port = (data[total - 2] << 8) | data[total - 1];

        if (atyp == AtypIPv4)
        {
            request = new ConnectRequest(new IPAddress(data.Slice(4, 4)), null, port);
        }
        else
        {
            if (data[4] == 0)
            {
                return ParseRes.Invalid;
            }

            string host = Encoding.ASCII.GetString(data.Slice(5, data[4]));
            request = new ConnectRequest(null, host, port);
        }

        lenght = total;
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
}