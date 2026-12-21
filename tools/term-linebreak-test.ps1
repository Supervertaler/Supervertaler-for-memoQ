# A term matches across a soft return, a tab or a double space.
#
# A term is stored with single spaces (TermText.Clean). A segment can hold a soft
# return (LF, CR LF or CR), a tab or two spaces between the same words. Until this
# fix the matcher compared the two as written, so a two-line title never showed
# its term. Two or more line breaks stay a barrier, so a document joined by blank
# lines never matches a term across paragraphs. The duplicate check on add now
# compares an old row stored with a line break the same way.
#
# In memoQ itself a Word soft return or tab arrives as an inline TAG, which
# Segment.PlainText drops, gluing the words. TagBridge.ToTermText makes a
# standalone or structural tag a space and skips formatting tags; the tag
# section builds real memoQ segments and checks matches and offsets.
#
# Run through tools\run-harness.ps1. memoQ must be closed. Nothing of the
# translator's is read or written: the terms are this test's own, and the
# database is a temporary file deleted afterwards.
#
#   -ScaleOnly   only the speed section; it runs against a build without the fix
#                too, for comparison. Through run-harness.ps1 (which cannot pass a
#                switch) set $env:SV_SCALE_ONLY = '1' instead.
param([switch]$ScaleOnly)
if ($env:SV_SCALE_ONLY -eq '1') { $ScaleOnly = [switch]$true }

$ErrorActionPreference = 'Stop'
$MemoQPath = $env:SV_MEMOQ_PATH
$PluginDll = "$PSScriptRoot\..\src\Supervertaler.MemoQ\bin\Release\Supervertaler.MemoQ.dll"
$Scratch   = Join-Path $env:TEMP ('sv-term-linebreak-' + [Guid]::NewGuid().ToString('N'))

$script:probed = @{}
[AppDomain]::CurrentDomain.add_AssemblyResolve([System.ResolveEventHandler] {
    param($s, $e)
    $name = ($e.Name -split ',')[0]
    if ($script:probed.ContainsKey($name)) { return $null }
    $script:probed[$name] = $true
    foreach ($dir in @($MemoQPath, "$MemoQPath\Addins")) {
        $candidate = Join-Path $dir "$name.dll"
        if (Test-Path $candidate) { try { return [Reflection.Assembly]::LoadFrom($candidate) } catch { return $null } }
    }
    return $null
})

$plugin = [Reflection.Assembly]::LoadFrom($PluginDll)
$NPS = [Reflection.BindingFlags]'NonPublic,Static'

$pass = 0
$fail = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("PASS {0}" -f $name) }
    else { $script:fail++; Write-Host ("FAIL {0}  {1}" -f $name, $detail) -ForegroundColor Red }
}

$IndexType = $plugin.GetType('Supervertaler.MemoQ.Core.TermIndex')
$EntryType = $plugin.GetType('Supervertaler.MemoQ.Core.TermIndex+Entry')
$FindLoaded = $IndexType.GetMethod('FindLoaded', $NPS)
$RebuildMethod = $IndexType.GetMethod('Rebuild', $NPS)
foreach ($x in @($IndexType, $EntryType, $FindLoaded, $RebuildMethod)) { if ($null -eq $x) { throw 'a required member was not found' } }

function Load($terms) {
    # $terms: array of @(source, target, caseSensitive)
    $list = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType($EntryType))
    $id = 1
    foreach ($t in $terms) {
        $e = [Activator]::CreateInstance($EntryType, $true)
        $EntryType.GetProperty('Source').SetValue($e, [string]$t[0])
        $EntryType.GetProperty('Target').SetValue($e, [string]$t[1])
        $EntryType.GetProperty('CaseSensitive').SetValue($e, [bool]$t[2])
        $EntryType.GetProperty('TermbaseId').SetValue($e, [long]1)
        $list.Add($e)
        $id++
    }
    $IndexType.GetField('_entries', $NPS).SetValue($null, $list.PSObject.BaseObject)
    $null = $RebuildMethod.Invoke($null, $null)
}
function Find([string]$text) {
    $a = [object[]]::new(2); $a[0] = $text; $a[1] = $null
    return ,@($FindLoaded.Invoke($null, $a))
}
function Hits([string]$text) {
    $out = @()
    foreach ($m in (Find $text)) { $out += [pscustomobject]@{ Source = $m.Entry.Source; Start = $m.Start; Length = $m.Length; Text = $text.Substring($m.Start, $m.Length) } }
    return ,$out
}

