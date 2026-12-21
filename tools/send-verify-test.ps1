# After a Send to memoQ: which staged translations landed, by the live link,
# and why the others did not (StagingVerdict.ForSend, GET /v1/send/verify).
#
# Each reason the plugin can tell is set up the way memoQ produces it: rows
# memoQ asked about before the send only, rows asked about during it and
# delivered, a row whose staged tags were another row's, a row asked about and
# given nothing, a delivered row memoQ shows empty or with other text, and a
# paragraph memoQ split into two rows. Then the same check at 5,000 rows, timed,
# because a review grid must work at the size of a real document.
#
# Run through tools\run-harness.ps1. memoQ must be closed. The document and the
# data folder are this test's own; the text is invented. ASCII only.
. (Join-Path $PSScriptRoot 'bridge-test-common.ps1')

$staged    = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations'
$pairT     = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations+Pair'
$capture   = PluginType 'Supervertaler.MemoQ.Core.CaptureStore'
$rowSeenT  = PluginType 'Supervertaler.MemoQ.Core.CaptureStore+RowSeen'
$activeType = PluginType 'Supervertaler.MemoQ.Core.PreviewStore+Active'
$LP = 'eng-GB-dut-NL'
$KEY = 'test-send-verify'
$DOC = [Guid]'44444444-aaaa-4bbb-8ccc-0123456789ab'
$NAME = 'Acme PROJ-001 manual.docx'

function ClearAll {
    $staged.GetMethod('Clear', $Static).Invoke($null, $null) | Out-Null
    $capture.GetMethod('Clear', $Static).Invoke($null, $null) | Out-Null
    ClearLive
}
function Stage($items) {
    $list = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType($pairT))
    foreach ($i in $items) {
        $p = [Activator]::CreateInstance($pairT, $true)
        $pairT.GetField('Source').SetValue($p, [string]$i[0])
        $pairT.GetField('Target').SetValue($p, [string]$i[1])
        $list.Add($p)
    }
    $m = $staged.GetMethods($Static) | Where-Object { $_.Name -eq 'Stage' -and $_.GetParameters().Count -eq 4 }
    $a = [object[]]::new(4); $a[0] = $list.PSObject.BaseObject; $a[1] = $LP; $a[2] = 'test'; $a[3] = $null
    return [int]$m.Invoke($null, $a)
}
# One request from memoQ: rows (id, source) in document order.
function Request($rows) {
    $list = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType($rowSeenT))
    $n = 0
    foreach ($r in $rows) {
        $seen = [Activator]::CreateInstance($rowSeenT)
        $rowSeenT.GetField('Id').SetValue($seen, [Guid]$r[0])
        $rowSeenT.GetField('Source').SetValue($seen, [string]$r[1])
        $rowSeenT.GetField('Index').SetValue($seen, [int]$n)
        $list.Add($seen); $n++
    }
    $a = [object[]]::new(4); $a[0] = $KEY; $a[1] = 'eng-GB'; $a[2] = 'dut-NL'; $a[3] = $list.PSObject.BaseObject
    $capture.GetMethod('RecordRows', $Static).Invoke($null, $a) | Out-Null
}
function Delivered([Guid]$id, [string]$text) {
    $a = [object[]]::new(4); $a[0] = $KEY; $a[1] = $id; $a[2] = $text; $a[3] = 'Supervertaler (staged)'
    $capture.GetMethod('NoteDelivery', $Static).Invoke($null, $a) | Out-Null
}
function Withheld([Guid]$id, [string]$stagedTarget) {
    $a = [object[]]::new(5); $a[0] = $KEY; $a[1] = $id; $a[2] = 'not delivered: tags of another row'; $a[3] = $stagedTarget; $a[4] = $true
    $capture.GetMethod('NoteTagOutcome', $Static).Invoke($null, $a) | Out-Null
}
function Part([string]$id, [string]$source, [string]$target) {
    $p = NewPart $id $DOC $NAME $source $target
    $partType.GetField('SourceLangCode').SetValue($p, 'eng-GB')
    $partType.GetField('TargetLangCode').SetValue($p, 'dut-NL')
    return $p
}
function CursorIn([string]$partId) {
    $x = [Activator]::CreateInstance($activeType, $true); $activeType.GetField('PartId').SetValue($x, $partId)
    $a = [object[]]::new(1); $a[0] = $x
    $previewType.GetMethod('SetActive', $Static).Invoke($null, $a) | Out-Null
}
function Json($r) { return ($r.Body | ConvertFrom-Json) }
function BeginSend { return (Json (Call 'HandleSendBegin' 'POST' '/v1/send/begin?seconds=60')).token }
function Verify([string]$token, [int]$limit = 200) { return Call 'HandleSendVerify' 'GET' ("/v1/send/verify?limit=$limit&token=" + (Esc $token)) }
function Id([int]$n) { return [Guid]('00000000-0000-4000-8000-' + $n.ToString('000000000000')) }
function Src([int]$n) { return "Sentence number $n of the test manual." }
function SrcVaried([int]$n) { return "$n. This sentence of the test manual." }
function Tgt([int]$n) { return "Zin nummer $n van de testhandleiding." }

