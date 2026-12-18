# Staging knows a row's tags.
#
# Two rows can have the same words and different tags: a table-of-contents entry
# and the heading it points at. Until 2026-12-18 a staged translation was found
# by its words alone, so both rows got whichever was staged last; a tag memoQ's
# converter then refused made the plugin fall back to plain text, and the row
# arrived with no tags and no "&". The live view showed one row the other's
# tags, a paragraph of several rows showed none, compare_staged_to_grid called
# every row with tags "differs", and check_tags counted formatting markers.
#
# This drives the real code with segments built by memoQ's own SegmentBuilder:
# staging over the bridge's handlers, delivery through StagedServing (what
# Pre-translate and a grid lookup both call), the live view, the checks.
#
# Run through tools\run-harness.ps1. memoQ must be closed. Every string here is
# invented. ASCII only.
. (Join-Path $PSScriptRoot 'bridge-test-common.ps1')

$mt     = [Reflection.Assembly]::LoadFrom("$MemoQPath\MemoQ.MTInterfaces.dll")
$common = [Reflection.Assembly]::LoadFrom("$MemoQPath\MemoQ.Addins.Common.dll")

# ---- memoQ segments, built as memoQ's own types ------------------------------
$ds       = 'MemoQ.Addins.Common.DataStructures'
$tagTypes = $common.GetType("$ds.InlineTagTypes")
$tagT     = $common.GetType("$ds.InlineTag")
$avpT     = $common.GetType("$ds.AttrValPair")
$sbT      = $common.GetType("$ds.SegmentBuilder")
$avpCtor  = $avpT.GetConstructors() | Where-Object { $_.GetParameters().Count -ceq 3 } | Select-Object -First 1
$appendTag = $sbT.GetMethod('AppendInlineTag', [Type[]]@($tagT))
$appendStr = $sbT.GetMethod('AppendString', [Type[]]@([string]))
$toSegment = $sbT.GetMethod('ToSegment', [Type[]]@())

function Tag($kind, $name) {
    $attrs = [Array]::CreateInstance($avpT, 1)
    $attrs.SetValue($avpCtor.Invoke([object[]]@('id', '1', $false)), 0)
    $a = New-Object object[] 3
    $a[0] = [Enum]::Parse($tagTypes, $kind); $a[1] = $name; $a[2] = $attrs
    return $tagT.GetConstructors()[0].Invoke($a)
}
function Seg {
    $sb = [Activator]::CreateInstance($sbT)
    foreach ($part in $args) {
        if ($part -is [string]) { [void]$appendStr.Invoke($sb, @($part)) }
        else { [void]$appendTag.Invoke($sb, @($part)) }
    }
    return $toSegment.Invoke($sb, @())
}

$tagBridge = PluginType 'Supervertaler.MemoQ.Core.TagBridge'
$staged    = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations'
$pairT     = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations+Pair'
$serving   = PluginType 'Supervertaler.MemoQ.Core.StagedServing'
$capture   = PluginType 'Supervertaler.MemoQ.Core.CaptureStore'
$rowSeenT  = PluginType 'Supervertaler.MemoQ.Core.CaptureStore+RowSeen'
$shape     = PluginType 'Supervertaler.MemoQ.Core.TagShape'
$liveRows  = PluginType 'Supervertaler.MemoQ.Core.LiveRows'
$pairCheck = PluginType 'Supervertaler.MemoQ.Core.StagedPairCheck'

function Xml($seg) { [string]$tagBridge.GetMethod('ToTaggedText', $Static).Invoke($null, @($seg)) }
function XmlIn($translation, $source) { [string]$tagBridge.GetMethod('ToTaggedTextIn', $Static).Invoke($null, @($translation, $source)) }
function Plain($seg) { [string]$tagBridge.GetMethod('ToPlainText', $Static).Invoke($null, @($seg)) }
function Loose([string]$t) { [string]$staged.GetMethod('Loose', $Static).Invoke($null, [object[]]@($t)) }
# "&" may be written as itself, as an escape or as a spec_char; all three are the same text to memoQ.
function Amp([string]$t) { $t.Replace('<spec_char val="&amp;"/>', '&').Replace('&amp;', '&') }

$LP = 'eng-GB-dut-NL'
function ClearAll {
    $staged.GetMethod('Clear', $Static).Invoke($null, $null) | Out-Null
    $capture.GetMethod('Clear', $Static).Invoke($null, $null) | Out-Null
    ClearLive
}
function StagedCount { [int]$staged.GetProperty('Count', $Static).GetValue($null) }

# Stage directly: source, target and (optionally) the row it is for.
function StageDirect($items) {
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

# What memoQ sends in one request: rows (id, tagged source) in document order.
function Request([string]$key, $rows) {
    $list = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType($rowSeenT))
    $n = 0
    foreach ($r in $rows) {
        $seen = [Activator]::CreateInstance($rowSeenT)
        $rowSeenT.GetField('Id').SetValue($seen, [Guid]$r[0])
        $rowSeenT.GetField('Source').SetValue($seen, [string]$r[1])
        $rowSeenT.GetField('Index').SetValue($seen, [int]$n)
        $list.Add($seen); $n++
    }
    $a = [object[]]::new(4); $a[0] = $key; $a[1] = 'eng-GB'; $a[2] = 'dut-NL'; $a[3] = $list.PSObject.BaseObject
    $capture.GetMethod('RecordRows', $Static).Invoke($null, $a) | Out-Null
}

