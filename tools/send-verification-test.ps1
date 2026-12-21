# The companion's side of the check after a Send to memoQ (Send\SendVerification):
# how long it waits for memoQ's writes to reach the live link, and what it says.
#
# The plugin's side (which rows landed, and why the others did not) is
# tools\send-verify-test.ps1. Here the plugin is a fake, answering from a script
# of looks, on a clock that only moves when the check sleeps.
#
# Run through tools\run-harness.ps1. Opens no window. ASCII only.
$ErrorActionPreference = 'Stop'
if (-not $env:SUPERVERTALER_HARNESS) { Write-Host 'Run this through tools\run-harness.ps1, never directly.'; exit 2 }

$EditorExe = (Resolve-Path "$PSScriptRoot\..\src\Supervertaler.PromptEditor\bin\Release\Supervertaler.PromptEditor.exe").Path
$editor = [Reflection.Assembly]::LoadFrom($EditorExe)
$RefCopy = Join-Path $env:SV_TEST_DATA 'Supervertaler.PromptEditor.verify.dll'
Copy-Item $EditorExe $RefCopy -Force
[AppDomain]::CurrentDomain.add_AssemblyResolve([ResolveEventHandler]{
    param($s, $e)
    if ($e.Name -like 'Supervertaler.PromptEditor,*') { return $editor }
    return $null
})

$fails = 0
function Check($ok, $what, $detail = '') {
    if ($ok) { Write-Host "PASS  $what" } else { Write-Host "FAIL  $what  $detail"; $script:fails++ }
}

Add-Type -ReferencedAssemblies @($RefCopy) -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Linq;
using Supervertaler.PromptEditor.Send;

public class FakeVerify
{
    public long Now;
    public int Reads;
    public List<string> Log = new List<string>();

    // Each look: landed, quiet ms; the last repeats. Landed counts up over the
    // live link's lag as memoQ's writes arrive.
    public List<int[]> Looks = new List<int[]>();
    public int Staged = 10;
    public string Problem;
    public bool Throw;
    public int ListedRows = -1; // -1: one per row that did not land

    public SendVerification.Answer Read()
    {
        Reads++;
        if (Throw) throw new InvalidOperationException("connection refused");
        if (Problem != null) return new SendVerification.Answer { Connected = false, Problem = Problem };
        var look = Looks[Math.Min(Reads - 1, Looks.Count - 1)];
        var missing = Staged - look[0];
        var n = ListedRows < 0 ? missing : Math.Min(missing, ListedRows);
        return new SendVerification.Answer
        {
            Connected = true, Document = "Acme PROJ-001 manual.docx", Staged = Staged, Landed = look[0],
            QuietMs = look[1], Ms = 3, Truncated = n < missing,
            Rows = Enumerable.Range(1, n).Select(i => new SendVerification.Row
            {
                Source = "Sentence " + i, Reason = "not_asked",
                Explanation = "memoQ did not ask for this row during the send. It may be locked, or left out of Pre-translate."
            }).ToArray()
        };
    }

    public SendVerification.Report Run()
    {
        return SendVerification.Run(Read, s => Log.Add(s), ms => Now += ms, () => Now);
    }
}
'@

function Fake([int]$staged, $looks) {
    $f = New-Object FakeVerify
    $f.Staged = $staged
    foreach ($l in $looks) { $f.Looks.Add([int[]]@($l[0], $l[1])) }
    return $f
}
$emDash = [string][char]0x2014
function Clean($text) { return -not $text.Contains($emDash) }

Write-Host '--- everything landed'
$f = Fake 10 @(, @(10, 50))
$r = $f.Run()
Check ($f.Reads -eq 1 -and $f.Now -eq 0) 'all in at the first look: no wait' "reads $($f.Reads), waited $($f.Now)"
Check ($r.Checked -and $r.Summary -eq 'All 10 staged translations are in memoQ.' -and $null -eq $r.Details) 'says all 10 are in' $r.Summary
$f = Fake 1 @(, @(1, 50)); $r = $f.Run()
Check ($r.Summary -eq 'The staged translation is in memoQ.') 'one: said in the singular' $r.Summary

Write-Host '--- the live link lags behind memoQ'
$f = Fake 10 @(@(4, 0), @(7, 0), @(9, 100), @(10, 200))
$r = $f.Run()
Check ($f.Reads -eq 4 -and $r.Landed -eq 10 -and $f.Now -eq 1500) 'it looks again until the last write has arrived (1.5 s here)' "reads $($f.Reads), waited $($f.Now)"
Check (@($f.Log | Where-Object { $_ -like 'check of what landed after * ms: * of 10 in memoQ, live link quiet for * ms, checked in 3 ms' }).Count -eq 4) 'each look is logged with its time: how the lag is measured' ($f.Log -join ' | ')

