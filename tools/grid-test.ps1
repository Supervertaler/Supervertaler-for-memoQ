# The review grid (build plan step 4): GET /v1/grid in the plugin, and the
# companion's feed and window that show it.
#
# Plugin: every row state set up the way memoQ produces it; "Not delivered"
# clearing when the row is staged again, lands, or another document is sent; a
# split row before and after memoQ asked about it; a paragraph of several rows;
# the cursor's row; "unchanged"; two documents open; switching documents while
# answers are being built.
# Companion: what the feed shows when the preview tool drops, memoQ closes or
# the bridge errs; an older answer never painted over a newer one; following
# the cursor only when its row was in view; the scroll bar; the counts adding
# up; the pop-out window closed while a refresh is on its way.
# Then 5,000 and 10,000 rows: time in the plugin, on the UI thread, and memory.
#
# Nothing is shown on screen. Run through tools\run-harness.ps1 with memoQ
# closed. The document and data folder are this test's own; the text is
# invented. ASCII only.
. (Join-Path $PSScriptRoot 'bridge-test-common.ps1')

Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class GridTestNative { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int how); }
'@
[void][GridTestNative]::SetProcessDPIAware()
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$staged    = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations'
$pairT     = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations+Pair'
$capture   = PluginType 'Supervertaler.MemoQ.Core.CaptureStore'
$rowSeenT  = PluginType 'Supervertaler.MemoQ.Core.CaptureStore+RowSeen'
$activeType = PluginType 'Supervertaler.MemoQ.Core.PreviewStore+Active'
$LP = 'eng-GB-dut-NL'
$KEY = 'test-grid'
$DOC = [Guid]'55555555-aaaa-4bbb-8ccc-0123456789ab'
$DOC2 = [Guid]'66666666-aaaa-4bbb-8ccc-0123456789ab'
$NAME = 'Acme PROJ-001 manual.docx'
$NAME2 = 'Acme PROJ-001 leaflet.docx'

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
    $a = [object[]]::new(5); $a[0] = $KEY; $a[1] = $id; $a[2] = 'The staged text has no tags; the row has 2.'; $a[3] = $stagedTarget; $a[4] = $true
    $capture.GetMethod('NoteTagOutcome', $Static).Invoke($null, $a) | Out-Null
}
function Part([string]$id, [string]$source, [string]$target, [Guid]$doc = $DOC, [string]$name = $NAME) {
    $p = NewPart $id $doc $name $source $target
    $partType.GetField('SourceLangCode').SetValue($p, 'eng-GB')
    $partType.GetField('TargetLangCode').SetValue($p, 'dut-NL')
    return $p
}
function CursorIn([string]$partId, [int]$start = 0) {
    $x = [Activator]::CreateInstance($activeType, $true)
    $activeType.GetField('PartId').SetValue($x, $partId); $activeType.GetField('SourceStart').SetValue($x, $start)
    $a = [object[]]::new(1); $a[0] = $x
    $previewType.GetMethod('SetActive', $Static).Invoke($null, $a) | Out-Null
}
function Json($r) { return ($r.Body | ConvertFrom-Json) }
function BeginSend { return (Json (Call 'HandleSendBegin' 'POST' '/v1/send/begin?seconds=60')).token }
function EndSend([string]$t) { Call 'HandleSendEnd' 'POST' ('/v1/send/end?token=' + (Esc $t)) | Out-Null }
function GridCall([string]$since = '') { return Call 'HandleGrid' 'GET' ('/v1/grid?since=' + (Esc $since)) }
function GridOf { return Json (GridCall) }
function RowOf($g, [string]$partId) { return @($g.rows | Where-Object { $_.partId -eq $partId }) }
function Id([int]$n) { return [Guid]('00000000-0000-4000-8000-' + $n.ToString('000000000000')) }
function Src([int]$n) { return "Sentence number $n of the test manual." }
function Tgt([int]$n) { return "Zin nummer $n van de testhandleiding." }

# ------------------------------------------------------------------------------
Write-Host '--- every state, on a small document'
ClearAll
ToolConnected $true
Check 'ten translations staged (rows 1-9 and 11)' ((Stage (@(1..9 + 11) | ForEach-Object { , @((Src $_), (Tgt $_)) })) -eq 10)
Request @(1..11 | ForEach-Object { , @((Id $_), (Src $_)) })
Upsert @(Part 'mQ-default-v-1' (Src 1) '')
CursorIn 'mQ-default-v-1'
$token = BeginSend
# During the send memoQ asks about rows 1-8 and 10, not 9 (locked) or 11.
Request @(@(1..8 + 10) | ForEach-Object { , @((Id $_), (Src $_)) })
foreach ($n in 1..5) { Delivered (Id $n) (Tgt $n) }
Withheld (Id 6) (Tgt 6)
EndSend $token
$targets = @{ 1 = (Tgt 1); 2 = (Tgt 2); 3 = 'Iets heel anders.'; 4 = ''; 5 = ''; 6 = ''; 7 = ''; 8 = ''; 9 = ''; 10 = 'Niet gestaged.'; 11 = '' }
Upsert @(1..11 | ForEach-Object { Part "mQ-default-v-$_" (Src $_) $targets[$_] })
CursorIn 'mQ-default-v-2'