$LF = "`n"; $CR = "`r"; $TAB = "`t"; $NBSP = [string][char]0xA0

if (-not $ScaleOnly) {
    # =========================================================================
    Write-Host '--- matching across whitespace'
    # =========================================================================
    Load @(
        @('zelfrijdend voertuig', 'self-driving vehicle', $false),
        @('besturen van een zelfrijdend voertuig', 'controlling a self-driving vehicle', $false),
        @('werkwijze', 'method', $false),
        @('AC Motor', 'AC motor', $true)
    )

    $forms = [ordered]@{
        'LF'           = $LF
        'CR LF'        = $CR + $LF
        'CR'           = $CR
        'tab'          = $TAB
        'double space' = '  '
        'space + LF'   = ' ' + $LF
        'LF + spaces'  = $LF + '   '
        'nbsp + LF'    = $NBSP + $LF
    }
    foreach ($name in $forms.Keys) {
        $gap = $forms[$name]
        $seg = 'Een zelfrijdend' + $gap + 'voertuig rijdt.'
        $h = Hits $seg
        $want = 'zelfrijdend' + $gap + 'voertuig'
        $hit = @($h | Where-Object { $_.Source -eq 'zelfrijdend voertuig' })
        Check "a stored two-word term matches across $name" ($hit.Count -eq 1) ("hits: " + (($h | ForEach-Object { $_.Source }) -join ' | '))
        if ($hit.Count -eq 1) {
            Check "  the offsets cover the original characters ($name)" ($hit[0].Start -eq 4 -and $hit[0].Text -ceq $want) ("start=$($hit[0].Start) length=$($hit[0].Length)")
        }
    }

    # The title from the report: two lines, the term in the middle of the break.
    $title = 'ZELFRIJDEND VOERTUIG, SYSTEEM EN WERKWIJZE VOOR HET BESTUREN' + $CR + $LF + 'VAN EEN ZELFRIJDEND VOERTUIG'
    $h = Hits $title
    $long = @($h | Where-Object { $_.Source -eq 'besturen van een zelfrijdend voertuig' })
    Check 'a long term spanning the soft return of a two-line title matches' ($long.Count -eq 1) ("hits: " + (($h | ForEach-Object { $_.Source + '@' + $_.Start }) -join ' | '))
    if ($long.Count -eq 1) {
        $at = $title.IndexOf('BESTUREN')
        Check '  its offsets start at BESTUREN and end at the last VOERTUIG' ($long[0].Start -eq $at -and $long[0].Start + $long[0].Length -eq $title.Length) ("start=$($long[0].Start) length=$($long[0].Length)")
    }
    $first = @($h | Where-Object { $_.Source -eq 'zelfrijdend voertuig' })
    Check '  the first ZELFRIJDEND VOERTUIG still matches on its own' ($first.Count -eq 1 -and $first[0].Start -eq 0)
    Check '  werkwijze matches with its own offsets' (@($h | Where-Object { $_.Source -eq 'werkwijze' -and $_.Text -ceq 'WERKWIJZE' }).Count -eq 1)
    $spans = @($h | Sort-Object Start)
    $overlap = $false
    for ($i = 1; $i -lt $spans.Count; $i++) { if ($spans[$i].Start -lt $spans[$i-1].Start + $spans[$i-1].Length) { $overlap = $true } }
    Check '  no two matches overlap' (-not $overlap)

    Write-Host '--- what must not match'
    Check 'words in another order do not match' (@((Hits ('voertuig' + $LF + 'zelfrijdend'))).Count -eq 0)
    Check 'a longer word after the break does not match' (@((Hits ('zelfrijdend' + $LF + 'voertuigen'))).Count -eq 0)
    Check 'a blank line (LF LF) is a barrier' (@((Hits ('zelfrijdend' + $LF + $LF + 'voertuig'))).Count -eq 0)
    Check 'a blank line (CR LF CR LF) is a barrier' (@((Hits ('zelfrijdend' + $CR + $LF + $CR + $LF + 'voertuig'))).Count -eq 0)
    Check 'a blank line with spaces in it is a barrier' (@((Hits ('zelfrijdend ' + $LF + '  ' + $LF + ' voertuig'))).Count -eq 0)
    Check 'a case-sensitive term still needs its case across a break' (@((Hits ('ac' + $LF + 'motor'))).Count -eq 0)
    $cs = Hits ('The AC' + $LF + 'Motor runs')
    Check 'a case-sensitive term matches with its case across a break' ($cs.Count -eq 1 -and $cs[0].Text -ceq ('AC' + $LF + 'Motor'))

    # =========================================================================
    Write-Host '--- tags between words (how memoQ delivers a Word soft return or tab)'
    # =========================================================================
    # memoQ's Word filter turns Shift+Enter and a tab into an inline tag, and
    # Segment.PlainText drops it, gluing the words. TagBridge.ToTermText gives
    # one character per formatted position: a standalone or structural tag is a
    # space, an opening or closing tag is skipped. Offsets are memoQ's own.
    $common = [Reflection.Assembly]::LoadFrom((Join-Path $MemoQPath 'MemoQ.Addins.Common.dll'))
    $ns = 'MemoQ.Addins.Common.DataStructures.'
    $TagTypes = $common.GetType($ns + 'InlineTagTypes')
    $AttrType = $common.GetType($ns + 'AttrValPair')
    $InlineTagType = $common.GetType($ns + 'InlineTag')
    $BuilderType = $common.GetType($ns + 'SegmentBuilder')
    $ToTermText = $plugin.GetType('Supervertaler.MemoQ.Core.TagBridge').GetMethod('ToTermText', [Reflection.BindingFlags]'Public,Static')
    if ($null -eq $ToTermText) { throw 'TagBridge.ToTermText not found' }

    function Tag([string]$type, [string]$name) {
        [Activator]::CreateInstance($InlineTagType, @([Enum]::Parse($TagTypes, $type), $name, [Array]::CreateInstance($AttrType, 0)))
    }
    # Parts: a string is text; @('Empty','tab') an inline tag; 'STRUCT' a structural tag.
    function Seg($parts) {
        $sb = [Activator]::CreateInstance($BuilderType)
        foreach ($p in $parts) {
            if ($p -is [array]) { $sb.AppendInlineTag((Tag $p[0] $p[1])) }
            elseif ($p -ceq 'STRUCT') { $sb.AppendStructuralTag() }
            else { $sb.AppendString([string]$p) }
        }
        return $sb.ToSegment()
    }
    function TagHits($segment) {
        $text = [string]$ToTermText.Invoke($null, @($segment))
        $out = @()
        foreach ($m in (Find $text)) { $out += [pscustomobject]@{ Source = $m.Entry.Source; Start = $m.Start; Length = $m.Length } }
        return ,$out
    }
    function One($hits, [string]$source) { return ,@($hits | Where-Object { $_.Source -eq $source }) }

    Load @(
        @('steering arrangement', 'stuurinrichting', $false),
        @('hydrogenated vegetable oil', 'gehydrogeneerde plantaardige olie', $false),
        @('steering', 'besturing', $false)
    )

    # The two cases measured live in memoQ 12.
    $s = Seg @('The steering', @('Empty', 'bpt'), 'arrangement turns the front wheels.')
    $h = One (TagHits $s) 'steering arrangement'
    Check 'a soft-return tag between two words: the term matches' ($h.Count -eq 1)
    if ($h.Count -eq 1) { Check '  the highlight runs from steering to arrangement, tag included' ($h[0].Start -eq 4 -and $h[0].Length -eq 20) "start=$($h[0].Start) length=$($h[0].Length)" }
    Check '  memoQ''s own PlainText would have glued the words' ($s.PlainText -like '*steeringarrangement*')

    $s = Seg @('Hydrogenated', @('Empty', 'tab'), 'vegetable oil is used.')
    $h = One (TagHits $s) 'hydrogenated vegetable oil'
    Check 'a tab tag between two words: the term matches' ($h.Count -eq 1 -and $h[0].Start -eq 0 -and $h[0].Length -eq 26) ("hits: " + (($h | ForEach-Object { "$($_.Start)+$($_.Length)" }) -join ' '))

    $s = Seg @('The steering ', @('Empty', 'br'), 'arrangement.')
    $h = One (TagHits $s) 'steering arrangement'
    Check 'a space and a tag together count as one gap' ($h.Count -eq 1 -and $h[0].Start -eq 4 -and $h[0].Length -eq 21)

    $s = Seg @('The steering', 'STRUCT', 'arrangement.')
    $h = One (TagHits $s) 'steering arrangement'
    Check 'a structural tag between two words counts as a gap' ($h.Count -eq 1 -and $h[0].Start -eq 4 -and $h[0].Length -eq 20)

    # Formatting tags: bold on one word, bold inside a word, bold round the term.
    $s = Seg @('The ', @('Open', 'b'), 'steering', @('Close', 'b'), ' arrangement.')
    $h = One (TagHits $s) 'steering arrangement'
    Check 'bold on one word of the term: it matches' ($h.Count -eq 1)
    if ($h.Count -eq 1) { Check '  the highlight starts after the opening tag and ends on the last letter' ($h[0].Start -eq 5 -and $h[0].Length -eq 21) "start=$($h[0].Start) length=$($h[0].Length)" }

    $s = Seg @('The steer', @('Open', 'b'), 'ing', @('Close', 'b'), ' arrangement.')
    $h = One (TagHits $s) 'steering arrangement'
    Check 'bold inside a word does not split it' ($h.Count -eq 1 -and $h[0].Start -eq 4 -and $h[0].Length -eq 22) ("hits: " + (($h | ForEach-Object { "$($_.Start)+$($_.Length)" }) -join ' '))

    $s = Seg @(@('Open', 'b'), 'steering arrangement', @('Close', 'b'), '.')
    $h = One (TagHits $s) 'steering arrangement'
    Check 'a term wrapped in bold: the tags stay outside the highlight' ($h.Count -eq 1 -and $h[0].Start -eq 1 -and $h[0].Length -eq 20) ("hits: " + (($h | ForEach-Object { "$($_.Start)+$($_.Length)" }) -join ' '))

    Write-Host '--- tags: what must not match'
    $all = TagHits (Seg @('The arrangement', @('Empty', 'bpt'), 'steering.'))
    Check 'words in another order across a tag do not match' ((One $all 'steering arrangement').Count -eq 0)
    $all = TagHits (Seg @('The steering', @('Empty', 'tab'), 'arrangements.'))
    Check 'a longer word after the tag does not match' ((One $all 'steering arrangement').Count -eq 0)
    $all = TagHits (Seg @('Hydrogenated', @('Open', 'b'), @('Close', 'b'), 'vegetable oil.'))
    Check 'formatting tags with no space between the words do not invent a gap' ((One $all 'hydrogenated vegetable oil').Count -eq 0)
    $all = TagHits (Seg @('Oversteering', @('Empty', 'tab'), 'arrangement.'))
    Check 'a tag does not make part of a word match' ((One $all 'steering arrangement').Count -eq 0 -and (One $all 'steering').Count -eq 0)

    Write-Host '--- tags: the text the matcher gets'
    $s = Seg @('The ', @('Open', 'b'), 'steer', @('Close', 'b'), 'ing', @('Empty', 'tab'), 'x', 'STRUCT', 'y.')
    $t = [string]$ToTermText.Invoke($null, @($s))
    Check 'one character per formatted position' ($t.Length -eq $s.Length) "text=$($t.Length) segment=$($s.Length)"
    $plainSeg = Seg @('No tags here.')
    Check 'a segment without tags is its plain text' (([string]$ToTermText.Invoke($null, @($plainSeg))) -ceq 'No tags here.')

    Write-Host '--- text with nothing to collapse'
    Load @(,@('zelfrijdend voertuig', 'self-driving vehicle', $false))
    $plain = 'Een zelfrijdend voertuig.'
    $h = Hits $plain
    Check 'plain text matches as before' ($h.Count -eq 1 -and $h[0].Start -eq 4 -and $h[0].Length -eq 20) ("hits: " + (($h | ForEach-Object { "$($_.Source)@$($_.Start)+$($_.Length)" }) -join " | "))
    $edge = Hits ($LF + 'zelfrijdend' + $TAB + 'voertuig' + $LF)
    Check 'a break at the very start and end of the text' ($edge.Count -eq 1 -and $edge[0].Start -eq 1 -and $edge[0].Length -eq 20)

    Write-Host '--- terms stored before writes were cleaned'
    Load @(
        @(('zelfrijdend' + $CR + $LF + 'voertuig'), 'self-driving vehicle', $false),
        @(' werkwijze  voor  het ', 'method for the', $false)
    )
    Check 'an old term holding CR LF matches a single-space segment' ((Hits 'Een zelfrijdend voertuig.').Count -eq 1)
    Check 'an old term holding CR LF matches a segment with LF' ((Hits ('Een zelfrijdend' + $LF + 'voertuig.')).Count -eq 1)
    $h = Hits 'De werkwijze voor het besturen.'
    Check 'an old term with double and outer spaces matches' ($h.Count -eq 1 -and $h[0].Text -ceq 'werkwijze voor het') ("hits=$($h.Count)")

    # =========================================================================
    Write-Host '--- the duplicate check on add'
    # =========================================================================
    $env:PATH = "$MemoQPath;$env:PATH"
    foreach ($d in @('System.Memory','System.Runtime.CompilerServices.Unsafe','SQLitePCLRaw.core',
                     'SQLitePCLRaw.provider.dynamic_cdecl','SQLitePCLRaw.batteries_v2','Microsoft.Data.Sqlite')) {
        $null = [Reflection.Assembly]::LoadFrom((Join-Path $MemoQPath "$d.dll"))
    }
    [SQLitePCL.Batteries_V2]::Init()

    $db     = $plugin.GetType('Supervertaler.MemoQ.Core.TermbaseDb')
    $writer = $plugin.GetType('Supervertaler.MemoQ.Core.TermbaseWriter')
    New-Item -ItemType Directory -Path $Scratch | Out-Null
    $TestDb = Join-Path $Scratch 'supervertaler.db'
    $db.GetField('PathOverride', $NPS).SetValue($null, $TestDb)
    try {
        $a = [object[]]::new(4); $a[0] = 'Line break test'; $a[1] = 'nl'; $a[2] = 'en'; $a[3] = ''
        $tb = [long]$writer.GetMethod('Create', $NPS).Invoke($null, $a)
        function AddTerm([string]$s, [string]$t) {
            $a = [object[]]::new(5); $a[0] = $tb; $a[1] = $s; $a[2] = $t; $a[3] = $false; $a[4] = $null
            return [long]$writer.GetMethod('AddTerm', $NPS).Invoke($null, $a)
        }
        function TryAdd([string]$s, [string]$t) {
            try { $null = AddTerm $s $t; return 'added' } catch { return $_.Exception.InnerException.Message }
        }

        $con = New-Object Microsoft.Data.Sqlite.SqliteConnection("Data Source=$TestDb;Foreign Keys=False")
        $con.Open()
        function Scalar([string]$sql) { $c = $con.CreateCommand(); $c.CommandText = $sql; return $c.ExecuteScalar() }
        try {
            # An old row, as a build before the clean-up could have written it.
            $cmd = $con.CreateCommand()
            $cmd.CommandText = "insert into termbase_terms (source_term, target_term, termbase_id, term_uuid) values (@s, 'self-driving vehicle', @tb, 'u-legacy-1')"
            $null = $cmd.Parameters.AddWithValue('@s', 'zelfrijdend' + $CR + $LF + 'voertuig')
            $null = $cmd.Parameters.AddWithValue('@tb', $tb)
            $null = $cmd.ExecuteNonQuery()

            $r = TryAdd 'zelfrijdend voertuig' 'self-driving vehicle'
            Check 'adding a term already stored with a line break is refused' ($r -like '*already*') $r
            $r = TryAdd ('Zelfrijdend' + $TAB + 'Voertuig') 'Self-driving  vehicle'
            Check 'the same term with a tab and other case is refused too' ($r -like '*already*') $r
            $r = TryAdd 'self-driving vehicle' ('zelfrijdend' + $LF + 'voertuig')
            Check 'and the same pair the other way round' ($r -like '*already*') $r

            foreach ($pair in @(
                @('LF', ('stuur' + $LF + 'wiel')),
                @('CR LF', ('rem' + $CR + $LF + 'pedaal')),
                @('CR', ('gas' + $CR + 'pedaal')),
                @('tab', ('voor' + $TAB + 'as')),
                @('double space', ('achter  as')))) {
                $before = [long](Scalar "select count(*) from termbase_terms")
                $id = AddTerm $pair[1] 'x'
                $stored = [string](Scalar "select source_term from termbase_terms where id = $id")
                $want = ($pair[1] -replace '\s+', ' ')
                Check "a term added with $($pair[0]) is stored with one space" ($stored -ceq $want) ("stored='" + ($stored -replace "`r", '\r' -replace "`n", '\n') + "'")
                $r = TryAdd $want 'x'
                Check "  and adding it again is refused" ($r -like '*already*') $r
            }
            $r = TryAdd 'zelfrijdend voertuigen' 'self-driving vehicles'
            Check 'a different term is still added' ($r -eq 'added') $r
        }
        finally { $con.Close(); [Microsoft.Data.Sqlite.SqliteConnection]::ClearAllPools() }
    }
    finally {
        $db.GetField('PathOverride', $NPS).SetValue($null, $null)
        if (Test-Path $Scratch) { Remove-Item $Scratch -Recurse -Force }
    }
}

