$ErrorActionPreference = 'Stop'

$ServerPath = Join-Path $PSScriptRoot 'Server.exe'
if (-not (Test-Path -LiteralPath $ServerPath -PathType Leaf)) {
    throw 'Starforge Server.exe was not found beside run-host.ps1.'
}

if (-not [string]::IsNullOrEmpty($env:STARFORGE_SERVER_ACCESS_PASSWORD)) {
    throw 'STARFORGE_SERVER_ACCESS_PASSWORD is no longer supported. Remove it before starting the offline host.'
}

if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    $LocalDataRoot = Join-Path $HOME 'AppData\Local'
}
else {
    $LocalDataRoot = $env:LOCALAPPDATA
}

$DefaultDataRoot = Join-Path $LocalDataRoot 'Starforge\StandaloneHost'
if ([string]::IsNullOrWhiteSpace($env:STARFORGE_DATA_DIR)) {
    $DataRoot = $DefaultDataRoot
}
else {
    $DataRoot = [System.IO.Path]::GetFullPath($env:STARFORGE_DATA_DIR)
}

[System.IO.Directory]::CreateDirectory($DataRoot) | Out-Null
$PlayerIdFile = Join-Path $DataRoot 'local-player-id'

if (-not (Test-Path -LiteralPath $PlayerIdFile -PathType Leaf)) {
    $NewPlayerId = [Guid]::NewGuid().ToString('D')
    [System.IO.File]::WriteAllText($PlayerIdFile, $NewPlayerId, [System.Text.Encoding]::ASCII)
}

$PlayerIdText = ([System.IO.File]::ReadAllText($PlayerIdFile)).Trim()
$ParsedPlayerId = [Guid]::Empty
if (-not [Guid]::TryParse($PlayerIdText, [ref]$ParsedPlayerId) -or $ParsedPlayerId -eq [Guid]::Empty) {
    throw 'The saved local-player-id is invalid. The file was not replaced to avoid changing save ownership.'
}

$PortText = if ([string]::IsNullOrWhiteSpace($env:STARFORGE_PORT)) { '7777' } else { $env:STARFORGE_PORT }
$Port = 0
if (-not [int]::TryParse($PortText, [ref]$Port) -or $Port -lt 1 -or $Port -gt 65535) {
    throw 'STARFORGE_PORT must be a TCP port from 1 to 65535.'
}

# This package is intentionally loopback-only. Porthole, not Starforge, shares the port.
$env:STARFORGE_LOCAL_OFFLINE = '1'
$env:STARFORGE_LOCAL_GUESTS = '1'
$env:STARFORGE_BIND_ADDRESS = '127.0.0.1'
$env:STARFORGE_PORT = [string]$Port
$env:STARFORGE_LOCAL_PLAYER_ID = $ParsedPlayerId.ToString('D')
$env:STARFORGE_DATA_DIR = $DataRoot

Write-Host "Starforge private offline host is starting on 127.0.0.1:$Port."
Write-Host "Persistent data: $DataRoot"
Write-Host "Share TCP $Port only through Porthole with trusted guests. Do not expose it directly to the internet."
Write-Host 'Stop the server with Ctrl+C.'

& $ServerPath
exit $LASTEXITCODE