# Delivery, as SupervertalerSession does it: serve, then record what memoQ was handed.
function Serve($seg, [string]$key, [Guid]$id) {
    $a = [object[]]::new(5); $a[0] = $seg; $a[1] = (Xml $seg); $a[2] = $LP; $a[3] = $key; $a[4] = $id
    $r = $serving.GetMethod('TryServe', $Static).Invoke($null, $a)
    if ($null -ne $r -and $null -ne $r.Translation) {
        $d = [object[]]::new(4); $d[0] = $key; $d[1] = $id; $d[2] = (XmlIn $r.Translation $seg); $d[3] = [string]$r.Info
        $capture.GetMethod('NoteDelivery', $Static).Invoke($null, $d) | Out-Null
    }
    return $r
}

function Part([string]$id, [Guid]$doc, [string]$name, [string]$source, [string]$target) {
    $p = NewPart $id $doc $name $source $target
    $partType.GetField('SourceLangCode').SetValue($p, 'eng-GB')
    $partType.GetField('TargetLangCode').SetValue($p, 'dut-NL')
    return $p
}
function Json($r) { return ($r.Body | ConvertFrom-Json) }
function StageHttp($pairs) {
    $body = @{ label = 'test'; pairs = @($pairs) } | ConvertTo-Json -Depth 5 -Compress
    return Call 'HandleStage' 'POST' '/v1/stage' $body
}
function Fit([string]$s, [string]$t) { $shape.GetMethod('Fit', $Static).Invoke($null, [object[]]@($s, $t)) }
function PlanFor([string]$s, [string]$t, [bool]$other) { $shape.GetMethod('PlanFor', $Static).Invoke($null, [object[]]@($s, $t, $other)) }
function Trail($t, $s) { $shape.GetMethod('NormaliseTrailing', $Static).Invoke($null, [object[]]@($t, $s)) }

# ==============================================================================
Write-Host '--- 1. the acceptance case: same words, different tags, each row its own'
ClearAll
$doc = [Guid]'aaaaaaaa-1111-4bbb-8ccc-0123456789ab'
$name = 'Acme PROJ-001 handbook.docx'
$key = 'acme-proj-001'

$toc     = Seg (Tag 'Close' 'a') (Tag 'Open' 'b') (Tag 'Open' 'c') 'Books & Records' (Tag 'Close' 'c') (Tag 'Open' 'd')
$intro   = Seg 'This handbook explains the ledgers.'
$heading = Seg (Tag 'Empty' 'bm') 'Books & Records'
$closing = Seg 'Keep every invoice for seven years.'
$tocXml = Xml $toc; $headXml = Xml $heading
$idToc = [Guid]::NewGuid(); $idIntro = [Guid]::NewGuid(); $idHead = [Guid]::NewGuid(); $idClose = [Guid]::NewGuid()

Check "memoQ numbers the entry's five tags by place, closings included" ((Amp $tocXml) -eq '</inline_tag><inline_tag id="1"><inline_tag id="2">Books & Records</inline_tag><inline_tag id="4">') $tocXml
Check "and the heading's one" ((Amp $headXml) -eq '<inline_tag id="0"/>Books & Records') $headXml

Upsert @(
    (Part 'mQ-default-aaaa-1' $doc $name 'Books & Records' ''),
    (Part 'mQ-default-aaaa-2' $doc $name 'This handbook explains the ledgers.' ''),
    (Part 'mQ-default-aaaa-3' $doc $name 'Books & Records' ''),
    (Part 'mQ-default-aaaa-4' $doc $name 'Keep every invoice for seven years.' '')
)
ToolConnected $true
Request $key @(@($idToc, $tocXml), @($idIntro, (Xml $intro)), @($idHead, $headXml), @($idClose, (Xml $closing)))

$segs = (Json (Call 'HandleSegments' 'GET' '/v1/segments')).segments
Check 'get_segments: the entry shows its own tags' ($segs[0].taggedSource -eq $tocXml) ($segs[0] | ConvertTo-Json -Compress)
Check 'and the heading shows its own, not the entry''s' ($segs[2].taggedSource -eq $headXml) ($segs[2] | ConvertTo-Json -Compress)
Check 'a row with nothing to show beyond its text has no taggedSource' ($null -eq $segs[1].taggedSource)

$tocTarget  = '</inline_tag><inline_tag id="1"><inline_tag id="2">Boekhouding <spec_char val="&amp;"/> administratie</inline_tag><inline_tag id="4">'
$headTarget = '<inline_tag id="0"/>Boekhouding <spec_char val="&amp;"/> administratie'
$r = StageHttp @(@{ partId = 'mQ-default-aaaa-1'; target = $tocTarget }, @{ partId = 'mQ-default-aaaa-3'; target = $headTarget })
Check 'both staged by row id, with no warning' ($r.Status -eq 200 -and $r.Body -notmatch 'WARNING') $r.Body
Check 'as two entries' ((StagedCount) -eq 2)

