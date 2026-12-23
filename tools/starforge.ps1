[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet("help", "doctor", "restore", "build", "test", "client", "run", "server", "publish", "clean")]
    [string]$Command = "help",

    [Parameter(Position = 1)]
    [string]$Argument = "Release",

    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$Rest
)

$ErrorActionPreference = "Stop"
$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Set-Location $Root
$Solution = "AbyssalStarForge.slnx"

function Show-Help {
    @"
Starforge developer commands

  .\tools\starforge.ps1 doctor
  .\tools\starforge.ps1 restore
  .\tools\starforge.ps1 build Release
  .\tools\starforge.ps1 test Release
  .\tools\starforge.ps1 client
  .\tools\starforge.ps1 server
  .\tools\starforge.ps1 publish win-x64
  .\tools\starforge.ps1 clean

Published client includes the .NET runtime and game content.
A Vulkan-capable graphics driver is still required on the target PC.
"@
}

function Require-DotNet {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) {
        throw ".NET SDK not found. Install SDK 10.0.4xx to build from source; use the self-contained demo artifact on PCs without .NET."
    }
    $sdks = & dotnet --list-sdks
    if (-not ($sdks | Where-Object { $_ -match '^10\.' })) {
        throw ".NET 10 SDK is required (global.json pins 10.0.404)."
    }
}

switch ($Command) {
    "help" { Show-Help }
    "doctor" {
        Write-Host "Starforge root: $Root"
        if (Get-Command dotnet -ErrorAction SilentlyContinue) {
            & dotnet --info
            if (-not ((& dotnet --list-sdks) | Where-Object { $_ -match '^10\.' })) {
                Write-Warning ".NET 10 SDK is missing; source builds are unavailable."
            }
        } else {
            Write-Warning "dotnet is not installed."
        }
        if (-not (Test-Path "Data/Prototypes")) { throw "Data/Prototypes is missing." }
        Write-Host "OK: Data/Prototypes"
        Write-Host "Client graphics: Vulkan 1.3-capable driver required."
    }
    "restore" {
        Require-DotNet
        & dotnet restore $Solution
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "build" {
        Require-DotNet
        & dotnet build $Solution -c $Argument
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "test" {
        Require-DotNet
        $testResults = Join-Path ([System.IO.Path]::GetTempPath()) ("starforge-tests-" + [guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Force -Path $testResults | Out-Null
        $logPath = Join-Path $testResults "test-output.log"
        & dotnet test $Solution -c $Argument --logger "trx;LogFileName=starforge-tests.trx" --results-directory $testResults *> $logPath
        $testExit = $LASTEXITCODE
        if ($testExit -ne 0) { Get-Content $logPath }
        & python tools/report-test-groups.py --trx (Join-Path $testResults "starforge-tests.trx")
        $reportExit = $LASTEXITCODE
        Remove-Item $testResults -Recurse -Force -ErrorAction SilentlyContinue
        if ($testExit -ne 0) { exit $testExit }
        if ($reportExit -ne 0) { exit $reportExit }
    }
    { $_ -in "client", "run" } {
        Require-DotNet
        & dotnet run --project src/Client/Client.csproj -c Debug -- @Rest
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "server" {
        Require-DotNet
        & dotnet run --project src/Server/Server.csproj -c Debug -- @Rest
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "publish" {
        Require-DotNet
        $rid = if ($Argument -and $Argument -ne "Release") { $Argument } else {
            if ($env:OS -eq "Windows_NT") { "win-x64" } else { "linux-x64" }
        }
        $output = "artifacts/Starforge-Client-$rid"
        New-Item -ItemType Directory -Force -Path "artifacts" | Out-Null
        & dotnet publish src/Client/Client.csproj -c Release -r $rid --self-contained true -p:PublishReadyToRun=false -o $output
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        Write-Host "Published to: $output"
        Write-Host "Copy the entire folder and launch Starforge.Client.exe (Windows) or Starforge.Client (Linux)."
    }
    "clean" {
        Require-DotNet
        & dotnet clean $Solution
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        Get-ChildItem -Path . -Directory -Recurse -Force |
            Where-Object { $_.Name -in "bin", "obj" } |
            Sort-Object FullName -Descending |
            Remove-Item -Recurse -Force
        Remove-Item "artifacts" -Recurse -Force -ErrorAction SilentlyContinue
    }
}