Write-Host '--- some never land'
$f = Fake 10 @(@(7, 0), @(7, 1200), @(7, 3100))
$r = $f.Run()
Check ($f.Reads -eq 3 -and $r.Landed -eq 7) 'stops once the live link has been quiet for 3 s and two looks agree' "reads $($f.Reads)"
Check ($r.Summary.StartsWith('3 of 10 staged translations did not land:') -and $r.Summary.Contains([string][char]0x2022 + ' "Sentence 1": memoQ did not ask') -and -not $r.Summary.Contains('Row ')) 'names the rows and why' $r.Summary
Check ($null -ne $r.Details -and (Clean $r.Summary) -and (Clean $r.Details)) 'a details text too, no em dash anywhere'
$f = Fake 10 @(@(7, 5000), @(7, 5000))
$r = $f.Run()
Check ($f.Reads -eq 2) 'quiet already: one more look to confirm, no more' "reads $($f.Reads)"
$f = Fake 10 @(, @(7, 0))
$r = $f.Run()
Check ($f.Now -ge 30000 -and $f.Now -le 30500 -and $r.Landed -eq 7 -and @($f.Log | Where-Object { $_ -like '*stopped waiting after*' }).Count -eq 1) 'never quiet: stops after 30 s, and says so in the log' "waited $($f.Now)"
Check ($f.Reads -le 62) 'at most two looks a second' "reads $($f.Reads)"

Write-Host '--- the message at the end of the send'
$done = [string]$editor.GetType('Supervertaler.PromptEditor.Send.SendToMemoQ').GetField('DoneText').GetValue($null)
$note = 'TMs and LiveDocs corpora are now deselected in Pre-translate for this project.'
$f = Fake 4 @(, @(3, 9000)); $f.Looks[0] = [int[]]@(3, 9000)
$partial = $f.Run()
$m = [Supervertaler.PromptEditor.Send.SendVerification]::Compose("$done $note", $done, $partial)
$mLines = @($m -split "`n")
Check ($mLines[0] -eq 'Sent to memoQ. Pre-translate finished, but 1 of 4 staged translations did not land:') 'one did not land: the first line says so, not that the translations are in the document' $mLines[0]
Check (-not $m.Contains('are in the document') -and $mLines[1].StartsWith([string][char]0x2022 + ' "Sentence 1"')) 'the row follows, and nothing claims they all landed' $m
Check ($m.EndsWith("`n`n$note")) 'the rest of the send''s message (the TM note) is kept, after the list' $m
Check (Clean $m) 'no em dash'
$f = Fake 4 @(, @(4, 9000)); $all = $f.Run()
$m = [Supervertaler.PromptEditor.Send.SendVerification]::Compose($done, $done, $all)
Check ($m -eq "$done`n`nAll 4 staged translations are in memoQ.") 'all landed: the usual line stays, with the count after it' $m
$f = Fake 4 @(, @(4, 0)); $f.Problem = 'the Supervertaler preview tool is not connected to memoQ'; $none = $f.Run()
$m = [Supervertaler.PromptEditor.Send.SendVerification]::Compose($done, $done, $none)
Check ($m.StartsWith("$done`n`nSupervertaler could not check")) 'not checked: the usual line, then why the check was not possible' $m
$m = [Supervertaler.PromptEditor.Send.SendVerification]::Compose('Sent to memoQ, but memoQ reported warnings (shown below).', $done, $partial)
Check ($m.StartsWith('Sent to memoQ, but memoQ reported warnings (shown below).') -and $m.Contains('1 of 4 staged translations did not land:')) 'another message: kept, the check added after it' $m
Check ([Supervertaler.PromptEditor.Send.SendVerification]::Compose($done, $done, $null) -eq $done) 'no check: the message as it was'

Write-Host '--- many did not land'
$f = Fake 500 @(, @(480, 9000))
$r = $f.Run()
$lines = @($r.Summary -split "`n")
Check ($lines.Count -eq 10 -and $lines[9] -eq '...and 12 more.') 'the message lists 8 and counts the rest' ($lines -join ' | ')
Check ((@($r.Details -split "`n`n").Count -eq 21) -and -not $r.Details.Contains('Only the first')) 'the details list all 20'
$f = Fake 5000 @(, @(4000, 9000)); $f.ListedRows = 500
$r = $f.Run()
Check ($r.Details.EndsWith('Only the first 500 are listed.') -and $r.Staged - $r.Landed -eq 1000) '1,000 missing, 500 listed: the details say only the first 500 are'

Write-Host '--- when it cannot be checked'
$f = Fake 10 @(, @(10, 0)); $f.Throw = $true
$r = $f.Run()
Check (-not $r.Checked -and $f.Reads -eq 1 -and $r.Summary -eq "Supervertaler could not check which translations landed: memoQ's plugin did not answer (connection refused).") 'the plugin does not answer: says so, once' $r.Summary
$f = Fake 10 @(, @(10, 0)); $f.Problem = 'the Supervertaler preview tool is not connected to memoQ, so memoQ''s rows cannot be read'
$r = $f.Run()
Check (-not $r.Checked -and $r.Summary.Contains('preview tool is not connected') -and $r.Summary.EndsWith('read.')) 'no live link: says why' $r.Summary
$f = Fake 0 @(, @(0, 9000))
$r = $f.Run()
Check ($r.Checked -and $r.Summary -like 'None of the staged translations is for a row of "Acme PROJ-001 manual.docx"*') 'nothing staged for this document: says so' $r.Summary

Write-Host ''
if ($fails -gt 0) { Write-Host "$fails FAILED"; exit 1 }
Write-Host 'All passed.'
exit 0