$r = GridCall
$g = Json $r
Check 'the grid answers, with the document and its eleven rows' ($r.Status -eq 200 -and $g.document -eq $NAME -and @($g.rows).Count -eq 11) $r.Body
function StateOf([int]$n) { return (RowOf $g "mQ-default-v-$n")[0].state }
Check 'rows 1 and 2: in memoQ' ((StateOf 1) -eq 'landed' -and (StateOf 2) -eq 'landed') $r.Body
Check 'row 3: delivered, then other text typed: changed in memoQ' ((StateOf 3) -eq 'changed') $r.Body
Check 'rows 4 and 5: delivered, memoQ shows nothing yet: waiting' ((StateOf 4) -eq 'waiting' -and (StateOf 5) -eq 'waiting') $r.Body
$six = (RowOf $g 'mQ-default-v-6')[0]
Check 'row 6: tags not placed, with the reason' ($six.state -eq 'tags' -and $six.note -like '*no tags*') $r.Body
Check 'rows 7 and 8: asked, nothing delivered: waiting' ((StateOf 7) -eq 'waiting' -and (StateOf 8) -eq 'waiting') $r.Body
$nine = (RowOf $g 'mQ-default-v-9')[0]
Check 'row 9: not asked during the send: not delivered, with the reason' ($nine.state -eq 'notdelivered' -and $nine.note -like '*did not ask*') $r.Body
Check 'row 10: nothing staged, and memoQ''s own text shown' ((StateOf 10) -eq 'nothing' -and (RowOf $g 'mQ-default-v-10')[0].inMemoQ -eq 'Niet gestaged.') $r.Body
Check 'row 11: staged, not asked during the send: not delivered' ((StateOf 11) -eq 'notdelivered') $r.Body
Check 'the staged text is shown beside memoQ''s' ((RowOf $g 'mQ-default-v-3')[0].staged -eq (Tgt 3) -and (RowOf $g 'mQ-default-v-3')[0].inMemoQ -eq 'Iets heel anders.') $r.Body
Check 'the cursor''s row is named' ($g.activeKey -eq (RowOf $g 'mQ-default-v-2')[0].key) $r.Body
Check 'only paragraphs known: no row numbers, and it says so' ($g.exact -eq $false -and -not $r.Body.Contains('"number"')) $r.Body

Write-Host '--- "unchanged" when nothing has moved, and not after'
$v1 = $g.version
$u = Json (GridCall $v1)
Check 'asked again with its version: unchanged, no rows' ($u.unchanged -eq $true -and $null -eq $u.rows) ($u | ConvertTo-Json -Compress)
CursorIn 'mQ-default-v-3'
$u = Json (GridCall $v1)
Check 'the cursor moved: a full answer' ($u.unchanged -eq $false -and $u.activeKey -eq (RowOf $u 'mQ-default-v-3')[0].key)
$v2 = $u.version
Stage @(, @((Src 10), (Tgt 10))) | Out-Null
Check 'a pair staged: a full answer' ((Json (GridCall $v2)).unchanged -eq $false)
$v3 = (GridOf).version
ToolConnected $false
$d = Json (GridCall $v3)
Check 'the preview tool dropped: a full answer, not connected, rows still given' ($d.unchanged -eq $false -and $d.connected -eq $false -and @($d.rows).Count -eq 11)
ToolConnected $true

Write-Host '--- "Not delivered" does not outlive its truth'
Stage @(, @((Src 9), 'Zin negen, opnieuw.')) | Out-Null
$g = GridOf
$nine = (RowOf $g 'mQ-default-v-9')[0]
Check 'row 9 staged again: waiting, the old reason gone' ($nine.state -eq 'waiting' -and -not $nine.note -and $nine.staged -eq 'Zin negen, opnieuw.') ($nine | ConvertTo-Json -Compress)
Upsert @(Part 'mQ-default-v-11' (Src 11) (Tgt 11))
$g = GridOf
Check 'row 11 typed in by hand: in memoQ, the reason gone' ((StateOf 11) -eq 'landed' -and -not (RowOf $g 'mQ-default-v-11')[0].note)
Upsert @(Part 'mQ-default-v-11' (Src 11) '')
$g = GridOf
Check 'row 11 emptied again: not delivered once more (the send still says so)' ((StateOf 11) -eq 'notdelivered')
Upsert @(Part 'mQ-default-w-1' 'Another document.' '' $DOC2 $NAME2)
CursorIn 'mQ-default-w-1'
$t2 = BeginSend
EndSend $t2
CursorIn 'mQ-default-v-1'
$g = GridOf
Check 'another document was sent since: row 11 is no longer said to be not delivered' ((StateOf 11) -eq 'waiting') $((RowOf $g 'mQ-default-v-11')[0] | ConvertTo-Json -Compress)
Check 'with the cursor back in the manual, the grid shows the manual' ($g.document -eq $NAME)

