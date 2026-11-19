using System.Net;
using System.IO;
using System.Net.Sockets;
using System.Text;
using CodexProxy.App;
using CodexProxy.Core;

if (args.Contains("--discover-installed"))
{
    var executable = await CodexLauncher.FindExecutableAsync();
    Check(File.Exists(executable), "Installed application was not found");
    Console.WriteLine($"PASS Installed package discovery (without process enumeration): {executable}");
    return 0;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("SOCKS5 auth, remote DNS, CONNECT payload and half-close", () => Tunnel(true)),
    ("SOCKS5 no auth and IPv6 destination", () => Tunnel(false)),
    ("HTTP absolute URI rewrite, body and credential stripping", HttpForward),
    ("Rejected SOCKS credentials return 502", RejectedAuth),
    ("Malformed requests return 400", BadRequest),
    ("Stop cancels an idle connection", CancelIdle),
    ("Password encryption and launcher environment", Configuration),
    ("Settings validation", Validation),
    ("WPF window initializes and renders", RenderWindow)
};
int failures = 0;
foreach (var test in tests)
{
    try { await test.Run().WaitAsync(TimeSpan.FromSeconds(12)); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception ex) { failures++; Console.WriteLine($"FAIL {test.Name}: {ex}"); }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static TcpListener Listen()
{
    var server = new TcpListener(IPAddress.Loopback, 0);
    server.Start();
    return server;
}

static SocksSettings Settings(TcpListener server, bool auth = true) => new("127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port,
    auth ? "test-user" : "", auth ? "p@ss:пароль" : "");

static async Task<byte[]> Read(Stream stream, int size)
{
    byte[] result = new byte[size];
    await stream.ReadExactlyAsync(result);
    return result;
}

static async Task<string> Negotiate(NetworkStream stream, bool auth, bool reject = false)
{
    var greeting = await Read(stream, 3);
    Check(greeting.SequenceEqual(new byte[] { 5, 1, auth ? (byte)2 : (byte)0 }), "Wrong SOCKS methods");
    // Deliberate fragmentation verifies exact reads.
    await stream.WriteAsync(new byte[] { 5 });
    await stream.WriteAsync(new byte[] { auth ? (byte)2 : (byte)0 });
    if (auth)
    {
        var userHeader = await Read(stream, 2);
        Check(userHeader[0] == 1, "Auth version");
        var user = Encoding.UTF8.GetString(await Read(stream, userHeader[1]));
        var passLength = (await Read(stream, 1))[0];
        var pass = Encoding.UTF8.GetString(await Read(stream, passLength));
        Check(user == "test-user" && pass == "p@ss:пароль", "Credentials mismatch");
        await stream.WriteAsync(new byte[] { 1, reject ? (byte)1 : (byte)0 });
        if (reject) return "";
    }
    var head = await Read(stream, 4);
    Check(head[0] == 5 && head[1] == 1 && head[2] == 0, "CONNECT command");
    string host = head[3] switch
    {
        3 => Encoding.ASCII.GetString(await Read(stream, (await Read(stream, 1))[0])),
        1 => new IPAddress(await Read(stream, 4)).ToString(),
        4 => new IPAddress(await Read(stream, 16)).ToString(),
        _ => throw new Exception("Invalid address type")
    };
    var port = await Read(stream, 2);
    await stream.WriteAsync(new byte[] { 5, 0, 0, 3, 1, (byte)'x', 0, 0 });
    return $"{host}:{(port[0] << 8) + port[1]}";
}

static async Task<TcpClient> Connect(ProxyServer proxy)
{
    var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
    return client;
}

static async Task Tunnel(bool auth)
{
    using var socks = Listen();
    byte[] payload = Enumerable.Range(0, 120000).Select(i => (byte)(i % 251)).ToArray();
    var server = Task.Run(async () =>
    {
        using var socket = await socks.AcceptTcpClientAsync();
        var stream = socket.GetStream();
        var destination = await Negotiate(stream, auth);
        Check(destination == (auth ? "example.invalid:443" : "2001:db8::1:8443"), "Remote DNS / IPv6 destination");
        using var body = new MemoryStream();
        await stream.CopyToAsync(body);
        Check(body.ToArray().SequenceEqual(payload), "Tunnel upload mismatch");
        await stream.WriteAsync(payload);
    });
    await using var proxy = new ProxyServer(Settings(socks, auth));
    proxy.Start();
    using var client = await Connect(proxy);
    var stream = client.GetStream();
    var authority = auth ? "example.invalid:443" : "[2001:db8::1]:8443";
    // Payload in the same write as CONNECT must not be swallowed by the header reader.
    await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n").Concat(payload).ToArray());
    Check((await ProxyServer.ReadHeaderAsync(stream, default)).Contains("200 Connection Established"), "CONNECT status");
    client.Client.Shutdown(SocketShutdown.Send);
    using var response = new MemoryStream();
    await stream.CopyToAsync(response);
    Check(response.ToArray().SequenceEqual(payload), "Half-close lost response");
    await server;
}

static async Task HttpForward()
{
    using var socks = Listen();
    var server = Task.Run(async () =>
    {
        using var socket = await socks.AcceptTcpClientAsync();
        var stream = socket.GetStream();
        Check(await Negotiate(stream, true) == "example.invalid:8080", "HTTP destination");
        var header = await ProxyServer.ReadHeaderAsync(stream, default);
        Check(header.StartsWith("POST /upload?q=1 HTTP/1.1\r\n"), "Origin form rewrite");
        Check(!header.Contains("Proxy-", StringComparison.OrdinalIgnoreCase), "Proxy credentials leaked");
        Check(header.Contains("Host: example.invalid:8080\r\n"), "Host rewrite");
        Check(header.Contains("Connection: close\r\n"), "Connection scope");
        Check(Encoding.ASCII.GetString(await Read(stream, 4)) == "data", "HTTP body lost");
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray());
    });
    await using var proxy = new ProxyServer(Settings(socks));
    proxy.Start();
    using var client = await Connect(proxy);
    var stream = client.GetStream();
    await stream.WriteAsync("POST http://example.invalid:8080/upload?q=1 HTTP/1.1\r\nHost: wrong\r\nProxy-Authorization: Basic SECRET\r\nProxy-Connection: keep-alive\r\nContent-Length: 4\r\n\r\ndata"u8.ToArray());
    using var response = new MemoryStream();
    await stream.CopyToAsync(response);
    Check(Encoding.ASCII.GetString(response.ToArray()).EndsWith("\r\n\r\nOK"), "HTTP response");
    await server;
}

