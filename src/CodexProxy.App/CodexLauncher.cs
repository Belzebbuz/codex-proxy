using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace CodexProxy.App;

public static class CodexLauncher
{
    public static async Task<string> FindExecutableAsync(CancellationToken token = default)
    {
        // Query the current user's package registration, not running processes or
        // a cached versioned WindowsApps path. Windows PowerShell supplies Appx.
        const string script = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $paths = @(foreach ($name in @('OpenAI.Codex', 'OpenAI.ChatGPT')) {
                foreach ($package in @(Get-AppxPackage -Name $name | Sort-Object Version -Descending)) {
                    $manifest = Get-AppxPackageManifest -Package $package.PackageFullName
                    foreach ($app in $manifest.Package.Applications.Application) {
                        $exe = [string]$app.Executable
                        if ($exe -and ([IO.Path]::GetFileName($exe) -in @('ChatGPT.exe', 'Codex.exe'))) {
                            Join-Path $package.InstallLocation $exe
                        }
                    }
                }
            })
            ConvertTo-Json -InputObject $paths -Compress
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(argument);
        string? discoveryError = null;
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("Не удалось выполнить поиск установленных приложений.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                string json = await output;
                await error;
                if (process.ExitCode == 0)
                {
                    var paths = JsonSerializer.Deserialize<string[]>(json) ?? [];
                    var installed = paths.FirstOrDefault(File.Exists);
                    if (installed != null) return installed;
                }
                else discoveryError = "Windows не смогла прочитать список установленных приложений.";
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { discoveryError = "Поиск приложений в Windows занял слишком много времени. Повторите поиск."; }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException)
        {
            discoveryError = "Не удалось прочитать регистрацию приложений Windows.";
        }
        token.ThrowIfCancellationRequested();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var root in new[] { Path.Combine(local, "Programs"), Path.Combine(local, "OpenAI"),
                     local, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        foreach (var name in new[] { "Codex", "ChatGPT" })
        foreach (var relative in new[] { Path.Combine(name, name + ".exe"), Path.Combine(name, "app", name + ".exe") })
        {
            var path = Path.Combine(root, relative);
            if (File.Exists(path)) return path;
        }
        if (discoveryError != null) throw new IOException(discoveryError);
        return "";
    }

    private static bool IsDesktop(string path) => path.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)
        || !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static void ValidateExecutable(string path)
    {
        if (!File.Exists(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите исполняемый .exe-файл приложения Codex.");
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (process)
            {
                string? runningPath;
                try { runningPath = process.MainModule?.FileName; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { continue; }
                if (string.Equals(runningPath, path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Codex уже открыт. Полностью закройте его (включая значок в трее), затем нажмите «Запустить Codex».");
            }
        }
    }

    public static ProcessStartInfo CreateStartInfo(string path, string proxyUrl)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "WS_PROXY", "WSS_PROXY" })
        {
            start.Environment[name] = proxyUrl;
            start.Environment[name.ToLowerInvariant()] = proxyUrl;
        }
        start.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
        start.Environment["no_proxy"] = "localhost,127.0.0.1,::1";
        // Electron/Chromium networking does not consistently use the environment.
        if (IsDesktop(path))
        {
            start.ArgumentList.Add($"--proxy-server={proxyUrl}");
            start.ArgumentList.Add("--proxy-bypass-list=localhost;127.0.0.1;[::1]");
            start.ArgumentList.Add("--disable-quic");
        }
        return start;
    }
}