$list = (Json (Call 'HandleStagedList' 'GET' '/v1/staged')).staged
if ($null -eq $list) { $list = (Json (Call 'HandleStagedList' 'GET' '/v1/staged')).entries }
Check 'get_staged lists one entry per variant, each with its row and the count' (@($list).Count -eq 2 -and @($list | Where-Object { $_.variants -eq 2 }).Count -eq 2 -and @($list | Where-Object { $_.partId -eq 'mQ-default-aaaa-3' }).Count -eq 1) (Call 'HandleStagedList' 'GET' '/v1/staged').Body
Check 'each stored under its own tagged source' (@($list | Where-Object { $_.source -eq $tocXml }).Count -eq 1 -and @($list | Where-Object { $_.source -eq $headXml }).Count -eq 1)

$rt = Serve $toc $key $idToc
$rh = Serve $heading $key $idHead
Check 'the entry is delivered' ($null -ne $rt -and $null -eq $rt.Exception -and $null -ne $rt.Translation)
Check 'with exactly its five tags, in place' ((Amp (XmlIn $rt.Translation $toc)) -eq '</inline_tag><inline_tag id="1"><inline_tag id="2">Boekhouding & administratie</inline_tag><inline_tag id="4">') (XmlIn $rt.Translation $toc)
Check 'the heading is delivered with its one' ($null -ne $rh -and (Amp (XmlIn $rh.Translation $heading)) -eq '<inline_tag id="0"/>Boekhouding & administratie') $(if ($rh) { XmlIn $rh.Translation $heading })
Check 'neither loses its "&"' ((Plain $rt.Translation).Contains('Boekhouding & administratie') -and (Plain $rh.Translation).Contains('Boekhouding & administratie')) ((Plain $rt.Translation) + ' | ' + (Plain $rh.Translation))
Check 'neither is labelled as having tag trouble' ($rt.Info -notmatch 'tags' -and $rh.Info -notmatch 'tags') ($rt.Info + ' | ' + $rh.Info)

# The translator's view after Pre-translate: the live view has the words, never memoQ's tags.
Upsert @(
    (Part 'mQ-default-aaaa-1' $doc $name 'Books & Records' 'Boekhouding & administratie'),
    (Part 'mQ-default-aaaa-3' $doc $name 'Books & Records' 'Boekhouding & administratie')
)
$v = Json (Call 'HandleStagedVerify' 'GET' '/v1/staged/verify')
Check 'compare_staged_to_grid: rows with tags whose words arrived are matches, not "differs"' ($v.matches -eq 2 -and $v.differs -eq 0 -and $v.tagIssues -eq 0) (Call 'HandleStagedVerify' 'GET' '/v1/staged/verify').Body
$q = Json (Call 'HandleQaCheck' 'GET' '/v1/qa-check?type=tags')
Check 'check_tags: both compared on memoQ''s own tags, nothing found' ($q.found -eq 0 -and $q.note -match '2 row\(s\) compared') ($q | ConvertTo-Json -Compress -Depth 4)

# ==============================================================================
Write-Host '--- 2. staged for one row only: the other gets it in ITS tags, or nothing'
ClearAll
[void](StageDirect @(, @($tocXml, $tocTarget)))
$k2 = 'acme-proj-002'
Request $k2 @(@($idToc, $tocXml), @($idHead, $headXml))
$rh = Serve $heading $k2 $idHead
Check 'the heading is answered from the entry''s translation, rebuilt in the heading''s own tag' ($null -ne $rh -and $null -ne $rh.Translation -and (Amp (XmlIn $rh.Translation $heading)) -eq '<inline_tag id="0"/>Boekhouding & administratie') $(if ($rh -and $rh.Translation) { XmlIn $rh.Translation $heading })
Check 'and says so under the hit' ($rh.Info -match 'tags rebuilt from this row') $rh.Info

# No fit: the staged translation has a tag PAIR around a word, this row a single tag after it.
ClearAll
$pairRow   = Seg 'Press ' (Tag 'Open' 'b') 'Start' (Tag 'Close' 'b') ' now'
$singleRow = Seg 'Press Start' (Tag 'Empty' 'x') ' now'
$idPair = [Guid]::NewGuid(); $idSingle = [Guid]::NewGuid()
[void](StageDirect @(, @((Xml $pairRow), 'Druk nu op <inline_tag id="0">Start</inline_tag>')))
Request $k2 @(@($idPair, (Xml $pairRow)), @($idSingle, (Xml $singleRow)))
$rs = Serve $singleRow $k2 $idSingle
Check 'nothing fits: nothing is delivered' ($null -ne $rs -and $null -eq $rs.Translation -and $null -ne $rs.Exception) $(if ($rs) { [string]$rs.Info })
Check 'memoQ is told why, under the grid' ($rs.Exception.Message -match 'different tags' -and $rs.Exception.Message -match 'Nothing was written') $rs.Exception.Message
$rp = Serve $pairRow $k2 $idPair
Check 'the row it WAS staged for still gets it, tags and all' ($null -ne $rp.Translation -and (XmlIn $rp.Translation $pairRow) -eq 'Druk nu op <inline_tag id="0">Start</inline_tag>') $(if ($rp.Translation) { XmlIn $rp.Translation $pairRow })
$rows = $capture.GetMethod('RowsOf', $Static).Invoke($null, [object[]]@($k2))
$held = @($rows | Where-Object { $_.Id -eq $idSingle })[0]
Check 'the row is recorded: its tagged source, the staged target, the reason' ($held.TagNote -match 'not delivered' -and $held.StagedTarget -match 'Druk nu op' -and $null -eq $held.Delivered) ([string]$held.TagNote)
$reqView = Json (Call 'HandleSegments' 'GET' '/v1/segments?view=requests')
Check 'and the requests view shows it against that row' (@($reqView.segments | Where-Object { $_.tagNote -match 'not delivered' -and $_.source -eq (Xml $singleRow) }).Count -eq 1) ($reqView | ConvertTo-Json -Compress -Depth 4)

