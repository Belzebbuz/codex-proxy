param([ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '1.0.0')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$registryKey = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall/{8901E967-E6C6-4FA6-B243-8B016A2BA9F6}_is1'
if (Test-Path $registryKey) { throw 'Codex Proxy is already installed. Run this smoke test in a clean Windows profile.' }
$installDir = [IO.Path]::GetFullPath((Join-Path $root 'artifacts/installer-smoke'))
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $root 'artifacts')) + [IO.Path]::DirectorySeparatorChar
if (-not $installDir.StartsWith($artifactRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe test directory.' }
if (Test-Path -LiteralPath $installDir) { throw 'Smoke-test directory already exists; use a clean workspace.' }
$setup = Join-Path $root "artifacts/release/$Version/CodexProxy-$Version-win-x64-Setup.exe"
$publish = Join-Path $root "artifacts/publish/$Version/win-x64"
$arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /NOICONS /TASKS="" /DIR="' + $installDir + '"'
try {
    $process = Start-Process -FilePath $setup -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "Installer exit code: $($process.ExitCode)" }
    $entry = Get-ItemProperty $registryKey
    if ($entry.DisplayVersion -ne $Version) { throw 'Incorrect installed version.' }
    $files = Get-ChildItem -LiteralPath $publish -File -Recurse
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
        $installed = Join-Path $installDir $relative
        if ((Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Installed file mismatch: $relative"
        }
    }
    Write-Host "PASS: Installed $($files.Count) files; all SHA-256 hashes and version $Version match."
} finally {
    $uninstaller = Join-Path $installDir 'unins000.exe'
    if (Test-Path -LiteralPath $uninstaller) {
        $process = Start-Process -FilePath $uninstaller -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -WindowStyle Hidden -PassThru -Wait
        if ($process.ExitCode -ne 0) { throw "Uninstaller exit code: $($process.ExitCode)" }
    }
}
if (Test-Path $registryKey) { throw 'Uninstall entry was not removed.' }
if (Test-Path -LiteralPath (Join-Path $installDir 'CodexProxy.exe')) { throw 'Application was not removed.' }
Write-Host 'PASS: Uninstalled; application and registration removed.'
