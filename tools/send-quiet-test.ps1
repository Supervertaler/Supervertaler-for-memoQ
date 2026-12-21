# Bridge mode during a Send to memoQ (docs/design/memoq-review-grid.md, step 1).
#
# While the companion window's send is running, a row with nothing staged gets
# NO result - a null entry, not an error and never an empty translation - so
# memoQ's Progress window ends without warnings. Outside a send, the same row
# still gets the "No staged translation" error, and every way a send can end
# (an end, a newer send, a lapsed window) must bring that error back.
#
# Real engine, real bridge, real HTTP, and memoQ's array overload called the way
# Pre-translate calls it. Run through tools\run-harness.ps1 only.
#
# ASCII only: Windows PowerShell 5.1 misreads a file without a byte order mark.
$ErrorActionPreference = 'Stop'
if (-not $env:SUPERVERTALER_HARNESS) { Write-Host 'Run this through tools\run-harness.ps1, never directly.'; exit 2 }
if (Get-Process memoQ -ErrorAction SilentlyContinue) { throw 'memoQ is running: this harness starts its own bridge. Close memoQ first.' }
if (Get-Process Supervertaler.MemoQ.Preview -ErrorAction SilentlyContinue) { throw 'The Supervertaler preview tool is running; it would connect to this harness bridge.' }
$MemoQPath = $env:SV_MEMOQ_PATH
$Bin = "$PSScriptRoot\..\src"

# Compiled resolver: the bridge answers on thread-pool threads, where a
# scriptblock handler cannot run (see bridgemode-test.ps1).
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

public static class SendQuietResolver
{
    static string[] probe;
    [ThreadStatic] static Dictionary<string, bool> inFlight;

    public static void Attach(string[] dirs)
    {
        probe = dirs;
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
    }

