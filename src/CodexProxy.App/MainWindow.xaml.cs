using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using CodexProxy.Core;

namespace CodexProxy.App;

public partial class MainWindow : Window
{
    private ProxyServer? proxy;
    private bool busy;
    private bool closing;
    private bool allowClose;
    private readonly CancellationTokenSource lifetime = new();
    private Task? operation;

    public MainWindow()
    {
        InitializeComponent();
        try
        {
            var settings = SettingsStore.Load();
            HostInput.Text = settings.Host;
            PortInput.Text = settings.Port;
            UserInput.Text = settings.Username;
            RememberInput.IsChecked = settings.Remember;
            PasswordInput.Password = SettingsStore.Unprotect(settings.ProtectedPassword);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or FormatException)
        {
            Log("Не удалось прочитать настройки или пароль. Введите их заново.");
        }
        Loaded += async (_, _) =>
        {
            operation = RunAsync(DiscoverAsync);
            await operation;
        };
    }

    private SocksSettings ReadSettings()
    {
        if (!int.TryParse(PortInput.Text, out int port)) throw new ArgumentException("Порт должен быть числом.");
        var settings = new SocksSettings(HostInput.Text.Trim(), port, UserInput.Text, PasswordInput.Password);
        settings.Validate();
        return settings;
    }

    private void Save(SocksSettings settings)
    {
        bool remember = RememberInput.IsChecked == true;
        SettingsStore.Save(new(settings.Host, settings.Port.ToString(), settings.Username,
            remember ? SettingsStore.Protect(settings.Password) : "", ExecutableInput.Text.Trim(), remember));
    }

    private async Task DiscoverAsync()
    {
        ExecutableInput.Text = "";
        DiscoveryText.Text = "Ищем установленное приложение ChatGPT / Codex…";
        try
        {
            var executable = await CodexLauncher.FindExecutableAsync(lifetime.Token);
            if (executable.Length == 0)
                throw new IOException("ChatGPT / Codex не найден. Установите приложение и нажмите «Найти снова».");
            ExecutableInput.Text = executable;
            DiscoveryText.Text = "Приложение найдено автоматически. Можно запускать через прокси.";
        }
        catch
        {
            DiscoveryText.Text = "Приложение не найдено. Повторите поиск после установки ChatGPT / Codex.";
            throw;
        }
    }

    private async void Discover_Click(object sender, RoutedEventArgs e)
    {
        operation = RunAsync(DiscoverAsync);
        await operation;
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        operation = RunAsync(async () =>
        {
            var settings = ReadSettings();
            StatusText.Text = "●  Проверяем соединение…";
            DetailText.Text = "HTTPS-запрос к api.ipify.org через локальный прокси и SOCKS5.";
            await using var testProxy = new ProxyServer(settings);
            testProxy.Start();
            using var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy(testProxy.Url), UseProxy = true, AllowAutoRedirect = false
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            var ip = (await http.GetStringAsync("https://api.ipify.org", lifetime.Token)).Trim();
            if (!IPAddress.TryParse(ip, out _)) throw new IOException("Сервис проверки вернул некорректный IP.");
            Save(settings);
            StatusText.Text = proxy == null ? "●  SOCKS5 работает" : "●  Прокси работает";
            DetailText.Text = $"Внешний IP: {ip}. Проверка HTTPS успешна.";
            Log($"Проверка пройдена. Внешний IP: {ip}");
        });
        await operation;
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        operation = RunAsync(async () =>
        {
            var settings = ReadSettings();
            await DiscoverAsync();
            string executable = ExecutableInput.Text.Trim();
            CodexLauncher.ValidateExecutable(executable);
            Save(settings);
            bool created = proxy == null;
            try
            {
                if (proxy == null)
                {
                    // Check authentication and reachability before starting Codex.
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    using var probe = await SocksConnector.ConnectAsync(settings, "chatgpt.com", 443, timeout.Token);
                    proxy = new ProxyServer(settings);
                    proxy.Activity += Log;
                    proxy.Start();
                }
                using var process = Process.Start(CodexLauncher.CreateStartInfo(executable, proxy.Url))
                    ?? throw new IOException("Не удалось создать процесс Codex.");
                StatusText.Text = "●  Прокси работает · Codex запущен";
                DetailText.Text = $"{proxy.Url} → {settings.Host}:{settings.Port}";
                Log("Codex запущен с настройками прокси. Ожидаем соединения…");
            }
            catch
            {
                if (created && proxy != null) { await proxy.DisposeAsync(); proxy = null; }
                throw;
            }
        });
        await operation;
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        operation = RunAsync(StopProxyAsync);
        await operation;
    }

    private async Task StopProxyAsync()
    {
        if (proxy != null)
        {
            await proxy.DisposeAsync();
            proxy = null;
        }
        StatusText.Text = "●  Не подключено";
        DetailText.Text = "Прокси остановлен. Для работы Codex снова запустите прокси.";
        Log("Прокси остановлен.");
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        UpdateControls();
        try { await action(); }
        catch (Exception ex)
        {
            StatusText.Text = proxy == null ? "●  Не удалось подключиться" : "●  Прокси работает · ошибка операции";
            DetailText.Text = ex is OperationCanceledException ? "Операция отменена или истекло время ожидания." : ex.Message;
            Log(DetailText.Text);
        }
        finally { busy = false; UpdateControls(); }
    }

    private void UpdateControls()
    {
        SettingsPanel.IsEnabled = !busy && proxy == null;
        ExecutableInput.IsEnabled = !busy;
        DiscoverButton.IsEnabled = !busy;
        LaunchButton.IsEnabled = !busy;
        TestButton.IsEnabled = !busy;
        StopButton.IsEnabled = !busy && proxy != null;
    }

    private void Log(string text)
    {
        if (closing) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Log(text)); return; }
        if (LogOutput.LineCount > 250) LogOutput.Clear();
        LogOutput.AppendText($"{DateTime.Now:HH:mm:ss}  {text}{Environment.NewLine}");
        LogOutput.ScrollToEnd();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (closing) return;
        if (proxy != null && MessageBox.Show(this, "Закрытие окна остановит прокси и текущие соединения Codex. Закрыть?",
            "Codex Proxy", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        closing = true;
        await lifetime.CancelAsync();
        if (operation != null) await operation;
        await StopProxyAsync();
        lifetime.Dispose();
        allowClose = true;
        Close();
    }
}