Write-Host '--- two documents open'
CursorIn 'mQ-default-w-1'
$g = GridOf
Check 'the cursor in the leaflet: the grid shows the leaflet, its one row' ($g.document -eq $NAME2 -and @($g.rows).Count -eq 1 -and $g.documentGuid -eq $DOC2.ToString()) ($g | ConvertTo-Json -Compress -Depth 4)
CursorIn 'mQ-default-v-4'
$g = GridOf
Check 'and back in the manual: the manual' ($g.document -eq $NAME -and @($g.rows).Count -eq 11)

Write-Host '--- a row split by a line-break tag, before and after memoQ asked'
ClearAll
ToolConnected $true
$whole = 'The steering<inline_tag id="0"/>arrangement turns the front wheels.'
Stage @(, @($whole, 'Het stuur<inline_tag id="0"/>draait de voorwielen.')) | Out-Null
Upsert @(
    (Part 'mQ-default-v-1' (Src 1) ''),
    (Part 'mQ-default-v-2' 'The steering' ''),
    (Part 'mQ-default-v-3' 'arrangement turns the front wheels.' ''),
    (Part 'mQ-default-v-4' (Src 4) ''))
CursorIn 'mQ-default-v-1'
$g = GridOf
Check 'before memoQ asked: four rows, the halves apart, nothing staged on either' (@($g.rows).Count -eq 4 -and (RowOf $g 'mQ-default-v-2')[0].state -eq 'nothing' -and (RowOf $g 'mQ-default-v-3')[0].state -eq 'nothing' -and -not ($g.rows | Where-Object { $_.joined })) ($g | ConvertTo-Json -Compress -Depth 4)
Request @(@((Id 1), (Src 1)), @((Id 2), $whole), @((Id 4), (Src 4)))
$g = GridOf
$j = @($g.rows | Where-Object { $_.joined })
Check 'after memoQ asked: three rows, the halves joined at a break marker' (@($g.rows).Count -eq 3 -and $j.Count -eq 1 -and $j[0].source -eq 'The steering<sv-break/>arrangement turns the front wheels.' -and $j[0].state -eq 'waiting') ($g | ConvertTo-Json -Compress -Depth 4)
Upsert @((Part 'mQ-default-v-2' 'The steering' 'Het stuur'), (Part 'mQ-default-v-3' 'arrangement turns the front wheels.' 'draait de voorwielen.'))
$g = GridOf
$j = @($g.rows | Where-Object { $_.joined })
Check 'the joined row lands: in memoQ, both halves of memoQ''s text shown' ($j[0].state -eq 'landed' -and $j[0].inMemoQ -eq 'Het stuur<sv-break/>draait de voorwielen.') ($j | ConvertTo-Json -Compress)
CursorIn 'mQ-default-v-3' 5
Check 'the cursor in the second half: the joined row is the active one' ((GridOf).activeKey -eq $j[0].key)

Write-Host '--- a paragraph of several rows'
ClearAll
ToolConnected $true
$p = 'First sentence here. Second sentence here.'
Stage @(@('First sentence here.', 'Eerste zin hier.'), @('Second sentence here.', 'Tweede zin hier.')) | Out-Null
# memoQ has asked about its two rows (as a Pre-translate does); until it has,
# nothing says where the paragraph divides, and it is one row.
Request @(@((Id 1), 'First sentence here.'), @((Id 2), 'Second sentence here.'))
Upsert @(Part 'mQ-default-v-1' $p 'Eerste zin hier. Iets anders.')
CursorIn 'mQ-default-v-1' 22
$g = GridOf
$rows = @($g.rows)
Check 'two rows from one paragraph' ($rows.Count -eq 2) ($g | ConvertTo-Json -Compress -Depth 4)
Check 'the first landed: shows its own text' ($rows[0].state -eq 'landed' -and $rows[0].inMemoQ -eq 'Eerste zin hier.' -and -not $rows[0].shared) ($rows[0] | ConvertTo-Json -Compress)
Check 'the second waiting: memoQ''s text is the paragraph''s, marked shared' ($rows[1].state -eq 'waiting' -and $rows[1].shared -and $rows[1].inMemoQ -eq 'Eerste zin hier. Iets anders.') ($rows[1] | ConvertTo-Json -Compress)
Upsert @(Part 'mQ-default-v-2' 'Third one here. First sentence here. Second sentence here.' 'Derde zin. Eerste zin hier. Iets anders.')
Request @(@((Id 3), 'Third one here.'), @((Id 4), 'First sentence here.'), @((Id 5), 'Second sentence here.'))
$three = @(RowOf (GridOf) 'mQ-default-v-2')
Check 'a landed row between two others: the paragraph''s text is shown again after it, not left blank' ($three.Count -eq 3 -and $three[1].state -eq 'landed' -and $three[2].shared -and $three[2].inMemoQ -like 'Derde zin.*') ($three | ConvertTo-Json -Compress)
# Back to the one paragraph the checks below count on.
ClearLive; ToolConnected $true
Upsert @(Part 'mQ-default-v-1' $p 'Eerste zin hier. Iets anders.')
CursorIn 'mQ-default-v-1' 22
Check 'go to aims at the sentence: its place in the paragraph' ($rows[1].start -eq 21 -and $rows[1].length -gt 0)
Check 'the cursor at character 22: the second row is active' ($g.activeKey -eq $rows[1].key)