Write-Host '--- every reason, on a small document'
ClearAll
ToolConnected $true
# Rows 1-12 are paragraphs of one sentence; 13 has nothing staged; 14 is one
# paragraph memoQ splits into two rows.
$split1 = 'The first half is here.'; $split2 = 'The second half follows.'
$t1 = 'De eerste helft staat hier.'; $t2 = 'De tweede helft volgt.'
$pairs = @(1..12 | ForEach-Object { , @((Src $_), (Tgt $_)) }) + @(, @($split1, $t1)) + @(, @($split2, $t2))
Check 'fourteen translations staged' ((Stage $pairs) -eq 14)

# Before the send memoQ had asked about every row (an earlier Pre-translate).
Request (@(1..13 | ForEach-Object { , @((Id $_), (Src $_)) }) + @(, @((Id 141), $split1)) + @(, @((Id 142), $split2)))
CursorIn 'mQ-default-v-1'
Upsert @(Part 'mQ-default-v-1' (Src 1) '')
$token = BeginSend
Check 'the send began and has a token' ($token -match '^[0-9a-f]{32}$') $token

# During the send memoQ asks about rows 1-10 and both halves of 14, not 11 or 12.
Request (@(1..10 | ForEach-Object { , @((Id $_), (Src $_)) }) + @(, @((Id 141), $split1)) + @(, @((Id 142), $split2)))
foreach ($n in 1..8) { Delivered (Id $n) (Tgt $n) }
Withheld (Id 9) (Tgt 9)
Delivered (Id 141) $t1; Delivered (Id 142) $t2
# Row 10: asked about, nothing delivered.

$targets = @{}
foreach ($n in 1..6) { $targets[$n] = Tgt $n }
$targets[7] = ''                                    # delivered, empty in memoQ
$targets[8] = 'Iets heel anders.'                   # delivered, other text
$targets[9] = ''; $targets[10] = ''; $targets[11] = ''
$targets[12] = Tgt 12                               # landed in an earlier send
$targets[13] = 'Niet gestaged.'
$parts = @(1..13 | ForEach-Object { Part "mQ-default-v-$_" (Src $_) $targets[$_] })
$parts += Part 'mQ-default-v-14' "$split1 $split2" "$t1 Hier ontbreekt de tweede."
Upsert $parts