    static Assembly Resolve(object sender, ResolveEventArgs e)
    {
        string name = new AssemblyName(e.Name).Name;
        if (inFlight == null) inFlight = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (inFlight.ContainsKey(name)) return null;
        inFlight[name] = true;
        try
        {
            foreach (string dir in probe)
            {
                string candidate = Path.Combine(dir, name + ".dll");
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        }
        catch { return null; }
        finally { inFlight.Remove(name); }
    }
}
'@
[SendQuietResolver]::Attach([string[]]@($MemoQPath, "$MemoQPath\Addins", "$Bin\Supervertaler.MemoQ\bin\Release"))

$common = [Reflection.Assembly]::LoadFrom("$MemoQPath\MemoQ.Addins.Common.dll")
$main   = [Reflection.Assembly]::LoadFrom("$Bin\Supervertaler.MemoQ\bin\Release\Supervertaler.MemoQ.dll")
$S = [Reflection.BindingFlags]'NonPublic,Public,Static'

$fails = 0
function Check($ok, $label) {
    if (-not $ok) { $script:fails++ }
    Write-Host "$(if ($ok) {'PASS'} else {'FAIL'}) $label"
}

$builder = $common.GetType('MemoQ.Addins.Common.DataStructures.SegmentBuilder')
$xmlConv = $common.GetType('MemoQ.Addins.Common.Utils.SegmentXMLConverter')
function Seg($t) { $builder.GetMethod('CreateFromString').Invoke($null, @($t)) }
function Xml($s) {
    if ($null -eq $s) { return '<null>' }
    return $xmlConv.GetMethod('ConvertSegment2Xml').Invoke($null, @($s, $true, $false))
}

# --- an engine in bridge mode (as bridgemode-test.ps1 builds it) -------------
$generalT  = $main.GetType('Supervertaler.MemoQ.Settings.SupervertalerGeneralSettings')
$secureT   = $main.GetType('Supervertaler.MemoQ.Settings.SupervertalerSecureSettings')
$settingsT = $main.GetType('Supervertaler.MemoQ.Settings.SupervertalerSettings')
$general = [Activator]::CreateInstance($generalT)
$generalT.GetProperty('BridgeMode').SetValue($general, $true)
$sharedT = $main.GetType('Supervertaler.MemoQ.Core.SharedSettings')
$sharedT.GetProperty('BridgeMode', $S).SetValue($null, $true)
# A cloud provider with no key under the harness: a row that wrongly went to the
# model would come back with a different error, never a translation.
$sharedT.GetProperty('Provider', $S).SetValue($null, 'Anthropic')
$settings = $settingsT.GetMethod('Create').Invoke($null, @($general, [Activator]::CreateInstance($secureT)))

$engineT = $main.GetType('Supervertaler.MemoQ.SupervertalerMTEngine')
$engine = [Activator]::CreateInstance($engineT, [Reflection.BindingFlags]'Instance,Public,NonPublic', $null, @($settings, 'eng', 'nld'), $null)
$lookup = $engineT.GetMethod('CreateLookupSession').Invoke($engine, @())
$segT = (Seg 'x').GetType()
$mArr = $lookup.GetType().GetMethod('TranslateCorrectSegment', [Type[]]@($segT.MakeArrayType(), $segT.MakeArrayType(), $segT.MakeArrayType()))

Start-Sleep -Milliseconds 500
$hs = Get-Content "$env:SV_TEST_DATA\memoq\runtime\bridge.json" -Raw | ConvertFrom-Json
$base = "http://127.0.0.1:$($hs.port)"; $auth = @{ Authorization = "Bearer $($hs.token)" }
function POST($p, $o) {
    if ($null -eq $o) { return Invoke-RestMethod -Uri "$base$p" -Headers $auth -Method Post }
    Invoke-RestMethod -Uri "$base$p" -Headers $auth -Method Post -Body ($o | ConvertTo-Json -Depth 5) -ContentType 'application/json'
}

$send = $main.GetType('Supervertaler.MemoQ.Core.SendInProgress')
function Active { [bool]$send.GetProperty('Active', $S).GetValue($null) }

# One staged row between two unstaged ones, sent as Pre-translate sends them.
POST '/v1/stage' @{ pairs = @(@{ source = 'Second sentence.'; target = 'Tweede zin.' }); label = 'T' } | Out-Null
function PreTranslate {
    $arr = [Array]::CreateInstance($segT, 3)
    $arr[0] = Seg 'First sentence.'; $arr[1] = Seg 'Second sentence.'; $arr[2] = Seg 'Third sentence.'
    # The comma keeps PowerShell from unrolling the array, and its null entries with it.
    return , $mArr.Invoke($lookup, @($arr, $null, $null))
}
function Staged($r) { ($null -ne $r) -and ($null -eq $r.Exception) -and ((Xml $r.Translation) -eq 'Tweede zin.') }
function Erred($r) { ($null -ne $r) -and ($null -eq $r.Translation) -and ($null -ne $r.Exception) -and ($r.Exception.Message -like '*No staged translation*') }
function Describe($rs) { ($rs | ForEach-Object { if ($null -eq $_) { 'null' } elseif ($_.Exception) { 'error' } else { "'" + (Xml $_.Translation) + "'" } }) -join ', ' }

# ---- 1. ordinary Pre-translate keeps today's behaviour ---------------------
Check (-not (Active)) 'no send is in progress at the start'
$rs = PreTranslate
Check ($rs.Length -eq 3) "three results for three rows ($($rs.Length))"
Check ((Erred $rs[0]) -and (Erred $rs[2])) "outside a send, an unstaged row still gets the 'No staged translation' error: $(Describe $rs)"
Check (Staged $rs[1]) 'and the staged row is served'

# ---- 2. during a send: no result, no error; staged still served -------------
$b = POST '/v1/send/begin?seconds=60' $null
Check ($b.ok -and -not [string]::IsNullOrEmpty($b.token)) 'POST /v1/send/begin opens a window and returns a token'
Check (Active) 'a send is in progress'
$rs = PreTranslate
Check ($rs.Length -eq 3) "still three results ($($rs.Length))"
Check (($null -eq $rs[0]) -and ($null -eq $rs[2])) "during a send, an unstaged row gets NO result (null), not an error and not an empty translation: $(Describe $rs)"
Check (Staged $rs[1]) 'and the staged row is still served'

# ---- 3. the end that matters: success path --------------------------------
$e = POST '/v1/send/end?token=not-the-token' $null
Check ($e.ok -and -not $e.ended) 'an end with the wrong token closes nothing'
Check (Active) '  and the send is still in progress'
$e = POST ("/v1/send/end?token=" + $b.token) $null
Check ($e.ok -and $e.ended) 'an end with the send''s token closes it'
Check (-not (Active)) '  and no send is in progress'
$rs = PreTranslate
Check ((Erred $rs[0]) -and (Erred $rs[2])) "after the send ended, the error is back: $(Describe $rs)"
$e = POST ("/v1/send/end?token=" + $b.token) $null
Check (-not $e.ended) 'a second end of the same send changes nothing'

# ---- 4. a newer send replaces an older one; a late end cannot close it ------
$b1 = POST '/v1/send/begin?seconds=60' $null
$b2 = POST '/v1/send/begin?seconds=60' $null
Check ($b1.token -ne $b2.token) 'each send has its own token'
$e = POST ("/v1/send/end?token=" + $b1.token) $null
Check ((-not $e.ended) -and (Active)) 'the earlier send''s late end leaves the newer send open'
$e = POST ("/v1/send/end?token=" + $b2.token) $null
Check ($e.ended -and -not (Active)) 'the newer send''s own end closes it'

# ---- 5. failure path: a send that never ends (cancelled, crashed, timed out)
$b = POST '/v1/send/begin?seconds=1' $null
Check (Active) 'a one-second send is in progress'
Start-Sleep -Milliseconds 1500
Check (-not (Active)) 'with no end, the window lapses by itself'
$rs = PreTranslate
Check ((Erred $rs[0]) -and (Erred $rs[2])) "after it lapsed, an ordinary Pre-translate gets its error again: $(Describe $rs)"
$e = POST ("/v1/send/end?token=" + $b.token) $null
Check (-not $e.ended) 'an end that arrives after the window lapsed changes nothing'

# ---- 6. limits -------------------------------------------------------------
$b = POST '/v1/send/begin?seconds=0' $null
Check (Active) 'seconds=0 still opens a window (at least one second), never a closed one'
POST ("/v1/send/end?token=" + $b.token) | Out-Null
$begin = $send.GetMethod('Begin', $S)
$t = $begin.Invoke($null, @([TimeSpan]::FromDays(2)))
$until = [long]$send.GetField('_until', $S).GetValue($null)
$left = ($until - [Diagnostics.Stopwatch]::GetTimestamp()) / [double][Diagnostics.Stopwatch]::Frequency
Check ($left -le 1801 -and $left -gt 1700) "a window is never longer than 30 minutes ($([int]$left) s)"
[void]$send.GetMethod('End', $S).Invoke($null, @($t))
Check (-not (Active)) 'and it closes like any other'

# ---- 7. the routes are not assistant tools, and stay open when the licence lapses
$closed = $main.GetType('Supervertaler.MemoQ.Core.MemoQBridge').GetMethod('ClosedWhenLapsed', $S)
Check (-not $closed.Invoke($null, @('/v1/send/begin')) -and -not $closed.Invoke($null, @('/v1/send/end'))) `
    'the send routes are not in the assistant tool list'

POST '/v1/staged/clear' @{} | Out-Null
Write-Host ''
Write-Host "SEND QUIET TEST COMPLETE - $fails failure(s)"
if ($fails -gt 0) { exit 1 }
