# Started by run-harness.ps1, never on its own: runs one harness in this
# process after pointing the build's data and settings folders at temporary ones.
#
# The harnesses load the plugin with [Reflection.Assembly]::LoadFrom(<path>).
# LoadFrom of a path already loaded returns the assembly already loaded, so
# loading this checkout's build here first, and setting its statics, means the
# harness works against the temporary folders without knowing they exist.
# Each assembly compiles core in itself (the plugin, the termbase provider and
# the editor each have their own SupervertalerPaths), so each is set.
param(
    [Parameter(Mandatory = $true)][string]$Harness,
    [Parameter(ValueFromRemainingArguments = $true)][object[]]$HarnessArgs
)

$ErrorActionPreference = 'Stop'

foreach ($v in 'SV_REPO', 'SV_MEMOQ_PATH', 'SV_TEST_DATA', 'SV_TEST_SETTINGS', 'SV_REAL_DATA') {
    if (-not [Environment]::GetEnvironmentVariable($v)) {
        Write-Host "REFUSED: $v is not set. Run harnesses through tools\run-harness.ps1."
        exit 98
    }
}

# memoQ's own assemblies, from its install folder. Compiled C#, not a
# scriptblock: the harnesses that start the plugin's bridge load assemblies on
# thread-pool threads, which have no PowerShell runspace, and a scriptblock
# handler there recurses until the process dies with a StackOverflowException
# (the same reason bridgemode-test.ps1 compiles its own). It never throws, since
# every partial-name load (Add-Type -AssemblyName) passes through it and an
# exception here would become that load's error.
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

public static class HarnessHostResolver
{
    static string[] probe;
    [ThreadStatic] static HashSet<string> inFlight;

    public static void Attach(string[] dirs)
    {
        probe = dirs;
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
    }

    static Assembly Resolve(object sender, ResolveEventArgs e)
    {
        try
        {
            string name = new AssemblyName(e.Name).Name;
            if (inFlight == null) inFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!inFlight.Add(name)) return null;
            try
            {
                foreach (string dir in probe)
                {
                    string candidate = Path.Combine(dir, name + ".dll");
                    if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                }
                return null;
            }
            finally { inFlight.Remove(name); }
        }
        catch { return null; }
    }
}
'@
[HarnessHostResolver]::Attach([string[]]@($env:SV_MEMOQ_PATH, (Join-Path $env:SV_MEMOQ_PATH 'Addins')))

$static = [Reflection.BindingFlags]'Public,NonPublic,Static'
$builds = @(
    'src\Supervertaler.MemoQ\bin\Release\Supervertaler.MemoQ.dll',
    'src\Supervertaler.MemoQ.Terms\bin\Release\Supervertaler.MemoQ.Terms.dll',
    'src\Supervertaler.PromptEditor\bin\Release\Supervertaler.PromptEditor.exe'
) | ForEach-Object { Join-Path $env:SV_REPO $_ }

$shielded = @()
foreach ($path in $builds) {
    if (-not (Test-Path $path)) { Write-Host "REFUSED: not built: $path"; exit 98 }
    $asm = [Reflection.Assembly]::LoadFrom($path)

    $paths = $asm.GetType('Supervertaler.Core.SupervertalerPaths')
    if ($paths) {
        $paths.GetMethod('Set', $static).Invoke($null, [object[]]@([string]$env:SV_TEST_DATA))
        # Banks and prompts come from ContentRoot, which is a team folder when
        # config.json names one; pinned here so they come from the temporary
        # folder too. (A harness that calls Set again clears this, and core then
        # reads config.json once more: run-harness also checks the team folder.)
        $priv = [Reflection.BindingFlags]'NonPublic,Static'
        $paths.GetField('_contentRoot', $priv).SetValue($null, [string]$env:SV_TEST_DATA)
        $paths.GetField('_teamFolder', $priv).SetValue($null, $null)
        $paths.GetField('_teamFolderProblem', $priv).SetValue($null, $null)
        foreach ($p in 'Root', 'ContentRoot') {
            $v = [string]$paths.GetProperty($p, $static).GetValue($null)
            if ($v -ne $env:SV_TEST_DATA) { Write-Host "REFUSED: $($asm.GetName().Name)'s $p is $v"; exit 98 }
        }
    }
    $shared = $asm.GetType('Supervertaler.MemoQ.Core.SharedSettings')
    if ($shared) {
        $shared.GetProperty('DirectoryOverride', $static).SetValue($null, [string]$env:SV_TEST_SETTINGS)
    }
    if ($paths -or $shared) { $shielded += $asm }
}

# "-Name value" pairs back into named parameters: splatting an array passes
# "-Name" as a plain value. (build.sh's smoke test is called this way.)
$named = @{}
$positional = @()
for ($i = 0; $i -lt $HarnessArgs.Count; $i++) {
    $a = [string]$HarnessArgs[$i]
    if ($a -match '^-(\w+)$' -and $i + 1 -lt $HarnessArgs.Count) { $named[$Matches[1]] = $HarnessArgs[$i + 1]; $i++ }
    else { $positional += $HarnessArgs[$i] }
}

$exitCode = 1
try {
    & $Harness @named @positional
    $exitCode = if ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 0 }
}
catch {
    Write-Host "FAIL the harness stopped with an error: $($_.Exception.Message)"
    $exitCode = 1
}

# A harness that loaded a second copy of the build (another path, or a copy)
# ran that copy against the REAL folders; the data-folder check in
# run-harness.ps1 would show any write, but say plainly why.
$names = $shielded | ForEach-Object { $_.GetName().Name }
$others = [AppDomain]::CurrentDomain.GetAssemblies() |
    Where-Object { $names -contains $_.GetName().Name -and $shielded -notcontains $_ }
foreach ($o in $others) {
    Write-Host "FAIL a second copy of $($o.GetName().Name) was loaded from $($o.Location); that copy was not pointed at the temporary folders"
    $exitCode = 1
}
foreach ($a in $shielded) {
    $p = $a.GetType('Supervertaler.Core.SupervertalerPaths')
    if ($p) {
        $root = [string]$p.GetProperty('Root', $static).GetValue($null)
        # A harness may point it at a temporary folder of its own; back at the
        # real one means it called Reset, and anything after that was real.
        $real = $env:SV_REAL_DATA.TrimEnd('\')
        if ($root.TrimEnd('\') -eq $real -or $root.StartsWith($real + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Write-Host "FAIL $($a.GetName().Name)'s data folder was moved back to the real one ($root) during the run"
            $exitCode = 1
        }
    }
}

exit $exitCode