# A target with tags memoQ's converter refuses must never become plain text without its "&".
$plainSeg = Seg 'Tom & Jerry'
$fallback = $tagBridge.GetMethod('FromTaggedText', $Static).Invoke($null, @('Tom <spec_char val="&amp;"/> Jerry<inline_tag id="7"/>', $plainSeg))
Check 'the last-resort fallback keeps a special character as its character' ((Plain $fallback) -eq 'Tom & Jerry') (Plain $fallback)

# ==============================================================================
Write-Host '--- 3. the same words in three tag variants, and a fourth nobody staged'
ClearAll
$v0 = Seg 'Total amount'
$v1 = Seg (Tag 'Empty' 'bm') 'Total amount'
$v2 = Seg (Tag 'Open' 'b') 'Total amount' (Tag 'Close' 'b')
$v3 = Seg 'Total ' (Tag 'Empty' 'x') 'amount'
[void](StageDirect @(
    @((Xml $v0), 'Totaalbedrag A'),
    @((Xml $v1), '<inline_tag id="0"/>Totaalbedrag B'),
    @((Xml $v2), '<inline_tag id="0">Totaalbedrag C</inline_tag>')
))
Check 'three entries for one set of words' ((StagedCount) -eq 3)
$none = [Guid]::Empty
Check 'the plain row gets the plain one' ((XmlIn (Serve $v0 '' $none).Translation $v0) -eq 'Totaalbedrag A')
Check 'the row with one tag gets its own' ((XmlIn (Serve $v1 '' $none).Translation $v1) -eq '<inline_tag id="0"/>Totaalbedrag B')
Check 'the row with a pair gets its own' ((XmlIn (Serve $v2 '' $none).Translation $v2) -eq '<inline_tag id="0">Totaalbedrag C</inline_tag>')
$r3 = Serve $v3 '' $none
Check 'a fourth variant, tag inside the text: the tag-free translation, labelled' ($null -ne $r3.Translation -and (Plain $r3.Translation) -match 'Totaalbedrag A' -and $r3.Info -match 'inline tags not placed \(1 missing\)') ([string]$r3.Info)
$list = (Json (Call 'HandleStagedList' 'GET' '/v1/staged?tagIssues=true'))
Check 'get_staged can list just the entries with tag trouble' ($list.matched -eq 1) (Call 'HandleStagedList' 'GET' '/v1/staged?tagIssues=true').Body

# ==============================================================================
Write-Host '--- 4. staging again replaces, and warnings at staging time'
ClearAll
[void](StageDirect @(, @($headXml, '<inline_tag id="0"/>Eerste versie')))
[void](StageDirect @(, @($headXml, '<inline_tag id="0"/>Tweede versie')))
Check 'a pair staged again is still one entry' ((StagedCount) -eq 1)
Check 'and the new translation is the one delivered' ((XmlIn (Serve $heading '' $none).Translation $heading) -eq '<inline_tag id="0"/>Tweede versie')
[void](StageDirect @(, @('Books & Records', 'Derde versie')))
Check 'staged again by its words: two entries, the row still gets the one in its tags' ((StagedCount) -eq 2 -and (XmlIn (Serve $heading '' $none).Translation $heading) -eq '<inline_tag id="0"/>Tweede versie')

ClearAll
Upsert @((Part 'mQ-default-bbbb-1' $doc $name 'Grand total' ''))
ToolConnected $true
Request 'acme-proj-003' @(, @([Guid]::NewGuid(), 'Grand total'))
$r = StageHttp @(@{ source = '<inline_tag id="0"/>Grand total'; target = '<inline_tag id="0"/>Eindtotaal' })
$r = StageHttp @(@{ source = 'Grand total'; target = '<inline_tag id="0">Eindtotaal</inline_tag>' })
Check 'same words, a tag-free source, targets with different tags: warned' ($r.Status -eq 200 -and $r.Body -match 'same words as another') $r.Body

$r = StageHttp @(@{ partId = 'mQ-default-zzzz-99'; source = 'Fallback text'; target = 'Terugvaltekst' })
Check 'an unknown row id is said, and the pair kept under the source it came with' ($r.Status -eq 200 -and $r.Body -match 'row id this plugin does not know' -and $r.Body -match 'mQ-default-zzzz-99') $r.Body
$r = StageHttp @(@{ partId = 'mQ-default-zzzz-98'; target = 'Zonder bron' })
Check 'an unknown row id with no source text stages nothing, and still answers' ($r.Status -lt 500 -and $r.Body -match 'row id this plugin does not know|source') $r.Body

$r = StageHttp @(@{ source = 'Profit <spec_char val="&amp;"/> loss'; target = 'Winst en verlies' })
Check 'a target that leaves out a special character the source has: warned' ($r.Body -match 'special character') $r.Body
$r = StageHttp @(@{ source = 'Assets <spec_char val="&amp;"/> liabilities'; target = 'Activa & passiva' })
Check 'written as the character itself it is no complaint' ($r.Body -notmatch 'special character') $r.Body