Write-Host '--- go to: the request the companion sends is the one the bridge takes'
$editor = [Reflection.Assembly]::LoadFrom("$PSScriptRoot\..\src\Supervertaler.PromptEditor\bin\Release\Supervertaler.PromptEditor.exe")
$Inst = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$clientT = $editor.GetType('Supervertaler.PromptEditor.MemoQBridgeClient')
$goBodyT = $editor.GetType('Supervertaler.PromptEditor.MemoQBridgeClient+GoToBody')
$gb = [Activator]::CreateInstance($goBodyT, $true)
$goBodyT.GetProperty('PartId', $Inst).SetValue($gb, $rows[1].partId); $goBodyT.GetProperty('SourceStart', $Inst).SetValue($gb, [int]$rows[1].start); $goBodyT.GetProperty('SourceLength', $Inst).SetValue($gb, [int]$rows[1].length)
$json = $clientT.GetMethod('Serialize', $Static).MakeGenericMethod($goBodyT).Invoke($null, @($gb))
$r = Call 'HandleGoTo' 'POST' '/v1/goto' $json
$cmd = @($previewType.GetMethod('TakeCommands', $Static).Invoke($null, @([TimeSpan]::Zero)))
Check 'accepted, and memoQ is asked to go to that sentence' ($r.Status -eq 200 -and $cmd.Count -eq 1 -and $cmd[0].PartId -eq 'mQ-default-v-1' -and $cmd[0].SourceStart -eq 21) "$($r.Status) $($r.Body)"

# ------------------------------------------------------------------------------
Write-Host '--- the companion''s feed'
$feedT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridFeed')
$answerT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridAnswer')
$closedT = $editor.GetType('Supervertaler.PromptEditor.Grid.MemoQClosedException')
$snapT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridSnapshot')
$serializer = New-Object Runtime.Serialization.Json.DataContractJsonSerializer($answerT)
function Answer([string]$json) {
    $ms = New-Object IO.MemoryStream (, [Text.Encoding]::UTF8.GetBytes($json))
    try { return $serializer.ReadObject($ms) } finally { $ms.Dispose() }
}
# The feed asks this; $script:mode says what "memoQ" does.
$script:mode = 'live'
$fetch = [Func[string, object]] {
    param($since)
    # one look at memoQ, as the feed's thread would make it
    switch ($script:mode) {
        'closed' { throw ([Activator]::CreateInstance($closedT, @('nothing listening'))) }
        'error'  { throw (New-Object InvalidOperationException 'the live view is being rebuilt') }
        default  { return (Answer (GridCall $since).Body) }
    }
}
$fetchT = [Func`2].MakeGenericType([string], $answerT)
$typedFetch = [Management.Automation.LanguagePrimitives]::ConvertTo([scriptblock] { param($since) $fetch.Invoke($since) }, $fetchT)
$deliverT = [Action`1].MakeGenericType($snapT)
$noDeliver = [Management.Automation.LanguagePrimitives]::ConvertTo([scriptblock] { param($s) }, $deliverT)
$feed = [Activator]::CreateInstance($feedT, $Inst, $null, [object[]]@($typedFetch, $noDeliver, $false), $null)
function Poll { return $feedT.GetMethod('Poll', $Inst).Invoke($feed, $null) }
function F($s, $name) { if ($null -eq $s) { return $null }; return $snapT.GetField($name).GetValue($s) }

$s = Poll
Check 'first look: live, two rows' ((F $s 'Link').ToString() -eq 'Live' -and (F $s 'Rows').Count -eq 2)
Check 'nothing moved: no new picture' ($null -eq (Poll))
ToolConnected $false
$s = Poll
Check 'preview tool drops: the rows stay, marked disconnected' ((F $s 'Link').ToString() -eq 'Disconnected' -and (F $s 'Rows').Count -eq 2)
ToolConnected $true
$s = Poll
Check 'and back: live again' ((F $s 'Link').ToString() -eq 'Live')
$script:mode = 'error'
$s = Poll
Check 'the bridge errs: the last rows kept, greyed, with the reason' ((F $s 'Link').ToString() -eq 'Error' -and (F $s 'Rows').Count -eq 2 -and (F $s 'Error') -like '*rebuilt*')
Check 'the same error again: no new picture' ($null -eq (Poll))
# memoQ closed, through the real fetch: this test's data folder has no handshake.
$hand = $clientT.GetProperty('HandshakePath', $Static).GetValue($null)
$realFetch = $feedT.GetMethod('BridgeFetch', $Static).Invoke($null, $null)
$closedFeed = [Activator]::CreateInstance($feedT, $Inst, $null, [object[]]@($realFetch, $noDeliver, $false), $null)
$s = $feedT.GetMethod('Poll', $Inst).Invoke($closedFeed, $null)
Check 'memoQ closed (no handshake): no rows, never old ones as live' (-not (Test-Path $hand) -and (F $s 'Link').ToString() -eq 'MemoQClosed' -and $null -eq (F $s 'Rows')) $hand
$script:mode = 'live'
$s = Poll
Check 'memoQ back: asked afresh, live' ((F $s 'Link').ToString() -eq 'Live' -and (F $s 'Rows').Count -eq 2)
ClearLive
$s = Poll
Check 'no document open: no rows' ((F $s 'Link').ToString() -eq 'NoDocument')

