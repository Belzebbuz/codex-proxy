param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '1.0.0',
    [string]$IsccPath
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    if (-not $IsccPath) {
        $candidates = @(
            (Join-Path $root '.tools/inno/ISCC.exe'),
            "${env:ProgramFiles(x86)}/Inno Setup 6/ISCC.exe",
            "$env:ProgramFiles/Inno Setup 7/ISCC.exe"
        )
        $IsccPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
    if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath)) {
        throw 'Install Inno Setup or pass -IsccPath with the full path to ISCC.exe.'
    }
    $publish = Join-Path $root "artifacts/publish/$Version/win-x64"
    $release = Join-Path $root "artifacts/release/$Version"
    New-Item -ItemType Directory -Force $release | Out-Null
    & dotnet publish src/CodexProxy.App/CodexProxy.App.csproj -c Release -r win-x64 --self-contained true `
        "-p:Version=$Version" "-p:AssemblyVersion=$Version.0" "-p:FileVersion=$Version.0" `
        -p:DebugType=None -p:DebugSymbols=false -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    Copy-Item -LiteralPath README.md -Destination $publish
    $packageCache = $env:NUGET_PACKAGES
    if (-not $packageCache) { $packageCache = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
    $runtimeConfig = Get-Content -LiteralPath (Join-Path $publish 'CodexProxy.runtimeconfig.json') -Raw | ConvertFrom-Json
    foreach ($framework in $runtimeConfig.runtimeOptions.includedFrameworks) {
        $package = Join-Path $packageCache ($framework.name.ToLowerInvariant() + '.runtime.win-x64/' + $framework.version)
        $notices = Join-Path $publish ('licenses/' + $framework.name)
        New-Item -ItemType Directory -Force $notices | Out-Null
        foreach ($file in @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) {
            $source = Join-Path $package $file
            if (-not (Test-Path -LiteralPath $source)) {
                # Desktop runtime packs omit notices; the .NET distribution includes them.
                $dotnetRoot = Split-Path (Get-Command dotnet).Source -Parent
                $fallback = if ($file -eq 'LICENSE.TXT') { 'LICENSE.txt' } else { 'ThirdPartyNotices.txt' }
                $source = Join-Path $dotnetRoot $fallback
            }
            Copy-Item -LiteralPath $source -Destination (Join-Path $notices $file)
        }
    }
    & $IsccPath "/DAppVersion=$Version" "/DPublishDir=$publish" "/DReleaseDir=$release" installer/CodexProxy.iss
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    $zip = Join-Path $release "CodexProxy-$Version-win-x64-portable.zip"
    Compress-Archive -Path "$publish/*" -DestinationPath $zip -Force
    Get-ChildItem -LiteralPath $release -File | Where-Object Extension -in '.exe', '.zip' |
        ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } |
        Set-Content -LiteralPath (Join-Path $release 'SHA256SUMS.txt') -Encoding ascii
    Write-Host "Release files: $release"
} finally { Pop-Location }