# ==============================================================================
Write-Host '--- 5. trailing whitespace before a closing tag'
Check 'a space inside the closing marker goes' ((Trail '<b>Donaties aan goede doelen </b>' $null) -eq '<b>Donaties aan goede doelen</b>')
Check 'so does one before memoQ''s closing tag' ((Trail '<inline_tag id="0">Donaties aan goede doelen </inline_tag>' '<inline_tag id="0">Donations to charity</inline_tag>') -eq '<inline_tag id="0">Donaties aan goede doelen</inline_tag>')
Check 'and before several' ((Trail 'x <i><b>y  </b></i>  ' $null) -eq 'x <i><b>y</b></i>')
Check 'a space before a trailing single tag stays when the source has one there too' ((Trail 'tekst <inline_tag id="0"/>' 'text <inline_tag id="0"/>') -eq 'tekst <inline_tag id="0"/>')
Check 'and goes when the source has none' ((Trail 'tekst <inline_tag id="0"/>' 'text<inline_tag id="0"/>') -eq 'tekst<inline_tag id="0"/>')
Check 'space inside the text is never touched' ((Trail 'a <b>b</b> c' $null) -eq 'a <b>b</b> c')
Check 'a clean target is untouched' ((Trail '<b>schoon</b>' $null) -eq '<b>schoon</b>')
Check 'an all-whitespace target is left alone' ((Trail '   ' $null) -eq '   ')
Check 'null stays null' ($null -eq $shape.GetMethod('NormaliseTrailing', $Static).Invoke($null, [object[]]@($null, $null)))
ClearAll
Request 'acme-proj-004' @(, @([Guid]::NewGuid(), '<inline_tag id="0">Donations to charity</inline_tag>'))
$r = StageHttp @(@{ source = '<inline_tag id="0">Donations to charity</inline_tag>'; target = '<inline_tag id="0">Donaties aan goede doelen </inline_tag>' })
$e = $staged.GetMethod('TryGetPeek', $Static).Invoke($null, [object[]]@('<inline_tag id="0">Donations to charity</inline_tag>', $LP))
Check 'stage_translations stores it without the space, and says so' ($e.Target -eq '<inline_tag id="0">Donaties aan goede doelen</inline_tag>' -and $r.Body -match 'trailing whitespace removed') $r.Body

# ==============================================================================
Write-Host '--- 6. a paragraph memoQ splits into rows: one entry per sentence'
ClearAll
$docP = [Guid]'bbbbbbbb-1111-4bbb-8ccc-0123456789ab'
$s1 = Seg 'The meter is read monthly.'
$s2 = Seg 'Press ' (Tag 'Open' 'b') 'Reset' (Tag 'Close' 'b') ' afterwards.'
$s3 = Seg 'Then close the cover.'
$para = 'The meter is read monthly. Press <b>Reset</b> afterwards. Then close the cover.'
Upsert @(
    (Part 'mQ-default-cccc-1' $docP 'Acme PROJ-002 manual.docx' 'Maintenance' ''),
    (Part 'mQ-default-cccc-2' $docP 'Acme PROJ-002 manual.docx' $para '')
)
ToolConnected $true
$kP = 'acme-proj-005'
$idS2 = [Guid]::NewGuid()
Request $kP @(@([Guid]::NewGuid(), 'Maintenance'), @([Guid]::NewGuid(), (Xml $s1)), @($idS2, (Xml $s2)), @([Guid]::NewGuid(), (Xml $s3)))
$p = (Json (Call 'HandleSegments' 'GET' '/v1/segments')).segments[1]
Check 'the paragraph lists its three rows' (@($p.sentences).Count -eq 3) ($p | ConvertTo-Json -Compress -Depth 4)
Check 'the second has its own tagged source' ($p.sentences[1].taggedSource -eq (Xml $s2)) ($p.sentences[1] | ConvertTo-Json -Compress)
Check 'and the range go_to_segment takes' ($para.Substring($p.sentences[1].sourceStart, $p.sentences[1].sourceLength).Trim() -eq 'Press <b>Reset</b> afterwards.') ("" + $p.sentences[1].sourceStart + '+' + $p.sentences[1].sourceLength)
Check 'the paragraph itself claims no single tagged source' ($null -eq $p.taggedSource)

$r = StageHttp @(@{ partId = 'mQ-default-cccc-2'; sentence = 2; target = 'Druk daarna op <inline_tag id="0">Reset</inline_tag>.' })
Check 'staged for sentence 2, under that row''s own tagged source' ($r.Status -eq 200 -and $r.Body -notmatch 'WARNING' -and $null -ne $staged.GetMethod('TryGetPeek', $Static).Invoke($null, [object[]]@((Xml $s2), $LP))) $r.Body
$rs2 = Serve $s2 $kP $idS2
Check 'and delivered to it with its pair' ((XmlIn $rs2.Translation $s2) -eq 'Druk daarna op <inline_tag id="0">Reset</inline_tag>.')
$r = StageHttp @(@{ partId = 'mQ-default-cccc-2'; target = 'De hele alinea in een keer.' })
Check 'the whole paragraph staged at once: warned that it matches no row' ($r.Body -match 'splits\s+into several grid rows') $r.Body
$r = StageHttp @(@{ partId = 'mQ-default-cccc-2'; sentence = 9; source = 'x'; target = 'y' })
Check 'a sentence the paragraph does not have: said' ($r.Body -match 'sentence its paragraph does not have') $r.Body

