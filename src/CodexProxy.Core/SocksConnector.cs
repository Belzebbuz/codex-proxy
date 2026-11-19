using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CodexProxy.Core;

public static class SocksConnector
{
    public static async Task<TcpClient> ConnectAsync(SocksSettings settings, string host, int port, CancellationToken token)
    {
        settings.Validate();
        if (port is < 1 or > 65535) throw new ArgumentException("Некорректный порт назначения.");
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, token);
            var stream = client.GetStream();
            byte method = settings.Username.Length > 0 ? (byte)2 : (byte)0;
            await stream.WriteAsync(new byte[] { 5, 1, method }, token);
            var reply = new byte[2];
            await stream.ReadExactlyAsync(reply, token);
            if (reply[0] != 5 || reply[1] != method)
                throw new IOException("SOCKS5-сервер не поддерживает выбранный способ авторизации.");
            if (method == 2)
            {
                var user = Encoding.UTF8.GetBytes(settings.Username);
                var password = Encoding.UTF8.GetBytes(settings.Password);
                var auth = new byte[3 + user.Length + password.Length];
                auth[0] = 1;
                auth[1] = (byte)user.Length;
                user.CopyTo(auth, 2);
                auth[2 + user.Length] = (byte)password.Length;
                password.CopyTo(auth, 3 + user.Length);
                try { await stream.WriteAsync(auth, token); }
                finally { Array.Clear(auth); Array.Clear(password); }
                await stream.ReadExactlyAsync(reply, token);
                if (reply[0] != 1 || reply[1] != 0) throw new IOException("SOCKS5: неверный логин или пароль.");
            }

            byte addressType;
            byte[] address;
            if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
            {
                addressType = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
                address = ip.GetAddressBytes();
            }
            else
            {
                // Send the hostname to SOCKS: destination DNS is resolved by the proxy.
                var name = Encoding.ASCII.GetBytes(new System.Globalization.IdnMapping().GetAscii(host));
                if (name.Length is 0 or > 255) throw new IOException("Слишком длинное имя назначения.");
                addressType = 3;
                address = [(byte)name.Length, .. name];
            }
            byte[] connect = [5, 1, 0, addressType, .. address, (byte)(port >> 8), (byte)port];
            await stream.WriteAsync(connect, token);
            var head = new byte[4];
            await stream.ReadExactlyAsync(head, token);
            if (head[0] != 5 || head[2] != 0) throw new IOException("Некорректный ответ SOCKS5.");
            if (head[1] != 0) throw new IOException($"SOCKS5 отклонил соединение (код {head[1]}).");
            var length = head[3] switch { 1 => 4, 4 => 16, 3 => await ReadByteAsync(stream, token), _ => throw new IOException("Неизвестный тип адреса SOCKS5.") };
            await stream.ReadExactlyAsync(new byte[length + 2], token);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static async Task<int> ReadByteAsync(Stream stream, CancellationToken token)
    {
        var value = new byte[1];
        await stream.ReadExactlyAsync(value, token);
        return value[0];
    }
}
