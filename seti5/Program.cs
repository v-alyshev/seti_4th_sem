using System.Net;
using System.Net.Sockets;

namespace seti5;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 1 || args.Length > 2
                            || !int.TryParse(args[0], out int port) || port < 1 || port > 65535)
        {
            PrintUsage();
            return 1;
        }

        IPEndPoint? dnsServer = null;
        if (args.Length == 2 && !TryParseDnsServer(args[1], out dnsServer))
        {
            Console.WriteLine($"Некорректный адрес DNS-резолвера: {args[1]}");
            PrintUsage();
            return 1;
        }

        try
        {
            var server = new ProxyServer(port, dnsServer);
            server.Run();
        }
        catch (SocketException e)
        {
            Console.WriteLine($"Ошибка сокета: {e.Message}");
            return 1;
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"Ошибка запуска: {e.Message}");
            return 1;
        }

        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Использование: seti5 <порт 1-65535> [dns IPv4:порт]");
    }

    private static bool TryParseDnsServer(string text, out IPEndPoint? endPoint)
    {
        if (IPEndPoint.TryParse(text, out endPoint)
            && endPoint.AddressFamily == AddressFamily.InterNetwork
            && endPoint.Port >= 1)
        {
            return true;
        }

        endPoint = null;
        return false;
    }
}