$r = Verify $token
$v = Json $r
Check 'verify answers' ($r.Status -eq 200) $r.Body
Check '14 staged rows, 8 in memoQ (1-6, 12, and the first half of 14)' ($v.staged -eq 14 -and $v.landed -eq 8) $r.Body
function ReasonOf([int]$n) { return (@($v.rows | Where-Object { $_.partId -eq "mQ-default-v-$n" }) | Select-Object -First 1).reason }
Check 'row 7: delivered, empty in memoQ' ((ReasonOf 7) -eq 'empty') $r.Body
Check 'row 8: delivered, other text in memoQ' ((ReasonOf 8) -eq 'differs') $r.Body
Check 'row 9: not delivered for its tags' ((ReasonOf 9) -eq 'tags') $r.Body
Check 'row 10: asked about, nothing delivered' ((ReasonOf 10) -eq 'not_delivered') $r.Body
Check 'row 11: memoQ did not ask during the send' ((ReasonOf 11) -eq 'not_asked') $r.Body
$half = @($v.rows | Where-Object { $_.partId -eq 'mQ-default-v-14' })
Check 'the split paragraph: only its second row is listed, as sentence 2' ($half.Count -eq 1 -and $half[0].sentence -eq 2 -and $half[0].reason -eq 'differs') $r.Body
Check 'no row numbers: the live view cannot number memoQ''s rows' (-not $r.Body.Contains('"number"')) $r.Body
Check 'nothing else is listed' (@($v.rows).Count -eq 6) $r.Body
Check 'the document is named, and the live link''s quiet time is given' ($v.document -eq $NAME -and $v.quietMs -ge 0) $r.Body
$texts = (@($v.rows) | ForEach-Object { $_.explanation }) -join ' '
Check 'explanations in plain English, no em dash' ($texts.Length -gt 0 -and -not $texts.Contains([string][char]0x2014)) $texts

Write-Host '--- a row split by a line-break tag (12 grid rows, 13 paragraphs in the live view)'
# memoQ's grid row 3 has a line-break tag; the live view sends it as two
# paragraphs, so every partId after it is one higher than memoQ's row number.
function Grid([int]$n) { if ($n -eq 3) { return 'The steering<inline_tag id="0"/>arrangement turns the front wheels.' } return Src $n }
function SplitCase([string]$target3, [string]$target4, [bool]$askRow3, [string]$staged3) {
    ClearAll
    ToolConnected $true
    Stage @(1..12 | ForEach-Object { , @((Grid $_), $(if ($_ -eq 3) { $staged3 } else { Tgt $_ })) }) | Out-Null
    Request @(1..12 | ForEach-Object { , @((Id $_), (Grid $_)) })
    CursorIn 'mQ-default-v-1'
    Upsert @(Part 'mQ-default-v-1' (Src 1) '')
    $tok = BeginSend
    # During the send: row 12 is locked, so memoQ does not ask for it.
    $asked = @(1..11 | Where-Object { $askRow3 -or $_ -ne 3 })
    Request @($asked | ForEach-Object { , @((Id $_), (Grid $_)) })
    foreach ($n in $asked) { if ($n -ne 3) { Delivered (Id $n) (Tgt $n) } else { Delivered (Id 3) $staged3 } }
    $parts = @()
    foreach ($n in 1..2) { $parts += Part "mQ-default-v-$n" (Src $n) (Tgt $n) }
    $parts += Part 'mQ-default-v-3' 'The steering' $target3
    $parts += Part 'mQ-default-v-4' 'arrangement turns the front wheels.' $target4
    foreach ($n in 4..11) { $parts += Part "mQ-default-v-$($n + 1)" (Src $n) (Tgt $n) }
    $parts += Part 'mQ-default-v-13' (Src 12) ''
    Upsert $parts
    return (Verify $tok).Body
}
$body = SplitCase 'De stuur' 'inrichting draait de voorwielen.' $true 'De stuur<inline_tag id="0"/>inrichting draait de voorwielen.'
$v = $body | ConvertFrom-Json
Check 'the split row is counted and found landed: 12 staged, 11 in memoQ' ($v.staged -eq 12 -and $v.landed -eq 11) $body
$locked = @($v.rows)
Check 'grid row 12 (partId -13) is the one listed, not asked during the send' ($locked.Count -eq 1 -and $locked[0].partId -eq 'mQ-default-v-13' -and $locked[0].reason -eq 'not_asked') $body
Check 'and it is named by its words, with no number that could say "row 13"' ($locked[0].source -eq (Src 12) -and -not $body.Contains('"number"')) $body
$body = SplitCase 'De stuurinrichting draait de voorwielen.' '' $true 'De stuurinrichting draait de voorwielen.'
$v = $body | ConvertFrom-Json
Check 'staged without the tag, all in the first paragraph: found landed' ($v.staged -eq 12 -and $v.landed -eq 11) $body
$body = SplitCase '' '' $false 'De stuur<inline_tag id="0"/>inrichting draait de voorwielen.'
$v = $body | ConvertFrom-Json
$split = @($v.rows | Where-Object { $_.partId -eq 'mQ-default-v-3' })
Check 'the split row not landed: listed once, by both halves of its words, with its reason' ($v.landed -eq 10 -and $split.Count -eq 1 -and $split[0].source -eq 'The steering arrangement turns the front wheels.' -and $split[0].reason -eq 'not_asked') $body