# Text memoQ has not asked about stays visible, marked as such.
Upsert @((Part 'mQ-default-cccc-3' $docP 'Acme PROJ-002 manual.docx' 'Then close the cover. Nobody asked about this one yet.' ''))
$p3 = (Json (Call 'HandleSegments' 'GET' '/v1/segments')).segments[2]
Check 'a paragraph partly asked about: the rest is listed as not requested' (@($p3.sentences | Where-Object { $_.requested -eq $false }).Count -ge 1) ($p3 | ConvertTo-Json -Compress -Depth 4)

# ==============================================================================
Write-Host '--- 7. duplicates nobody can tell apart are listed, never guessed'
ClearAll
$docD = [Guid]'cccccccc-1111-4bbb-8ccc-0123456789ab'
Upsert @(
    (Part 'mQ-default-dddd-1' $docD 'Acme PROJ-003 list.docx' 'Books & Records' ''),
    (Part 'mQ-default-dddd-2' $docD 'Acme PROJ-003 list.docx' 'Books & Records' '')
)
ToolConnected $true
# Two requests of one row each (grid lookups): no neighbours to anchor on.
Request 'acme-proj-006' @(, @($idToc, $tocXml))
Request 'acme-proj-006' @(, @($idHead, $headXml))
$segs = (Json (Call 'HandleSegments' 'GET' '/v1/segments')).segments
Check 'neither row is given a tagged source' ($null -eq $segs[0].taggedSource -and $null -eq $segs[1].taggedSource) ($segs | ConvertTo-Json -Compress -Depth 4)
Check 'both list the two candidates' (@($segs[0].taggedSourceCandidates).Count -eq 2 -and @($segs[1].taggedSourceCandidates).Count -eq 2)
$r = StageHttp @(@{ partId = 'mQ-default-dddd-1'; target = 'Boekhouding & administratie' })
Check 'staging such a row says the tags are not known' ($r.Body -match 'nothing yet tells which row is which') $r.Body
$a1 = Serve $toc 'acme-proj-006' $idToc
$a2 = Serve $heading 'acme-proj-006' $idHead
Check 'on delivery each row still gets its OWN tags around the words' ((Amp (XmlIn $a1.Translation $toc)) -eq '</inline_tag><inline_tag id="1"><inline_tag id="2">Boekhouding & administratie</inline_tag><inline_tag id="4">' -and (Amp (XmlIn $a2.Translation $heading)) -eq '<inline_tag id="0"/>Boekhouding & administratie') ((XmlIn $a1.Translation $toc) + ' | ' + (XmlIn $a2.Translation $heading))

# ==============================================================================
Write-Host '--- 8. the requests view, while the live view is connected'
$r = Call 'HandleSegments' 'GET' '/v1/segments?view=requests'
$j = Json $r
Check 'view=requests reaches what memoQ sent, row by row' ($r.Status -eq 200 -and $j.source -match 'translation requests' -and $j.total -eq 2 -and $j.segments[0].source -eq $tocXml) $r.Body
Check 'with what was delivered for each' ($j.segments[1].delivered -match 'inline_tag id="0"/>Boekhouding') $r.Body
$r = Call 'HandleSegments' 'GET' '/v1/segments?view=live'
Check 'view=live is the live view' ($r.Status -eq 200 -and (Json $r).source -match 'live view') $r.Body
$r = Call 'HandleSegments' 'GET' '/v1/segments?view=bogus'
Check 'an unknown view is refused, naming the two' ($r.Status -eq 400 -and $r.Body -match 'live or requests') $r.Body