# =============================================================================
Write-Host '--- scale'
# =============================================================================
$rng = New-Object System.Random 4242
$letters = 'abcdefghijklmnopqrstuvwxyz'
$vocab = New-Object 'System.Collections.Generic.List[string]'
$seen = @{}
while ($vocab.Count -lt 4000) {
    $len = $rng.Next(3, 11); $w = ''
    for ($i = 0; $i -lt $len; $i++) { $w += $letters[$rng.Next(26)] }
    if (-not $seen.ContainsKey($w)) { $seen[$w] = 1; $vocab.Add($w) }
}
$TermCount = 20000
$terms = New-Object 'System.Collections.Generic.List[object]'
$sourceSeen = @{}
while ($terms.Count -lt $TermCount) {
    $n = $rng.Next(1, 4)
    $words = @(); for ($i = 0; $i -lt $n; $i++) { $words += $vocab[$rng.Next($vocab.Count)] }
    $s = $words -join ' '
    if ($sourceSeen.ContainsKey($s)) { continue }
    $sourceSeen[$s] = 1
    $terms.Add(@($s, ('t' + $terms.Count), $false))
}
$sw = [Diagnostics.Stopwatch]::StartNew()
Load $terms
$sw.Stop()
Write-Host ("   index of {0} terms built in {1} ms" -f $TermCount, $sw.ElapsedMilliseconds)