# ------------------------------------------------------------------------------
Write-Host '--- the window: order, following the cursor, scroll bar, pop-out'
$mt = $editor.GetType('Supervertaler.PromptEditor.MainForm')
$rowT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridRow')
$stateT = $editor.GetType('Supervertaler.PromptEditor.Grid.RowState')
$linkT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridView+Link')
$viewT = $editor.GetType('Supervertaler.PromptEditor.Grid.GridView')
$geometry = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Supervertaler.PromptEditor\window.txt'
$geometryBefore = if (Test-Path $geometry) { [IO.File]::ReadAllBytes($geometry) } else { $null }
function Make($form) {
    $form.StartPosition = [Windows.Forms.FormStartPosition]::Manual
    $form.Location = New-Object Drawing.Point(-32000, -32000)
    $form.ShowInTaskbar = $false
    [Windows.Forms.Control].GetMethod('CreateControl', $Inst, $null, [Type[]]@([bool]), $null).Invoke($form, @($true))
}
function Rows([int]$count, [string]$doc = 'd') {
    $list = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType($rowT))
    for ($i = 1; $i -le $count; $i++) {
        $r = [Activator]::CreateInstance($rowT)
        $rowT.GetField('Key').SetValue($r, "$doc-$i"); $rowT.GetField('Source').SetValue($r, "Sentence $i of the test.")
        $rowT.GetField('InMemoQ').SetValue($r, ''); $rowT.GetField('State').SetValue($r, [Enum]::Parse($stateT, 'NothingStaged'))
        $list.Add($r)
    }
    return ,$list
}
$script:seq = 0
function Snap($link, $rows, [string]$active = $null, [string]$doc = 'doc-a', [long]$seq = 0) {
    $s = [Activator]::CreateInstance($snapT)
    if ($seq -eq 0) { $script:seq++; $seq = $script:seq }
    $snapT.GetField('Seq').SetValue($s, $seq); $snapT.GetField('Link').SetValue($s, [Enum]::Parse($linkT, $link))
    $snapT.GetField('Document').SetValue($s, "$doc.docx"); $snapT.GetField('DocumentKey').SetValue($s, $doc)
    $snapT.GetField('Rows').SetValue($s, $rows); $snapT.GetField('ActiveKey').SetValue($s, $active)
    return $s
}
function Apply($s) { $mt.GetMethod('ApplyGrid', $Inst).Invoke($main, @($s)) | Out-Null }

