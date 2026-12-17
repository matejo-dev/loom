# Checks loom's Windows package: unpacks it in a new folder, starts the tray from there, and expects the tray to start the
# daemon beside it, which then answers for the panel and for a reading.
#
#   powershell -File scripts\verify-windows.ps1 -Version <version> -Packages <folder of the zip and SHA256SUMS>
#
# It uses its own configuration and data folders and its own port, so it touches no installed loom; but one tray runs per
# Windows session, so quit loom first. DOTNET_ROOT names an empty folder: a program that needed the .NET of this computer
# would look there and not start.
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Packages
)
$ErrorActionPreference = 'Stop'
# A port no program uses now.
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$package = "loom-$Version-win-x64.zip"
$root = Join-Path ([IO.Path]::GetTempPath()) "loom-verify-$([Guid]::NewGuid().ToString('N'))"
$data = Join-Path $root 'data'
$config = Join-Path $root 'config'
$tray = $null

function Wait-Line([string] $File, [string] $Text) {
    foreach ($i in 1..90) {
        if ((Test-Path $File) -and (Select-String -Path $File -SimpleMatch $Text -Quiet)) { return }
        Start-Sleep -Seconds 1
    }
    throw "$(Split-Path -Leaf $File) does not say `"$Text`""
}

function Get-Status([string[]] $Arguments) {
    & curl.exe --silent --output NUL --write-out '%{http_code}' @Arguments
}

try {
    $line = Select-String -Path (Join-Path $Packages 'SHA256SUMS') -SimpleMatch "  $package"
    $hash = (Get-FileHash (Join-Path $Packages $package) -Algorithm SHA256).Hash
    if (-not $line -or $line.Line.Split(' ')[0] -ne $hash) { throw 'the checksum does not match' }
    Write-Host 'ok: checksum'

    New-Item -ItemType Directory $data, $config, "$root\no-dotnet" | Out-Null
    Expand-Archive (Join-Path $Packages $package) "$root\Programs"
    # A provider that calls nothing, and no source read.
    @{
        UserName = 'Dario Conti'; Port = $port; Extraction = @{ Provider = 'File' }
        Sources = @{ ClaudeCode = @{ Enabled = $false }; Codex = @{ Enabled = $false } }
        Calendar = @{ ReadEveryMinutes = 0 }; Chats = @{ ReadEveryMinutes = 0 }
    } | ConvertTo-Json -Depth 4 | Out-File "$config\loom.json" -Encoding ascii

    foreach ($name in @(Get-ChildItem env: | Where-Object Name -Match '^(LOOM_|DOTNET_|ASPNETCORE_)' | ForEach-Object Name)) {
        Remove-Item "env:$name"
    }
    $env:DOTNET_ROOT = "$root\no-dotnet"
    $env:LOOM_CONFIG_DIR = $config
    $env:LOOM_DATA_DIR = $data
    $env:LOOM_QUICKADDHOTKEY = 'none'

    $tray = Start-Process "$root\Programs\loom-tray\loom-tray.exe" -WorkingDirectory $root -PassThru
    Wait-Line "$data\tray.log" "Tray started: version $Version,"
    Write-Host "ok: the tray started as version $Version"
    Wait-Line "$data\loom.log" "loom started: version $Version,"
    Write-Host "ok: the tray started the daemon beside it, version $Version"

    $token = (Get-Content "$config\secrets.json" -Raw | ConvertFrom-Json).LocalApiToken
    $loom = "http://127.0.0.1:$port"
    $page = Get-Status @("$loom/")
    $without = Get-Status @("$loom/tray/panel")
    $with = Get-Status @('--header', "Authorization: Bearer $token", "$loom/tray/panel")
    if ("$page $without $with" -ne '200 401 200') { throw "the panel's page, loom without the token and loom with it answered $page $without $with, not 200 401 200" }
    Write-Host "ok: the panel's page is served, and loom answers with the token only"

    $reading = & "$root\Programs\loom\Loom.Host.exe" add --preview 'buy milk tomorrow at 10'
    if ($LASTEXITCODE -ne 0 -or -not $reading) { throw 'Loom.Host add --preview failed' }
    Write-Host "ok: Loom.Host add --preview reads: $reading"

    if ($tray.HasExited) { throw 'the tray stopped' }
    if (-not (Test-Path "$data\loom.db")) { throw 'the database is not in the data folder' }
    Write-Host "VERIFIED: $package"
}
catch {
    Write-Host "FAILED: $_"
    Get-ChildItem $data -Filter *.log -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "--- $($_.Name)"; Get-Content $_.FullName | Write-Host }
    exit 1
}
finally {
    # Only what this check started: the tray first, so that it does not start the daemon again.
    if ($tray -and -not $tray.HasExited) { $tray.Kill(); $tray.WaitForExit() }
    Get-Process Loom.Host -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($root) } | ForEach-Object { $_.Kill(); $_.WaitForExit() }
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
}