# A long segment: 1,200 words, with a soft return, a tab or a double space
# between one word pair in ten. Two-word terms are planted across some of them.
$sb = New-Object System.Text.StringBuilder
$gaps = @($LF, ($CR + $LF), $TAB, '  ')
for ($i = 0; $i -lt 1200; $i++) {
    if ($i -gt 0) { if ($i % 10 -eq 0) { $null = $sb.Append($gaps[($i / 10) % 4]) } else { $null = $sb.Append(' ') } }
    $null = $sb.Append($vocab[$rng.Next($vocab.Count)])
}
$longSeg = $sb.ToString()
$planted = @($terms | Where-Object { ($_[0] -split ' ').Count -eq 2 } | Select-Object -First 1)[0][0]
$longSeg = $longSeg + $LF + ($planted -replace ' ', $LF) + '.'
Write-Host ("   segment of {0} characters" -f $longSeg.Length)

$null = Find $longSeg   # warm up
$runs = 20
$sw = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt $runs; $i++) { $found = Find $longSeg }
$sw.Stop()
$perCall = $sw.Elapsed.TotalMilliseconds / $runs
Write-Host ("   SCALE: one lookup on the long segment: {0:N1} ms ({1} matches)" -f $perCall, $found.Count)
Check 'a lookup of a long segment against 20,000 terms takes under 250 ms' ($perCall -lt 250) ("{0:N1} ms" -f $perCall)

$short = 'Een zelfrijdend' + $LF + 'voertuig rijdt op de weg.'
$sw = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt 1000; $i++) { $null = Find $short }
$sw.Stop()
Write-Host ("   SCALE: one lookup on an ordinary segment: {0:N3} ms" -f ($sw.Elapsed.TotalMilliseconds / 1000))

if (-not $ScaleOnly) {
    $hit = @($found | Where-Object { $_.Entry.Source -ceq $planted })
    Check 'the term planted across a soft return at the end of the long segment is found' ($hit.Count -ge 1)
}

Write-Host ''
Write-Host ("{0} passed, {1} failed" -f $pass, $fail)
if ($fail -gt 0) { exit 1 }