static async Task RejectedAuth()
{
    using var socks = Listen();
    var server = Task.Run(async () =>
    {
        using var socket = await socks.AcceptTcpClientAsync();
        await Negotiate(socket.GetStream(), true, true);
    });
    await using var proxy = new ProxyServer(Settings(socks));
    proxy.Start();
    using var client = await Connect(proxy);
    await client.GetStream().WriteAsync("CONNECT example.invalid:443 HTTP/1.1\r\n\r\n"u8.ToArray());
    var response = await ProxyServer.ReadHeaderAsync(client.GetStream(), default);
    Check(response.Contains("502") && !response.Contains("200"), "Auth failure status");
    await server;
}

static async Task BadRequest()
{
    await using var proxy = new ProxyServer(new("127.0.0.1", 9, "", ""));
    proxy.Start();
    using var client = await Connect(proxy);
    await client.GetStream().WriteAsync("GET /relative HTTP/1.1\r\n\r\n"u8.ToArray());
    Check((await ProxyServer.ReadHeaderAsync(client.GetStream(), default)).Contains("400"), "Malformed status");
}

static async Task CancelIdle()
{
    var proxy = new ProxyServer(new("127.0.0.1", 9, "", ""));
    proxy.Start();
    using var client = await Connect(proxy);
    await client.GetStream().WriteAsync("CON"u8.ToArray());
    await proxy.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
}

static Task Configuration()
{
    var encrypted = SettingsStore.Protect("secret:пароль");
    Check(!encrypted.Contains("secret") && SettingsStore.Unprotect(encrypted) == "secret:пароль", "DPAPI round trip");
    var info = CodexLauncher.CreateStartInfo(@"C:\Apps\Codex\Codex.exe", "http://127.0.0.1:12345");
    Check(!info.UseShellExecute, "Environment inheritance");
    foreach (string name in new[] { "HTTPS_PROXY", "https_proxy", "WSS_PROXY", "wss_proxy", "ALL_PROXY" })
        Check(info.Environment[name] == "http://127.0.0.1:12345", name);
    Check(info.ArgumentList.Contains("--proxy-server=http://127.0.0.1:12345"), "Chromium proxy");
    Check(info.ArgumentList.Contains("--disable-quic"), "Disable direct QUIC");
    Check(info.Environment["NO_PROXY"] == "localhost,127.0.0.1,::1", "Bypass scope");
    return Task.CompletedTask;
}

static Task Validation()
{
    foreach (var settings in new[] { new SocksSettings("socks5://host", 1080, "", ""), new("host", 0, "", ""), new("host", 1080, "", "pass"), new("host", 1080, new string('я', 128), "pass") })
    {
        bool rejected = false;
        try { settings.Validate(); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "Invalid configuration accepted");
    }
    return Task.CompletedTask;
}

static Task RenderWindow()
{
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        try
        {
            var app = new CodexProxy.App.App();
            app.InitializeComponent();
            var window = new CodexProxy.App.MainWindow();
            var content = (System.Windows.FrameworkElement)window.Content;
            var size = new System.Windows.Size(744, 780);
            content.Measure(size);
            content.Arrange(new System.Windows.Rect(size));
            content.UpdateLayout();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(744, 780, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(content);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            Directory.CreateDirectory("artifacts");
            using (var file = File.Create("artifacts/ui-preview.png")) png.Save(file);
            Check(content.ActualWidth == 744, "Window layout");
            done.SetResult();
        }
        catch (Exception ex) { done.SetException(ex); }
        finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.IsBackground = true;
    thread.Start();
    return done.Task;
}
