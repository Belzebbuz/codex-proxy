using System.Net;
using System.Text;

namespace CodexProxy.Core;

public sealed record SocksSettings(string Host, int Port, string Username, string Password)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host) == UriHostNameType.Unknown)
            throw new ArgumentException("Укажите IP или имя SOCKS5-сервера без socks5:// и порта.");
        if (Port is < 1 or > 65535) throw new ArgumentException("Порт должен быть от 1 до 65535.");
        if (Username.Length == 0 && Password.Length != 0)
            throw new ArgumentException("Укажите логин для авторизации по паролю.");
        if (Encoding.UTF8.GetByteCount(Username) > 255 || Encoding.UTF8.GetByteCount(Password) > 255)
            throw new ArgumentException("Логин и пароль не должны превышать 255 байт UTF-8.");
        if (Username.Length > 0 && Password.Length == 0)
            throw new ArgumentException("Укажите пароль или очистите логин для подключения без авторизации.");
    }
}