# ==============================================================================
Write-Host '--- 9. the checks: words compared apart from tags'
ClearAll
$docQ = [Guid]'dddddddd-1111-4bbb-8ccc-0123456789ab'
$qa1 = Seg 'Open the ' (Tag 'Open' 'b') 'File' (Tag 'Close' 'b') ' menu.'
$qa2 = Seg 'Choose Save' (Tag 'Empty' 'x') ' twice.'
$qa3 = Seg 'Close the window.'
$qa4 = Seg 'Restart the device.'
$i1 = [Guid]::NewGuid(); $i2 = [Guid]::NewGuid(); $i3 = [Guid]::NewGuid(); $i4 = [Guid]::NewGuid()
$kQ = 'acme-proj-007'
Upsert @(
    (Part 'mQ-default-eeee-1' $docQ 'Acme PROJ-004 guide.docx' 'Open the <b>File</b> menu.' ''),
    (Part 'mQ-default-eeee-2' $docQ 'Acme PROJ-004 guide.docx' 'Choose Save twice.' ''),
    (Part 'mQ-default-eeee-3' $docQ 'Acme PROJ-004 guide.docx' 'Close the window.' ''),
    (Part 'mQ-default-eeee-4' $docQ 'Acme PROJ-004 guide.docx' 'Restart the device.' '')
)
ToolConnected $true
Request $kQ @(@($i1, (Xml $qa1)), @($i2, (Xml $qa2)), @($i3, (Xml $qa3)), @($i4, (Xml $qa4)))
[void](StageDirect @(
    @((Xml $qa1), 'Open het menu <inline_tag id="0">Bestand</inline_tag>.'),
    @('Choose Save twice.', 'Kies twee keer Opslaan.'),
    @((Xml $qa3), 'Sluit het venster.'),
    @((Xml $qa4), 'Start het apparaat opnieuw.')
))
[void](Serve $qa1 $kQ $i1); $d2 = Serve $qa2 $kQ $i2; [void](Serve $qa3 $kQ $i3); [void](Serve $qa4 $kQ $i4)
Check 'row 2 was delivered without the tag inside its text, and labelled' ($d2.Info -match 'inline tags not placed \(1 missing\)') $d2.Info
# The grid afterwards: row 3 was reworded by the translator, row 4 is as delivered.
Upsert @(
    (Part 'mQ-default-eeee-1' $docQ 'Acme PROJ-004 guide.docx' 'Open the <b>File</b> menu.' 'Open het menu <b>Bestand</b>.'),
    (Part 'mQ-default-eeee-2' $docQ 'Acme PROJ-004 guide.docx' 'Choose Save twice.' 'Kies twee keer Opslaan.'),
    (Part 'mQ-default-eeee-3' $docQ 'Acme PROJ-004 guide.docx' 'Close the window.' 'Doe het venster dicht.'),
    (Part 'mQ-default-eeee-4' $docQ 'Acme PROJ-004 guide.docx' 'Restart the device.' 'Start het apparaat opnieuw.')
)
$r = Call 'HandleStagedVerify' 'GET' '/v1/staged/verify'; $v = Json $r
Check 'compare: three rows match on their words, tags or no tags' ($v.matches -eq 3) $r.Body
Check 'the reworded row is the only "differs"' ($v.differs -eq 1 -and @($v.problems | Where-Object { $_.partId -eq 'mQ-default-eeee-3' }).Count -eq 1) $r.Body
Check 'the tag difference is reported on its own, with the row''s tagged source and the staged target' ($v.tagIssues -eq 1 -and $v.tagProblems[0].partId -eq 'mQ-default-eeee-2' -and $v.tagProblems[0].taggedSource -eq (Xml $qa2) -and $v.tagProblems[0].stagedTarget -eq 'Kies twee keer Opslaan.' -and $v.tagProblems[0].note -match 'not placed') $r.Body

$r = Call 'HandleQaCheck' 'GET' '/v1/qa-check?type=tags'; $q = Json $r
Check 'check_tags finds the row whose inline tag was left out' ($q.found -eq 1 -and $q.issues[0].partId -eq 'mQ-default-eeee-2' -and $q.issues[0].detail -match '1 of the source''s 1 inline tag') $r.Body
Check 'the row with a pair, complete, is not flagged for the live view''s <b>' (@($q.issues | Where-Object { $_.partId -eq 'mQ-default-eeee-1' }).Count -eq 0) $r.Body
Check 'the row edited since is counted as not checkable, never passed' ($q.note -match '1 row\(s\) NOT checkable' -and $q.note -match '3 row\(s\) compared') $q.note
# A paragraph memoQ never asked about falls back to the live view's markers, and says so.
Upsert @((Part 'mQ-default-eeee-5' $docQ 'Acme PROJ-004 guide.docx' 'A <b>bold</b> claim.' 'Een gewaagde bewering.'))
$r = Call 'HandleQaCheck' 'GET' '/v1/qa-check?type=tags'; $q = Json $r
Check 'a paragraph never requested: compared on formatting markers, and labelled as that' ($q.found -eq 2 -and @($q.issues | Where-Object { $_.partId -eq 'mQ-default-eeee-5' -and $_.detail -match 'formatting markers only' }).Count -eq 1) $r.Body

# The staging-time check: by number, kind and count.
function Problems([string]$s, [string]$t) {
    $list = [Collections.Generic.List[Collections.Generic.KeyValuePair[string,string]]]::new()
    $list.Add([Collections.Generic.KeyValuePair[string,string]]::new($s, $t))
    $a = New-Object object[] 1; $a[0] = $list
    return @($pairCheck.GetMethod('Problems', $Static).Invoke($null, $a))
}
Check 'a pair where the source has a single tag is a complaint, though the counts of names agree' (@(Problems 'a<inline_tag id="0"/><inline_tag id="1"/> b' 'x <inline_tag id="0">y</inline_tag>').Count -eq 1)
Check 'a tag number the source does not have is a complaint' (@(Problems 'a <inline_tag id="0"/> b' 'x <inline_tag id="3"/> y').Count -eq 1)
Check 'the same tags moved are not' (@(Problems '<inline_tag id="0"/>a b' 'x <inline_tag id="0"/>y').Count -eq 0)
$f = Fit $tocXml $headTarget
Check 'the heading''s translation does not fit the entry (a single tag where a closing one stands)' (-not $f.Valid)
$f = Fit $tocXml $tocTarget
Check 'the entry''s own fits whole' ($f.Valid -and $f.Missing -eq 0 -and $f.SourceTags -eq 5)

