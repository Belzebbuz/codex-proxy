using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CodexProxy.Core;

public sealed class ProxyServer : IAsyncDisposable
{
    private readonly SocksSettings settings;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<long, Task> connections = new();
    private readonly SemaphoreSlim slots = new(128);
    private Task? acceptLoop;
    private long nextId;
    public event Action<string>? Activity;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public string Url => $"http://127.0.0.1:{Port}";

    public ProxyServer(SocksSettings settings) { settings.Validate(); this.settings = settings; }

    public void Start()
    {
        if (acceptLoop != null) throw new InvalidOperationException("Прокси уже запущен.");
        listener.Start(128);
        acceptLoop = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await slots.WaitAsync(stop.Token);
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch { slots.Release(); throw; }
                long id = Interlocked.Increment(ref nextId);
                var task = HandleAsync(client);
                connections[id] = task;
                _ = task.ContinueWith(completed => { connections.TryRemove(id, out _); slots.Release(); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (SocketException) when (stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient downstream)
    {
        using (downstream)
        {
            downstream.NoDelay = true;
            var input = downstream.GetStream();
            bool forwarding = false;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(20));
                string header = await ReadHeaderAsync(input, handshake.Token);
                var lines = header.Split("\r\n", StringSplitOptions.None);
                var request = lines[0].Split(' ');
                if (request.Length != 3 || request[2] is not ("HTTP/1.1" or "HTTP/1.0"))
                    throw new FormatException("Некорректный HTTP-запрос.");
                bool tunnel = request[0] == "CONNECT";
                Uri target;
                if (tunnel)
                {
                    if (!Uri.TryCreate("http://" + request[1], UriKind.Absolute, out target!) ||
                        target.AbsolutePath != "/" || target.Query.Length > 0 || !request[1].Contains(':'))
                        throw new FormatException("Некорректный CONNECT.");
                }
                else if (!Uri.TryCreate(request[1], UriKind.Absolute, out target!) || target.Scheme != "http")
                    throw new FormatException("Ожидается HTTP URL или CONNECT.");
                if (target.UserInfo.Length > 0 || target.Fragment.Length > 0 || string.IsNullOrEmpty(target.Host))
                    throw new FormatException("Некорректное назначение.");

                using var upstream = await SocksConnector.ConnectAsync(settings, target.IdnHost, target.Port, handshake.Token);
                var output = upstream.GetStream();
                if (tunnel)
                    await input.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), handshake.Token);
                else
                {
                    // One origin per connection; do not forward local proxy credentials.
                    var rewritten = new StringBuilder($"{request[0]} {target.PathAndQuery} {request[2]}\r\n");
                    bool upgrade = lines.Any(l => l.StartsWith("Upgrade:", StringComparison.OrdinalIgnoreCase));
                    foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
                    {
                        int colon = line.IndexOf(':');
                        if (colon <= 0 || char.IsWhiteSpace(line[0])) throw new FormatException("Некорректный заголовок.");
                        var name = line[..colon];
                        if (name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        rewritten.Append(line).Append("\r\n");
                    }
                    rewritten.Append($"Host: {target.Authority}\r\nConnection: {(upgrade ? "Upgrade" : "close")}\r\n\r\n");
                    await output.WriteAsync(Encoding.Latin1.GetBytes(rewritten.ToString()), handshake.Token);
                }
                forwarding = true;
                Activity?.Invoke($"Соединение через SOCKS5 → {target.IdnHost}:{target.Port}");
                using var relay = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var outgoing = PumpAsync(input, output, upstream.Client, relay.Token);
                var incoming = PumpAsync(output, input, downstream.Client, relay.Token);
                var first = await Task.WhenAny(outgoing, incoming);
                // A clean client half-close may still have a response in flight.
                if (first == incoming || first.IsFaulted || first.IsCanceled) relay.Cancel();
                try { await Task.WhenAll(outgoing, incoming); }
                finally { await relay.CancelAsync(); }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or FormatException or ArgumentException)
            {
                if (!stop.IsCancellationRequested)
                {
                    Activity?.Invoke(ex is OperationCanceledException ? "Истекло время подключения." : ex.Message);
                    if (!forwarding)
                    {
                        try
                        {
                            var code = ex is FormatException ? "400 Bad Request" : "502 Bad Gateway";
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                            await input.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"), timeout.Token);
                        }
                        catch (Exception writeError) when (writeError is IOException or OperationCanceledException or SocketException) { }
                    }
                }
            }
        }
    }

    private static async Task PumpAsync(Stream source, Stream destination, Socket destinationSocket, CancellationToken token)
    {
        await source.CopyToAsync(destination, token);
        try { destinationSocket.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
    }

    public static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        // Read through CRLFCRLF exactly, leaving pipelined TLS/body bytes in the socket.
        var buffer = new byte[32 * 1024];
        for (int i = 0; i < buffer.Length; i++)
        {
            await stream.ReadExactlyAsync(buffer.AsMemory(i, 1), token);
            if (i >= 3 && buffer[i - 3] == 13 && buffer[i - 2] == 10 && buffer[i - 1] == 13 && buffer[i] == 10)
                return Encoding.Latin1.GetString(buffer, 0, i + 1);
        }
        throw new FormatException("HTTP-заголовки превышают 32 КБ.");
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        if (acceptLoop != null) await acceptLoop;
        await Task.WhenAll(connections.Values);
        stop.Dispose();
        slots.Dispose();
    }
}
