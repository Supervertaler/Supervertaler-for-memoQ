# Runs a harness with the user's real data folder and settings shielded.
#
#   powershell -NoProfile -File tools\run-harness.ps1 -Harness tools\<name>-test.ps1 [harness arguments]
#
# Three layers, because each has failed on its own before:
#
# 1. A temporary data folder. The harness runs inside harness-host.ps1, which
#    loads this checkout's build and points every copy of core's
#    SupervertalerPaths at a fresh folder under %TEMP% (and SharedSettings at a
#    fresh settings folder) BEFORE the harness starts. The harness then finds
#    the same assemblies already loaded. Everything that hangs off the data
#    folder - bridge.json, termbases.txt, prompts, banks, the licence - lands in
#    the temporary one, which is deleted afterwards.
#
# 2. A check on the real data folder (and the team folder, if config.json names
#    one). Before and after the run, every file in the folder is listed with its size and last-write
#    time, and the list is hashed. If the hash differs, the run FAILS (exit 99)
#    and the changed files are named. Contents are not hashed: the folder holds
#    gigabytes (speech models, databases), and a write always moves the
#    last-write time. Something else writing there during the run (Synology,
#    Trados, Workbench) will trip it too; the file list says which.
#
# 3. The settings snapshot. Constructing an EngineContext seeds the shared
#    settings file from whatever settings object it was handed; in a harness
#    that is a bare defaults object, and since seeding only fills gaps, one
#    unguarded run would blank the user's selected prompt. SharedSettings is
#    redirected by the host, but the files are still snapshotted and put back
#    (only when they differ), in case a harness loads a second copy of the DLL.
#
# SUPERVERTALER_HARNESS=1 is set for the run: it stops the plugin seeding the
# settings from harness defaults and resolving the user's real API key.
param(
    [Parameter(Mandatory = $true)][string]$Harness,
    [Parameter(ValueFromRemainingArguments = $true)][object[]]$HarnessArgs
)

$ErrorActionPreference = 'Stop'

foreach ($p in 'memoQ', 'Supervertaler.MemoQ.Preview') {
    if (Get-Process -Name $p -ErrorAction SilentlyContinue) {
        Write-Host "REFUSED: $p is running. Close memoQ first (a harness bridge would take over its handshake)."
        exit 98
    }
}

$Harness = (Resolve-Path $Harness).Path

# ---- the real folders, found the way core finds them ------------------------
$configFile = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Supervertaler\config.json'
$config = if (Test-Path $configFile) { Get-Content $configFile -Raw -Encoding UTF8 | ConvertFrom-Json } else { $null }
function Get-RealDataFolder {
    if ($config -and $config.user_data_path) { return [string]$config.user_data_path }
    return Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Supervertaler'
}

function Get-FolderFingerprint([string]$root) {
    $lines = New-Object 'System.Collections.Generic.List[string]'
    if (Test-Path $root) {
        foreach ($f in [IO.Directory]::EnumerateFiles($root, '*', [IO.SearchOption]::AllDirectories)) {
            $i = New-Object IO.FileInfo $f
            $lines.Add(('{0}|{1}|{2}' -f $f.Substring($root.Length), $i.Length, $i.LastWriteTimeUtc.Ticks))
        }
    }
    $lines.Sort([StringComparer]::OrdinalIgnoreCase)
    $sha = [Security.Cryptography.SHA256]::Create()
    $hash = -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($lines -join "`n"))) | ForEach-Object { $_.ToString('x2') })
    return [pscustomobject]@{ Hash = $hash; Lines = $lines }
}

$realData = Get-RealDataFolder
# A team folder holds banks and prompts for several people, so it is checked too.
$watched = @($realData)
if ($config -and $config.team_folder -and (Test-Path ([string]$config.team_folder))) { $watched += [string]$config.team_folder }
# The newest memoQ, as build.sh picks it - or the one a harness is pointed at
# with -MemoQPath (the smoke test against memoQ 11), so the host resolves the
# same memoQ's assemblies as the harness does.
$memoQ = $null
for ($i = 0; $i -lt $HarnessArgs.Count - 1; $i++) {
    if ([string]$HarnessArgs[$i] -eq '-MemoQPath') {
        $given = [string]$HarnessArgs[$i + 1]
        if (-not (Test-Path $given)) { Write-Host "REFUSED: memoQ not found at $given"; exit 98 }
        $memoQ = Get-Item $given
    }
}
if (-not $memoQ) {
    $memoQ = Get-ChildItem (Join-Path $env:ProgramFiles 'memoQ') -Directory -Filter 'memoQ-*' -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName 'memoQ.exe') } |
        Sort-Object { (Get-Item (Join-Path $_.FullName 'memoQ.exe')).VersionInfo.FileVersionRaw } | Select-Object -Last 1
}
if (-not $memoQ) { Write-Host "REFUSED: no memoQ installation under $env:ProgramFiles\memoQ"; exit 98 }

