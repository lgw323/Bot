#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Check','Run','Recover')][string]$Mode = 'Check',
    [switch]$Approved,
    [switch]$Faults,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or (($Mode -ne 'Check') -ne $Approved.IsPresent) -or ($SelfTest -and $Approved) -or
    ($Faults -and $Mode -ne 'Run')) {
    throw 'Windows required. Only Run or Recover requires separate authorization and -Approved.'
}

function Read-TrialInput([string]$Path) {
    $file = Get-Item -LiteralPath $Path -Force
    if ($file.LinkType -or $file.Length -gt 32768) { throw 'Invalid input' }
    $data = [IO.File]::ReadAllText($file.FullName).Trim()
    if ($file.Extension -eq '.dpapi') {
        $secret = ConvertTo-SecureString $data
        try { $data = [Net.NetworkCredential]::new('', $secret).Password }
        finally { $secret.Dispose() }
    }
    ConvertFrom-Json -InputObject $data -AsHashtable -Depth 3
}

function New-TrialSite($Inspection, $Private, $Ids, $Scope) {
    $site = @{ Register=$true; Relay=$true }
    foreach ($name in 'App','Guild','General','Music','AdminChannel','VoiceChannel','MoveChannel') {
        $id = $Ids[$name]
        if ($id -isnot [string] -or $id -cnotmatch '^[1-9][0-9]{16,18}$' -or
            $id -cne $Inspection[$name] -or $id -cne $Private[$name]) { throw 'Trial mismatch' }
        $site[$name] = $id
    }
    if ($Private.Personal -isnot [bool] -or !$Private.Personal -or $Private.Original -cne $site.Guild -or
        $Scope.TrialApp -cne $site.App -or $Scope.Management -cne $site.Guild -or
        $Scope.App -cne $Private.Production -or $Scope.Log -cne $Private.ProductionLog -or
        $Scope.Owner -cne $Private.Master -or [Convert]::FromBase64String($Private.ReceiptKey).Length -ne 32) {
        throw 'Binding mismatch'
    }
    foreach ($key in 'Production','ProductionLog','Master','Category') { $site[$key] = $Private[$key] }
    $site.Codex = $Scope.Codex
    $idsOnly = @($site.Values | Where-Object { $_ -isnot [bool] })
    if ($idsOnly.Count -ne 12 -or ($idsOnly | Sort-Object -Unique).Count -ne 12) { throw 'Duplicate' }
    foreach ($key in 'Main','Music','Admin','Log','Codex') {
        if ($Scope[$key] -cnotmatch '^[1-9][0-9]{16,18}$' -or
            $Scope[$key] -in @($site.General,$site.Music,$site.AdminChannel,$site.VoiceChannel,$site.MoveChannel)) {
            throw 'Channel overlap'
        }
    }
    $site.Secret = $Inspection.Secret
    $site
}

function Assert-TrialState([string]$Action, [bool]$Pending, [bool]$Partial, [bool]$Review) {
    if ($Partial -or ($Action -ne 'Recover' -and ($Pending -or $Review)) -or ($Action -eq 'Recover' -and !$Pending)) {
        throw 'Review receipts'
    }
}

if ($SelfTest) {
    $ids = @{}
    $id = [long]100000000000000000
    foreach ($name in 'App','Guild','General','Music','AdminChannel','VoiceChannel','MoveChannel') {
        $ids[$name] = (++$id).ToString()
    }
    $binding = $ids.Clone()
    foreach ($name in 'Production','ProductionLog','Master','Category') { $binding[$name] = (++$id).ToString() }
    $binding.Personal = $true
    $binding.Original = $ids.Guild
    $binding.ReceiptKey = [Convert]::ToBase64String([byte[]]::new(32))
    $scope = @{ TrialApp=$ids.App; Management=$ids.Guild; App=$binding.Production; Owner=$binding.Master;
        Main=(++$id).ToString(); Music=(++$id).ToString(); Admin=$binding.ProductionLog; Log=$binding.ProductionLog; Codex=(++$id).ToString() }
    $null = New-TrialSite $ids $binding $ids $scope
    Assert-TrialState Check $false $false $false
    Assert-TrialState Run $false $false $false
    Assert-TrialState Recover $true $false $true
    foreach ($bad in @(
        { Assert-TrialState Check $true $false $false }, { Assert-TrialState Check $false $false $true },
        { Assert-TrialState Run $true $false $false }, { Assert-TrialState Run $false $false $true },
        { Assert-TrialState Recover $false $false $false }, { Assert-TrialState Recover $true $true $false },
        { $wrong=$scope.Clone(); $wrong.Main=$ids.General; New-TrialSite $ids $binding $ids $wrong },
        { $wrong=$scope.Clone(); $wrong.App=$ids.App; New-TrialSite $ids $binding $ids $wrong },
        { $wrong=$ids.Clone(); $wrong.Guild=$ids.App; New-TrialSite $wrong $binding $ids $scope }
    )) {
        try { $null = & $bad } catch { continue }
        throw 'Unsafe trial accepted'
    }
    'PASS synthetic bindings, isolation and recovery gates'
    return
}