try {
    [void][Activator]::CreateInstance($editor.GetType('Supervertaler.Core.PromptLibrary')).EnsureDefaultPrompts()
    $main = [Activator]::CreateInstance($mt, [object[]]@($null))
    Make $main
    $main.ClientSize = New-Object Drawing.Size(1400, 800)
    $main.PerformLayout()
    $mt.GetMethod('ShowGrid', $Inst).Invoke($main, @($true)) | Out-Null
    $view = $mt.GetProperty('GridViewForTests', $Inst).GetValue($main)
    $grid = $viewT.GetField('Grid').GetValue($view)
    $gridT = $grid.GetType()
    # The whole window drawn into a bitmap, as the picture harness does; nothing on screen.
    function Paint { $main.PerformLayout(); $b = New-Object Drawing.Bitmap($main.Width, $main.Height); $main.DrawToBitmap($b, (New-Object Drawing.Rectangle(0, 0, $b.Width, $b.Height))); $b.Dispose() }
    function Top { return [int]$gridT.GetProperty('TopRow').GetValue($grid) }
    function InView([string]$k) { return [bool]$gridT.GetMethod('InView').Invoke($grid, @($k)) }
    $tabPrompt = $mt.GetField('_tabPrompt', $Inst).GetValue($main)
    Check 'narrow-window tab named after the middle column: Grid' ($null -eq $tabPrompt -or $tabPrompt.Text -eq 'Grid')
    $feedField = $mt.GetField('_gridFeed', $Inst)
    $f = $feedField.GetValue($main)
    Check 'showing the grid starts its feed' ($null -ne $f -and $f.Enabled)
    $mt.GetMethod('ShowGrid', $Inst).Invoke($main, @($false)) | Out-Null
    Check 'the prompt shown again: the feed stops asking' (-not $f.Enabled)
    $mt.GetMethod('ShowGrid', $Inst).Invoke($main, @($true)) | Out-Null
    $f.Dispose()   # the window tests below feed it by hand

    # A window opened as the user opens it: a hidden pane gets its window handle
    # only when it is first shown, and WinForms then re-sorts it, which put the
    # grid under the strip. $main, whose handles are all made at once, never did.
    # Off screen and not activated.
    $real = [Activator]::CreateInstance($mt, [object[]]@($null))
    try {
        $real.StartPosition = [Windows.Forms.FormStartPosition]::Manual; $real.ShowInTaskbar = $false
        $real.Location = New-Object Drawing.Point(-32000, -32000)
        [GridTestNative]::ShowWindow($real.Handle, 4) | Out-Null
        [Windows.Forms.Application]::DoEvents()
        $real.Location = New-Object Drawing.Point(-32000, -32000)
        $realStrip = $mt.GetField('_middleTabs', $Inst).GetValue($real); $realView = $mt.GetProperty('GridViewForTests', $Inst).GetValue($real)
        function Below($c) { return $c.RectangleToScreen($c.ClientRectangle).Top -ge $realStrip.RectangleToScreen($realStrip.ClientRectangle).Bottom }
        foreach ($turn in 'first', 'second') {
            $mt.GetMethod('ShowGrid', $Inst).Invoke($real, @($true)) | Out-Null; [Windows.Forms.Application]::DoEvents()
            Check "a window really opened, Grid clicked a $turn time: Pop out is not under the strip" ($realView.IsHandleCreated -and (Below $realView)) "grid $($realView.Top), strip $($realStrip.Bottom)"
            $mt.GetMethod('ShowGrid', $Inst).Invoke($real, @($false)) | Out-Null; [Windows.Forms.Application]::DoEvents()
            # Narrow and wide again: the chat column collapses and comes back.
            foreach ($width in 700, 1700) { $real.Width = $width; [Windows.Forms.Application]::DoEvents() }
            Check "  and the prompt, shown again a $turn time" (Below ($mt.GetField('_promptPane', $Inst).GetValue($real)))
        }
        $mt.GetMethod('ShowGrid', $Inst).Invoke($real, @($true)) | Out-Null
        $rb = $viewT.GetField('_banner', $Inst).GetValue($realView); $rg = $viewT.GetField('Grid').GetValue($realView)
        $low = [Activator]::CreateInstance($snapT); $snapT.GetField('Seq').SetValue($low, [long]999999); $snapT.GetField('Link').SetValue($low, [Enum]::Parse($linkT, 'Live'))
        $snapT.GetField('Document').SetValue($low, 'd.docx'); $snapT.GetField('DocumentKey').SetValue($low, 'd'); $snapT.GetField('Rows').SetValue($low, (Rows 3)); $snapT.GetField('Paragraphs').SetValue($low, $true)
        $mt.GetMethod('ApplyGrid', $Inst).Invoke($real, @($low)) | Out-Null; [Windows.Forms.Application]::DoEvents()
        Check 'the line about paragraphs, when it appears: between the title and the rows, covering neither' ($rb.Visible -and $rg.Top -ge $rb.Bottom -and $rb.Top -gt 0) "banner $($rb.Top)-$($rb.Bottom), rows from $($rg.Top)"
    }
    finally { $real.Close(); $real.Dispose() }
    # Pumping messages may have let $main's own feed answer: start its count afresh.
    $mt.GetField('_gridSeq', $Inst).SetValue($main, [long]0)

    # Three rows: at 250% a row of two lines is 104 px and the grid 479 px
    # (measured 21 December 2026, the laptop screen alone), so six did not fit.
    Apply (Snap 'Live' (Rows 3) 'd-3')
    Paint; Paint
    Check 'rows that all fit: no scroll bar' (-not [bool]$gridT.GetProperty('ScrollBarShown', $Inst).GetValue($grid)) ("grid $($grid.Width) x $($grid.Height), drawn " + $gridT.GetField('_drawn', $Inst).GetValue($grid).Count + ", rows " + $grid.Rows.Count + ", top " + (Top) + ", visible " + $grid.Visible + ", view parent " + $view.Parent)
    $old = Snap 'Live' (Rows 2 'old') $null 'doc-a' 1
    Apply $old
    Check 'an older answer arriving late is not painted' (@($grid.Rows).Count -eq 3)

    $many = Rows 5000
    Apply (Snap 'Live' $many 'd-3')
    Paint; Paint
    Check '5,000 rows: the scroll bar shows' ([bool]$gridT.GetProperty('ScrollBarShown', $Inst).GetValue($grid))
    Check 'row 3 is the cursor''s and in view' (InView 'd-3')
    Apply (Snap 'Live' $many 'd-4000')
    Paint
    Check 'the cursor moves to row 4,000 while its row was in view: the grid follows' ((Top) -gt 3000 -and (InView 'd-4000')) "top $(Top)"
    $gridT.GetMethod('ScrollTo').Invoke($grid, @(10)) | Out-Null
    Paint
    Apply (Snap 'Live' $many 'd-4100')
    Paint
    Check 'the reader has scrolled away: the grid stays where it is' ((Top) -eq 10) "top $(Top)"
    $gridT.GetMethod('SelectKey', $Inst).Invoke($grid, @('d-15', $false)) | Out-Null
    Apply (Snap 'Live' (Rows 5000) 'd-4100')
    Check 'a refresh keeps the top row and the selection' ((Top) -eq 10 -and $gridT.GetProperty('SelectedRow').GetValue($grid).Key -eq 'd-15')
    Apply (Snap 'Live' (Rows 5000 'e') $null 'doc-b')
    Check 'another document: its rows from the top, nothing selected' ((Top) -eq 0 -and $null -eq $gridT.GetProperty('SelectedRow').GetValue($grid))

    # Pop-out closed while a refresh is on its way. The real Pop out shows a
    # window, so the grid is moved into an unshown one the same way.
    $pop = [Activator]::CreateInstance($editor.GetType('Supervertaler.PromptEditor.Grid.GridPopout'),
        [object[]]@([Action] { $mt.GetMethod('PutGridBack', $Inst).Invoke($main, @($false)) | Out-Null }))
    Make $pop
    $getState = [Windows.Forms.Control].GetMethods($Inst) | Where-Object { $_.Name -eq 'GetState' -and $_.GetParameters().Count -eq 1 } | Select-Object -First 1
    function Shown($c) { return [bool]$getState.Invoke($c, @(2)) }   # its own visible flag: Visible is false in an unshown window
    $strip = $mt.GetField('_middleTabs', $Inst).GetValue($main)
    function UnderStrip($c, $s) { return $c.RectangleToScreen($c.ClientRectangle).Top -ge $s.RectangleToScreen($s.ClientRectangle).Bottom }
    Check 'the grid starts below the Prompt/Grid strip' ((UnderStrip $view $strip)) "grid $($view.Top), strip $($strip.Bottom)"
    $mt.GetMethod('MoveGridTo', $Inst).Invoke($main, @($pop)) | Out-Null
    $pop.PerformLayout()
    Check 'popped out: the grid shows in its window, and fills it' ((Shown $view) -and $view.Parent -eq $pop -and $view.Height -eq $pop.ClientSize.Height) "shown $(Shown $view), height $($view.Height) of $($pop.ClientSize.Height)"
    $mt.GetMethod('ShowGrid', $Inst).Invoke($main, @($true)) | Out-Null
    $mt.GetMethod('ShowGrid', $Inst).Invoke($main, @($false)) | Out-Null
    Check 'the middle column switched while it is out: it still shows' (Shown $view)
    $queued = Snap 'Live' (Rows 7) $null 'doc-b'
    $main.BeginInvoke([Action] { $mt.GetMethod('ApplyGrid', $Inst).Invoke($main, @($queued)) | Out-Null }) | Out-Null
    $pop.Close(); $pop.Dispose()
    [Windows.Forms.Application]::DoEvents()
    Check 'pop-out closed during a refresh: the grid is back in the window, alive, with the new rows' (-not $view.IsDisposed -and $view.FindForm() -eq $main -and @($grid.Rows).Count -eq 7)
    $main.PerformLayout(); $view.Parent.PerformLayout()
    Check 'put back: shown, and still below the strip, so Pop out is not cut off' ((Shown $view) -and (UnderStrip $view $strip)) "grid $($view.Top), strip $($strip.Bottom)"

    Write-Host '--- memoQ''s statuses, and the line saying only paragraphs are known'
    $st = { param($a, $b) $feedT.GetMethod('StatusText', $Static).Invoke($null, @([int]$a, [int]$b)) }
    Check 'status words' ((& $st 0 0) -eq 'Not started' -and (& $st 1000 101) -eq 'Pre-translated 101%' -and (& $st 3000 0) -eq 'Confirmed' -and (& $st 1234 0) -eq 'Status 1234')
    $banner = $viewT.GetField('_banner', $Inst).GetValue($view)
    $low = Snap 'Live' (Rows 3) $null 'doc-b'; $snapT.GetField('Paragraphs').SetValue($low, $true); Apply $low
    Check 'paragraphs only: the banner says so' ((Shown $banner) -and $banner.Text -like '*paragraphs*') $banner.Text
    Apply (Snap 'Live' (Rows 3) $null 'doc-b')
    Check 'memoQ''s own rows: no banner' (-not (Shown $banner))

    Write-Host '--- the counts add up'
    $all = [Activator]::CreateInstance([Collections.Generic.List`1].MakeGenericType($rowT))
    foreach ($name in [Enum]::GetNames($stateT)) {
        $r = [Activator]::CreateInstance($rowT); $rowT.GetField('State').SetValue($r, [Enum]::Parse($stateT, $name)); $all.Add($r)
    }
    $one = [object[]]::new(1); $one[0] = $all
    $t = $viewT.GetMethod('Tally', $Static).Invoke($null, $one)
    Check 'every staged state is in exactly one count' ($t[0] -eq ([Enum]::GetNames($stateT).Count - 1) -and ($t[1] + $t[2] + $t[3] + $t[4]) -eq $t[0]) ($t -join ',')
    $text = $viewT.GetMethod('Counts', $Static).Invoke($null, @([Enum]::Parse($linkT, 'Live'), $all))
    Check 'and the line says so' ($text -eq ('6 rows, 5 staged: 1 in memoQ, 1 waiting, 1 changed in memoQ, 2 to check ' + [char]0x2013 + ' live')) $text

    # --------------------------------------------------------------------------
    Write-Host '--- 5,000 and 10,000 rows'
    $results = @{}
    foreach ($n in 5000, 10000) {
        ClearAll
        ToolConnected $true
        Stage @(1..$n | ForEach-Object { , @((Src $_), (Tgt $_)) }) | Out-Null
        Request @(1..$n | ForEach-Object { , @((Id $_), (Src $_)) })
        Upsert @(1..$n | ForEach-Object { Part "mQ-default-v-$_" (Src $_) $(if ($_ % 10 -eq 0) { '' } else { Tgt $_ }) })
        CursorIn 'mQ-default-v-1'
        $script:mode = 'live'
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $r = GridCall
        $requestMs = $sw.ElapsedMilliseconds
        $g = Json $r
        $sw.Restart(); $u = GridCall $g.version; $idleMs = $sw.ElapsedMilliseconds
        [GC]::Collect(); [GC]::WaitForPendingFinalizers(); [GC]::Collect()
        $before = [GC]::GetTotalMemory($true)
        $sw.Restart()
        $ans = Answer $r.Body
        $rowsList = $feedT.GetMethod('Rows', $Static).Invoke($null, @($ans))
        $convertMs = $sw.ElapsedMilliseconds
        $after = [GC]::GetTotalMemory($true)
        $mb = [Math]::Round(($after - $before) / 1MB, 1)
        $sw.Restart()
        Apply (Snap 'Live' $rowsList 'x' "big-$n")
        $applyMs = $sw.ElapsedMilliseconds
        $sw.Restart(); Paint; $paintMs = $sw.ElapsedMilliseconds
        $landed = @($g.rows | Where-Object { $_.state -eq 'landed' }).Count
        Check "$n rows: all there, $($n * 9 / 10) in memoQ, the rest waiting" (@($g.rows).Count -eq $n -and $landed -eq ($n * 9 / 10))
        Write-Host ("    plugin {0} ms (request {1} ms), answer {2:N0} KB; unchanged answer {3} ms; companion builds rows {4} ms, holds {5} MB; UI thread {6} ms + paint {7} ms" -f $g.ms, $requestMs, ($r.Body.Length / 1KB), $idleMs, $convertMs, $mb, $applyMs, $paintMs)
        $results[$n] = $g.ms
        Check "$n rows: the UI thread under 100 ms (apply $applyMs + paint $paintMs)" (($applyMs + $paintMs) -lt 100)
        Check "$n rows: an unchanged answer is cheap ($idleMs ms)" ((Json $u).unchanged -and $idleMs -lt 50)
    }
    Check "twice the rows, not four times the time ($($results[5000]) ms, $($results[10000]) ms)" ($results[10000] -le [Math]::Max(60, 3 * $results[5000]))

    # --------------------------------------------------------------------------
    Write-Host '--- switching documents while answers are being built'
    Upsert @(1..200 | ForEach-Object { Part "mQ-default-w-$_" "Leaflet line $_." '' $DOC2 $NAME2 })
    Add-Type -TypeDefinition @'
using System; using System.Reflection; using System.Threading;
public sealed class CursorSwitcher {
    private volatile bool _stop; private Thread _t;
    public int Switches;
    public void Start(MethodInfo setActive, object a, object b) {
        _t = new Thread(() => { var i = 0; while (!_stop) { setActive.Invoke(null, new[] { (i++ & 1) == 0 ? a : b }); Switches++; Thread.Sleep(1); } });
        _t.IsBackground = true; _t.Start();
    }
    public void Stop() { _stop = true; _t.Join(); }
}
'@
    function ActiveIn([string]$partId) { $x = [Activator]::CreateInstance($activeType, $true); $activeType.GetField('PartId').SetValue($x, $partId); return $x }
    $sw2 = New-Object CursorSwitcher
    $sw2.Start($previewType.GetMethod('SetActive', $Static), (ActiveIn 'mQ-default-v-1'), (ActiveIn 'mQ-default-w-1'))
    $mixed = 0; $answers = 0; $busy = 0
    foreach ($i in 1..30) {
        $a = Json (GridCall)
        $answers++
        if ($a.busy) { $busy++; continue }
        $want = if ($a.documentGuid -eq $DOC.ToString()) { 'mQ-default-v-' } else { 'mQ-default-w-' }
        if (@($a.rows | Where-Object { -not $_.partId.StartsWith($want) }).Count -gt 0) { $mixed++ }
    }
    $sw2.Stop()
    Check "30 answers while the cursor switched documents $($sw2.Switches) times: none mixes documents ($busy said busy)" ($mixed -eq 0 -and $answers -eq 30)
}
finally {
    try { $main.Dispose() } catch { }
    if ($null -ne $geometryBefore) { [IO.File]::WriteAllBytes($geometry, $geometryBefore) }
    elseif (Test-Path $geometry) { Remove-Item -LiteralPath $geometry -Force }
}
Finish
