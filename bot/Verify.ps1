#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ReferenceRoot,
    [Parameter(Mandatory)][string]$Python,
    [Parameter(Mandatory)][string]$Opus,
    [Parameter(Mandatory)][string]$Dave,
    [string]$PackageSource = "https://api.nuget.org/v3/index.json",
    [string]$VoiceSource = "$PSScriptRoot/.artifacts/Discord.Net",
    [switch]$Measure
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:BOT_REFERENCE_SRC = (Resolve-Path -LiteralPath (Join-Path $ReferenceRoot 'src')).Path
$env:BOT_PYTHON = (Resolve-Path -LiteralPath $Python).Path
$env:BOT_OPUS = (Resolve-Path -LiteralPath $Opus).Path
$env:BOT_DAVE = (Resolve-Path -LiteralPath $Dave).Path
if ((Get-FileHash -LiteralPath $env:BOT_DAVE).Hash -ne '1764D01A717ACC27E6F89D168B26674289999B36FF4690FD963E8C4ACF84602E') {
    throw 'libdave Windows x64 v1.3.0 required'
}
if ((Get-FileHash -LiteralPath $env:BOT_OPUS).Hash -ne 'C84DA836E8D92421AC305842CFE5A724898ED09D340D46B129E210BDC9448131') {
    throw 'Reviewed discord.py Opus x64 required'
}
Get-Command ffmpeg -CommandType Application | Out-Null
Set-Location -LiteralPath $PSScriptRoot
$work = Join-Path $PSScriptRoot '.artifacts'
$env:TEMP = $env:TMP = (New-Item -ItemType Directory -Force "$work/temp").FullName
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_HOME = "$work/home"
$env:NUGET_PACKAGES = "$work/packages"
$env:NUGET_HTTP_CACHE_PATH = "$work/http"
$env:NUGET_SCRATCH = "$work/scratch"
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:UseSharedCompilation = 'false'
$env:BOT_SOAK = $env:BOT_BENCH = '0'
$env:BOT_ASSEMBLY = $null
& $env:BOT_PYTHON -IB voice_sdk.py $VoiceSource
dotnet restore DiscordBot.slnx --locked-mode --source $PackageSource -p:NuGetAudit=true -p:NuGetAuditMode=all -warnaserror -m:1
dotnet build DiscordBot.slnx -c Release --no-restore -m:1 -warnaserror
dotnet format DiscordBot.slnx --no-restore --verify-no-changes --severity warn --exclude .artifacts/voice-sdk
dotnet src/DiscordBot.Worker/bin/Release/net10.0/DiscordBot.Worker.dll --self-test
dotnet test DiscordBot.slnx -c Release --no-build -m:1
dotnet publish src/DiscordBot.Worker -c Release --no-restore -m:1 -r linux-arm64 --self-contained true -o "$work/arm"
foreach ($file in 'DiscordBot.Worker', 'libe_sqlite3.so', 'libcoreclr.so', 'libSkiaSharp.so') {
    $header = Get-Content -LiteralPath "$work/arm/$file" -AsByteStream -TotalCount 20
    if ([BitConverter]::ToUInt32($header,0) -ne 0x464c457f -or $header[4] -ne 2 -or [BitConverter]::ToUInt16($header,18) -ne 183) {
        throw "ARM64 ELF check failed for $file"
    }
}
$env:BOT_ASSEMBLY = "$work/arm/DiscordBot.Worker.dll"
dotnet test -c Release --no-build -m:1 --filter FullyQualifiedName~EmbeddedSymbols
if ($Measure) {
    $env:BOT_BENCH = '1'
    dotnet test -c Release --no-build -m:1 --filter FullyQualifiedName~MeasurementTests --logger 'console;verbosity=detailed'
    $env:BOT_SOAK = '1'
    dotnet test -c Release --no-build -m:1 --filter FullyQualifiedName~AudioTests --logger 'console;verbosity=detailed'
}