Write-Host '--- when it cannot be checked\'
$r = Verify 'not-the-token'
Check 'another token: refused' ($r.Status -eq 404) $r.Body
$token = BeginSend
ClearLive
ToolConnected $false
$v = Json (Verify $token)
Check 'preview tool not connected and no rows: says so' ($v.connected -eq $false -and $v.problem -like '*preview tool is not connected*')
ToolConnected $true
$v = Json (Verify $token)
Check 'connected but no rows for the document: says so' ($v.problem -like '*no rows for the document*')

Write-Host '--- 5,000 rows'
function Big([int]$size, [int]$wrong, [bool]$sameStart = $false) {
    function S([int]$n) { if ($sameStart) { return Src $n } return SrcVaried $n }
    ClearAll
    ToolConnected $true
    Stage @(1..$size | ForEach-Object { , @((S $_), (Tgt $_)) }) | Out-Null
    CursorIn 'mQ-default-v-1'
    Upsert @(Part 'mQ-default-v-1' (Src 1) '')
    $tok = BeginSend
    Request @(1..$size | ForEach-Object { , @((Id $_), (S $_)) })
    foreach ($n in 1..$size) { Delivered (Id $n) (Tgt $n) }
    Upsert @(1..$size | ForEach-Object { Part "mQ-default-v-$_" (S $_) $(if ($_ % [int]($size / $wrong) -eq 0) { 'Anders.' } else { Tgt $_ }) })
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $r = Verify $tok 500
    $total = $sw.ElapsedMilliseconds
    return [pscustomobject]@{ V = (Json $r); Ms = $total; Body = $r.Body }
}
# Sentences that begin differently, as most do.
Big 1000 10 | Out-Null   # the first run pays for compiling the code
$half = Big 2500 10
$full = Big 5000 10
$double = Big 10000 10
Check '5,000 rows: 5,000 staged, 4,990 in memoQ, the 10 others listed' ($full.V.staged -eq 5000 -and $full.V.landed -eq 4990 -and @($full.V.rows).Count -eq 10) ($full.Body.Substring(0, [Math]::Min(300, $full.Body.Length)))
Check "5,000 rows checked in under 1 s ($($full.V.ms) ms in the plugin, $($full.Ms) ms with the request)" ($full.V.ms -lt 1000)
# Four times the rows: linear is about x4, a per-row scan of the document x16.
$ratio = [double]$double.V.ms / [Math]::Max(1, $half.V.ms)
Check ("four times the rows, not sixteen times the time ({0} ms for 2,500, {1} ms for 5,000, {2} ms for 10,000: x{3:0.0})" -f $half.V.ms, $full.V.ms, $double.V.ms, $ratio) ($ratio -lt 8)

# The worst case: every row begins with the same words. LiveRows.Build finds a
# row in a paragraph by its first six characters, so here each paragraph tries
# every row (quadratic, and older than this check). Bounded, not linear.
$same = Big 5000 10 $true
Check "5,000 rows that all begin alike: still correct, and under 3 s ($($same.V.ms) ms)" ($same.V.staged -eq 5000 -and $same.V.landed -eq 4990 -and $same.V.ms -lt 3000)

ClearAll
Finish
