#requires -Version 7.4
# Use restored projects and synthetic settings only. No Discord login or saved trial account.
param(
    [string]$Opus = "$PSScriptRoot/../../.venv/Lib/site-packages/discord/bin/libopus-0.x64.dll",
    [string]$Sodium = "$HOME/.nuget/packages/dsharpplus.voicenext.natives/1.0.0/runtimes/win-x64/native/libsodium.dll",
    [switch]$Browser,
    [string]$PrivateBuild
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows) { throw 'Windows x64 required' }
$bot = (Resolve-Path "$PSScriptRoot/..").Path
$work = "$bot/.artifacts"
$page = (Resolve-Path "$work/trial/Trial.html").Path
$out = "$work/trial-check"
$publishArgs = @()
if ($PrivateBuild) {
    if ($Browser) { throw 'Choose one trial mode' }
    $out = "$PrivateBuild/trial"
    $publishArgs = @('--artifacts-path', $PrivateBuild)
}
Get-Command ffmpeg -CommandType Application | Out-Null

function Copy-VerifiedNative([string]$File, [string]$Name, [string]$Hash) {
    if ((Get-FileHash -LiteralPath $File).Hash -ne $Hash) { throw "Check $Name" }
    Copy-Item -LiteralPath $File -Destination "$out/$Name"
}

dotnet publish "$bot/src/DiscordBot.Worker" -c Release --no-restore -r win-x64 --self-contained false "-p:TrialPage=$page" -o $out -m:1 @publishArgs
dotnet publish "$bot/../watch-server/WatchRelay.csproj" -c Release --no-restore -o "$out/watch" -m:1 @publishArgs
Copy-VerifiedNative "$work/input/bin/libdave.dll" libdave.dll '1764D01A717ACC27E6F89D168B26674289999B36FF4690FD963E8C4ACF84602E'
Copy-VerifiedNative $Opus opus.dll 'C84DA836E8D92421AC305842CFE5A724898ED09D340D46B129E210BDC9448131'
Copy-VerifiedNative $Sodium libsodium.dll 'F1485CE247CE946E2C17EE2C56811C22838703309C7944A03867BBC45CE91CF9'
$icons = New-Item -ItemType Directory -Force "$out/icons"
Copy-Item -Path "$bot/assets/music/mp_*.png" -Destination $icons.FullName
if ($PrivateBuild) { return }

$fake = @{Register=$true; Relay=$true}
$id = [long]100000000000000000
foreach ($key in 'App','Production','Master','Category','Guild','General','Music','AdminChannel','VoiceChannel','MoveChannel','ProductionLog','Codex') {
    $fake[$key] = (++$id).ToString()
}
$fake.Secret = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes($fake.App)).TrimEnd('=') + '.synthetic.' + [guid]::NewGuid().ToString('N')
$mode = if ($Browser) { '--guide-browser' } else { '--guide-check' }
$fake | ConvertTo-Json -Compress | & "$out/DiscordBot.Worker.exe" $mode