$work = Join-Path ([IO.Path]::GetTempPath()) ('sv-harness-' + [Guid]::NewGuid().ToString('N'))
$tempData = Join-Path $work 'data'
$tempSettings = Join-Path $work 'settings'
New-Item -ItemType Directory -Path $tempData, $tempSettings | Out-Null

# ---- the settings snapshot (layer 3) ----------------------------------------
$dir = Join-Path $env:LOCALAPPDATA 'Supervertaler.memoQ'
$protected = @('shared.txt', 'instructions.txt', 'memory-bank-projects.txt', 'document-files.txt') |
    ForEach-Object { Join-Path $dir $_ }
$modelDir = Join-Path $dir 'models'
if (Test-Path $modelDir) {
    $protected += (Get-ChildItem -Path $modelDir -Filter *.txt -File | ForEach-Object { $_.FullName })
}
$before = @{}
foreach ($path in $protected) {
    $before[$path] = if (Test-Path $path) { [IO.File]::ReadAllBytes($path) } else { $null }
}

$fingerprintsBefore = @($watched | ForEach-Object { Get-FolderFingerprint $_ })
$harnessExit = 1
try {
    $env:SUPERVERTALER_HARNESS = '1'
    # For the harnesses: where things are, so none of them names a path.
    $env:SV_REPO = Split-Path $PSScriptRoot -Parent
    $env:SV_MEMOQ_PATH = $memoQ.FullName
    $env:SV_TEST_DATA = $tempData
    $env:SV_TEST_SETTINGS = $tempSettings
    # Read-only use only: the tests that check something was NOT written there,
    # and the two that compare against the user's live database or prompt.
    $env:SV_REAL_DATA = $realData

    $hostScript = Join-Path $PSScriptRoot 'harness-host.ps1'
    & powershell -NoProfile -ExecutionPolicy Bypass -File $hostScript -Harness $Harness @HarnessArgs
    # Passed on, or a harness that reports FAIL still ends this script with 0.
    $harnessExit = $LASTEXITCODE
}
finally {
    foreach ($v in 'SUPERVERTALER_HARNESS', 'SV_REPO', 'SV_MEMOQ_PATH', 'SV_TEST_DATA', 'SV_TEST_SETTINGS', 'SV_REAL_DATA') {
        Remove-Item "Env:$v" -ErrorAction SilentlyContinue
    }

    # Written back only when different, so an untouched file keeps its timestamp.
    foreach ($path in $protected) {
        $bytes = $before[$path]
        if ($null -ne $bytes) {
            $now = if (Test-Path $path) { [IO.File]::ReadAllBytes($path) } else { $null }
            if ($null -eq $now -or [Convert]::ToBase64String($now) -ne [Convert]::ToBase64String($bytes)) {
                [IO.File]::WriteAllBytes($path, $bytes)
            }
        }
        elseif (Test-Path $path) { Remove-Item $path -Force }
    }
    if (Test-Path $modelDir) {
        Get-ChildItem -Path $modelDir -Filter *.txt -File |
            Where-Object { -not $before.ContainsKey($_.FullName) } |
            Remove-Item -Force
    }

    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

$changed = $false
for ($w = 0; $w -lt $watched.Count; $w++) {
    $fingerprintBefore = $fingerprintsBefore[$w]
    $fingerprintAfter = Get-FolderFingerprint $watched[$w]
    Write-Host "[real data folder $($watched[$w]) : $($fingerprintBefore.Lines.Count) files, before $($fingerprintBefore.Hash.Substring(0, 16)) after $($fingerprintAfter.Hash.Substring(0, 16))]"
    if ($fingerprintAfter.Hash -eq $fingerprintBefore.Hash) { continue }
    $changed = $true
    $old = New-Object 'System.Collections.Generic.HashSet[string]' (,[string[]]$fingerprintBefore.Lines)
    $afterNames = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($l in $fingerprintAfter.Lines) { [void]$afterNames.Add(($l -split '\|')[0]) }
    Write-Host "FAIL $($watched[$w]) changed during this run:"
    foreach ($l in $fingerprintAfter.Lines) { if (-not $old.Contains($l)) { Write-Host "  new or changed: $(($l -split '\|')[0])" } }
    foreach ($l in $fingerprintBefore.Lines) {
        $name = ($l -split '\|')[0]
        if (-not $afterNames.Contains($name)) { Write-Host "  removed: $name" }
    }
}
if ($changed) { exit 99 }

exit $harnessExit