$bot = (Resolve-Path "$PSScriptRoot/..").Path
$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DiscordBot-Trial65'
$phase = Join-Path $root 'phase10'
$pending = Join-Path $phase 'pending.bin'
$review = Join-Path $phase 'review.required'
$lease = $build = $null
$stage = 'Windows profile, protected inputs and channel bindings'
try {
    foreach ($path in $root,$phase,"$bot/.artifacts") {
        if ((Get-Item -LiteralPath $path -Force).LinkType) { throw 'Link' }
    }
    $lease = [IO.FileStream]::new("$phase/trial.lock",'CreateNew','Write','None',1,[IO.FileOptions]::DeleteOnClose)
    $private = Read-TrialInput "$phase/private.dpapi"
    $site = New-TrialSite (Read-TrialInput "$root/inspection.dpapi") $private (Read-TrialInput "$bot/.artifacts/trial-ids.json") (Read-TrialInput "$phase/scope.dpapi")
    $pin = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($site.Codex)))
    if (!(Get-Content -Raw -LiteralPath "$bot/src/DiscordBot.Worker/TrialRun.cs").Contains('"' + $pin + '"')) { throw 'Pin' }
    $stage = 'pending.bin, pending.bin.new or review.required'
    $hasReceipt = Test-Path -LiteralPath $pending
    $partial = Test-Path -LiteralPath "$pending.new"
    $held = Test-Path -LiteralPath $review
    "Pending=$hasReceipt Partial=$partial Review=$held"
    foreach ($path in $pending,$review) {
        if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).LinkType -or [IO.Directory]::Exists($path))) { throw 'Unsafe path' }
    }
    Assert-TrialState $Mode $hasReceipt $partial $held
    $stage = 'offline restore, private Trial.html and native DLLs'
    $build = Join-Path "$bot/.artifacts" ('private-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $build
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
    if (![IO.Path]::IsPathFullyQualified($packages) -or $packages -notmatch '^[A-Za-z]:[\\/]') { throw 'Local cache required' }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:UseSharedCompilation = 'false'
    foreach ($project in "$bot/src/DiscordBot.Worker","$bot/../watch-server/WatchRelay.csproj") {
        dotnet restore $project --locked-mode --source $packages -p:NuGetAudit=false --artifacts-path $build -m:1 | Out-Null
    }
    & "$PSScriptRoot/Verify-Trial.ps1" -PrivateBuild $build | Out-Null
    $stage = 'TestServer.Parse and offline Worker check'
    $inputJson = ConvertTo-Json -InputObject $site -Compress
    $exe = "$build/trial/DiscordBot.Worker.exe"
    $inputJson | & $exe --check-trial | Out-Null
    'PASS offline Worker, app, personal guild and five channels. Discord permissions not queried.'
    if ($Mode -eq 'Check') { return }
    $stage = 'private Pi approval and health'
    $health = Join-Path $HOME 'Documents/Codex/pi-operations-current/pi-status/TrialHealth.ps1'
    . $health
    $null = Get-Phase10Health -Personal $true
    $stage = 'live trial or receipt recovery. Do not repeat before review'
    $recover = $Mode -eq 'Recover'
    $options = @{ Original=$private.Original; Personal=$true; Cleanup=$true; Recover=$recover; Codex=$true }
    if ($Faults) { $options.Faults = $true }
    $before = @(Get-ChildItem -LiteralPath $phase -Filter 'trial-windows-*.jsonl' -Name)
    if (!$held) { [IO.File]::Open($review,'CreateNew','Write','None').Dispose() }
    # Never pass credentials as process arguments, environment variables or files.
    @('APPROVED_PRIVATE_PHASE10',$inputJson,($options | ConvertTo-Json -Compress),$private.ReceiptKey,'') | & $exe --combined-discord-test
    $reports = @(Get-ChildItem -LiteralPath $phase -Filter 'trial-windows-*.jsonl' -File | Where-Object Name -notin $before)
    if ($reports.Count -ne 1 -or (Test-Path $pending) -or (Test-Path "$pending.new")) { throw 'Incomplete' }
    $last = Get-Content -LiteralPath $reports[0].FullName -Tail 1 | ConvertFrom-Json -AsHashtable
    if ($last.kind -ne 'end' -or $last.value.pending -ne 0 -or $last.value.auto['cleanup.done'] -ne 1 -or
        $last.value.auto.Keys -match '^error\.') { throw 'Review' }
    if ($held) { 'Receipts recovered. Reconcile any unacknowledged sends before clearing review.required.' }
    else { Remove-Item -LiteralPath $review }
} catch {
    throw "Private trial stopped. Check $stage."
} finally {
    if ($lease) { $lease.Dispose() }
    if ($build -and [IO.Path]::GetDirectoryName($build) -eq (Join-Path $bot '.artifacts') -and
        [IO.Path]::GetFileName($build) -match '^private-[0-9a-f]{32}$' -and (Test-Path -LiteralPath $build)) {
        Remove-Item -LiteralPath $build -Recurse -Force
    }
}