# ==============================================================================
Write-Host '--- 10. at the size of a real job'
ClearAll
$N = 5000
$docS = [Guid]'eeeeeeee-1111-4bbb-8ccc-0123456789ab'
$parts = New-Object System.Collections.ArrayList
$items = New-Object System.Collections.ArrayList
$reqRows = New-Object System.Collections.ArrayList
for ($i = 1; $i -le $N; $i++) {
    # Every 50th row repeats one heading's words, with a tag on every other of them.
    if ($i % 50 -eq 0) { $text = 'Recurring heading' ; $xml = $(if ($i % 100 -eq 0) { '<inline_tag id="0"/>Recurring heading' } else { 'Recurring heading' }) }
    else { $text = "Clause $i states that item $i is due within $i days."; $xml = $(if ($i % 7 -eq 0) { "Clause $i states that <inline_tag id=""0"">item $i</inline_tag> is due within $i days." } else { $text }) }
    [void]$parts.Add((Part "mQ-default-ffff-$i" $docS 'Acme PROJ-005 contract.docx' $text ''))
    [void]$reqRows.Add(@([Guid]::NewGuid(), $xml))
    $target = $xml.Replace('Clause', 'Artikel').Replace('Recurring heading', 'Terugkerende kop')
    [void]$items.Add(@($xml, $target))
}
$sw = [Diagnostics.Stopwatch]::StartNew()
Upsert $parts.ToArray()
ToolConnected $true
for ($i = 0; $i -lt $N; $i += 10) { Request 'acme-proj-008' $reqRows.GetRange($i, 10).ToArray() }
$tCapture = $sw.ElapsedMilliseconds; $sw.Restart()
$accepted = StageDirect $items.ToArray()
$tStage = $sw.ElapsedMilliseconds; $sw.Restart()
$find = $staged.GetMethod('TryGetPeek', $Static)
$hits = 0
foreach ($r in $reqRows) { if ($null -ne $find.Invoke($null, [object[]]@([string]$r[1], $LP))) { $hits++ } }
$tFind = $sw.ElapsedMilliseconds; $sw.Restart()
$r = Call 'HandleSegments' 'GET' '/v1/segments?offset=4900&limit=100'
$tSegments = $sw.ElapsedMilliseconds; $sw.Restart()
$rv = Call 'HandleStagedVerify' 'GET' '/v1/staged/verify'
$tVerify = $sw.ElapsedMilliseconds; $sw.Restart()
$rq = Call 'HandleQaCheck' 'GET' '/v1/qa-check?type=tags'
$tQa = $sw.ElapsedMilliseconds; $sw.Restart()
$rs = StageHttp @(1..200 | ForEach-Object { @{ partId = "mQ-default-ffff-$($_ * 7)"; target = "Artikel <inline_tag id=""0"">x</inline_tag> $_" } })
$tStageHttp = $sw.ElapsedMilliseconds
Write-Host ("    $N rows: capture $tCapture ms, stage $tStage ms, $N lookups $tFind ms, get_segments $tSegments ms, compare $tVerify ms, check_tags $tQa ms, stage 200 by row id $tStageHttp ms")
Check "all the distinct pairs are staged" ($accepted -eq $N -and (StagedCount) -eq ($N - 98)) ("accepted $accepted, held " + (StagedCount))
Check 'every row finds its translation' ($hits -eq $N) "$hits"
$j = Json $r
Check 'get_segments answers a page of it, tags on the rows that have them' ($r.Status -eq 200 -and @($j.segments).Count -eq 100 -and @($j.segments | Where-Object { $_.taggedSource -match 'inline_tag' }).Count -ge 10) ''
Check 'compare_staged_to_grid answers' ($rv.Status -eq 200 -and (Json $rv).rows -eq $N) $rv.Body.Substring(0, [Math]::Min(300, $rv.Body.Length))
Check 'check_tags answers' ($rq.Status -eq 200) ''
Check 'staging 200 by row id answers' ($rs.Status -eq 200) $rs.Body.Substring(0, [Math]::Min(300, $rs.Body.Length))
Check 'none of it takes long (each step under 5 s)' (($tCapture, $tStage, $tFind, $tSegments, $tVerify, $tQa, $tStageHttp | Measure-Object -Maximum).Maximum -lt 5000) ''

# ==============================================================================
Write-Host '--- 11. the tool descriptions say what the code does'
$tools = (Get-Content (Join-Path $PSScriptRoot '..\src\Supervertaler.MemoQ\Resources\mcp-tools.json') -Raw -Encoding UTF8 | ConvertFrom-Json).tools
function Tool($n) { return @($tools | Where-Object { $_.name -eq $n })[0] }
$t = Tool 'get_segments'
Check 'get_segments takes view, and forwards it' ($null -ne $t.inputSchema.properties.view -and $t.paramMap.view -eq 'view')
Check 'and describes sentences and candidates' ($t.description -match 'sentences' -and $t.description -match 'taggedSourceCandidates')
$t = Tool 'stage_translations'
Check 'stage_translations describes the sentence number' ($t.description -match 'sentence' -and ($t.inputSchema.properties.pairs.items.properties.sentence -ne $null))
Check 'and that a translation whose tags cannot be fitted is not delivered' ($t.description -match 'not delivered|nothing is written|nothing is delivered')
Check 'get_staged takes tagIssues' ($null -ne (Tool 'get_staged').inputSchema.properties.tagIssues -and (Tool 'get_staged').paramMap.tagIssues -eq 'tagIssues')
Check 'compare_staged_to_grid describes tagProblems' ((Tool 'compare_staged_to_grid').description -match 'tagProblems')
Check 'check_tags no longer claims to compare markers by name only' ((Tool 'check_tags').description -match 'not checkable|NOT checkable')

ClearAll
Finish
