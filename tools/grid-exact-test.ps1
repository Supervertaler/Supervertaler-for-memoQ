# The review grid on memoQ's own rows (Core\MemoQRows.cs): number, status, lock.
#
# A stand-in for memoQ's editor runs on a UI thread of its own, off screen: the
# same type and member names, in an assembly of the same name, so the reader
# finds it the way it finds memoQ's. Checked: the rows and what is staged for
# them; nothing ever written to a row; a dialogue open, a send, a frozen UI
# thread and a closed window; the paragraphs taking over and saying so; go to;
# 5,000 and 10,000 rows, with the longest time the UI thread was held. Last,
# that the installed memoQ still has every member the reader needs.
#
# Run through tools\run-harness.ps1 with memoQ closed. ASCII only.
. (Join-Path $PSScriptRoot 'bridge-test-common.ps1')
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$fake = Join-Path $script:tmp 'MemoQ.Translation.GUI.dll'
Add-Type -OutputAssembly $fake -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
using System; using System.Collections.Generic; using System.Diagnostics; using System.Drawing; using System.Threading; using System.Windows.Forms;
namespace MemoQ.Translation {
  public class FormattedString { public string S; public string StoredText { get { return S; } } }
  public class Segment { readonly FormattedString f; public Segment(string s) { f = new FormattedString { S = s }; } public FormattedString FinalText { get { return f; } } }
  public interface RowDecoration { bool Locked { get; } ushort TranslationState { get; } int MatchRate { get; } }
  public class Deco : RowDecoration {
    public static int Writes; public bool L; public ushort T; public int M;
    public bool Locked { get { return L; } set { L = value; Writes++; } }
    public ushort TranslationState { get { return T; } set { T = value; Writes++; } }
    public int MatchRate { get { return M; } set { M = value; Writes++; } } }
  public interface TranslationRow { Guid RowID { get; } Segment Source { get; } Segment Target { get; } RowDecoration Decoration { get; } }
  public class Row : TranslationRow { public Guid I; public Segment S, T; public Deco D = new Deco();
    public Guid RowID { get { return I; } } public Segment Source { get { return S; } } public Segment Target { get { return T; } } public RowDecoration Decoration { get { return D; } } }
  public class TranslationDocument { public Guid G; public List<Row> R = new List<Row>(); public int Thread, Wrong;
    public Guid DocumentGuid { get { return G; } } public int AllRowCount { get { return R.Count; } }
    public List<Row> Shown; List<Row> V { get { return Shown ?? R; } }   // a filter in memoQ
    public int RowCount { get { return V.Count; } } public TranslationRow this[int i] { get { return V[i]; } }
    public TranslationRow GetRowNoFilterSort(int i) { if (System.Threading.Thread.CurrentThread.ManagedThreadId != Thread) Wrong++; return R[i]; } }
  public class DocumentControl : UserControl { public object Document { get { return null; } } }
  public class TranslationControl : DocumentControl { public TranslationDocument D; public int A = -1;
    public new TranslationDocument Document { get { return D; } } public int ActiveRowIndex { get { return A; } } internal TranslationRow ActiveRow { get { return null; } } }
  public class NoLock : UserControl { public object Document { get { return null; } } }
  public class Window : Form {
    protected override bool ShowWithoutActivation { get { return true; } }
    public TranslationControl C = new TranslationControl { Dock = DockStyle.Fill };
    public static Window Open(Guid doc) {
      Window w = null; var ready = new ManualResetEvent(false);
      var t = new Thread(() => {
        w = new Window { StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ShowInTaskbar = false };
        w.C.D = new TranslationDocument { G = doc, Thread = System.Threading.Thread.CurrentThread.ManagedThreadId };
        var p = new Panel { Dock = DockStyle.Fill }; p.Controls.Add(w.C); w.Controls.Add(p);
        w.Shown += (s, e) => ready.Set(); Application.Run(w); });
      t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start(); ready.WaitOne(10000); return w; }
    public void Fill(int n, bool targets) { Invoke((Action)(() => { C.D.R.Clear();
      for (var i = 1; i <= n; i++) C.D.R.Add(new Row { I = new Guid("00000000-0000-4000-8000-" + i.ToString("000000000000")),
        S = new Segment("Sentence number " + i + " of the test manual."), T = new Segment(targets && i % 10 != 0 ? "Zin nummer " + i + " van de testhandleiding." : "") }); C.A = 0; })); }
    public void Set(int n, string source, string target, int state, bool locked, int match) { Invoke((Action)(() => { var r = C.D.R[n - 1];
      if (source != null) r.S = new Segment(source); if (target != null) r.T = new Segment(target); r.D.T = (ushort)state; r.D.L = locked; r.D.M = match; })); }
    public void Cursor_(int n) { Invoke((Action)(() => C.A = n - 1)); }
    public void Filter(int n) { Invoke((Action)(() => { C.D.Shown = n == 0 ? null : new List<Row> { C.D.R[n - 1] }; C.A = 0; })); }
    public void Dialogue(bool open) { Invoke((Action)(() => Enabled = !open)); }
    public void Freeze(int ms) { BeginInvoke((Action)(() => System.Threading.Thread.Sleep(ms))); }
    public void Shut() { Invoke((Action)Close); }
  }
  // The longest the UI thread kept something else waiting.
  public class Pulse { volatile bool stop; Thread t; public double Longest;
    public Pulse(Control c) { t = new Thread(() => { while (!stop) { var s = Stopwatch.StartNew(); c.Invoke((Action)(() => { })); var ms = s.Elapsed.TotalMilliseconds; if (ms > Longest) Longest = ms; Thread.Sleep(1); } }); t.IsBackground = true; t.Start(); }
    public void Stop() { stop = true; t.Join(); } }
}
'@
$asm = [Reflection.Assembly]::LoadFrom($fake)
$windowT = $asm.GetType('MemoQ.Translation.Window'); $pulseT = $asm.GetType('MemoQ.Translation.Pulse'); $decoT = $asm.GetType('MemoQ.Translation.Deco')

$rowsT    = PluginType 'Supervertaler.MemoQ.Core.MemoQRows'
$accessT  = PluginType 'Supervertaler.MemoQ.Core.MemoQRows+Access'
$staged   = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations'
$pairT    = PluginType 'Supervertaler.MemoQ.Core.StagedTranslations+Pair'
$capture  = PluginType 'Supervertaler.MemoQ.Core.CaptureStore'
$rowSeenT = PluginType 'Supervertaler.MemoQ.Core.CaptureStore+RowSeen'
$DOC = [Guid]'55555555-aaaa-4bbb-8ccc-0123456789ab'
$NAME = 'Acme PROJ-001 manual.docx'

function Forget { $rowsT.GetMethod('Forget', $Static).Invoke($null, $null) | Out-Null }
function Stage($items) {
    $list = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType($pairT))
    foreach ($i in $items) { $p = [Activator]::CreateInstance($pairT, $true); $pairT.GetField('Source').SetValue($p, [string]$i[0]); $pairT.GetField('Target').SetValue($p, [string]$i[1]); $list.Add($p) }
    $m = $staged.GetMethods($Static) | Where-Object { $_.Name -eq 'Stage' -and $_.GetParameters().Count -eq 4 }
    $a = [object[]]::new(4); $a[0] = $list.PSObject.BaseObject; $a[1] = 'eng-GB-dut-NL'; $a[2] = 'test'
    $m.Invoke($null, $a) | Out-Null
}
function Request($rows) {
    $list = [Activator]::CreateInstance([System.Collections.Generic.List`1].MakeGenericType($rowSeenT)); $n = 0
    foreach ($r in $rows) { $seen = [Activator]::CreateInstance($rowSeenT); $rowSeenT.GetField('Id').SetValue($seen, [Guid]$r[0]); $rowSeenT.GetField('Source').SetValue($seen, [string]$r[1]); $rowSeenT.GetField('Index').SetValue($seen, [int]$n); $list.Add($seen); $n++ }
    $a = [object[]]::new(4); $a[0] = 'test-exact'; $a[1] = 'eng-GB'; $a[2] = 'dut-NL'; $a[3] = $list.PSObject.BaseObject
    $capture.GetMethod('RecordRows', $Static).Invoke($null, $a) | Out-Null
}
function Part([string]$id, [string]$source, [string]$target) {
    $p = NewPart $id $DOC $NAME $source $target
    $partType.GetField('SourceLangCode').SetValue($p, 'eng-GB'); $partType.GetField('TargetLangCode').SetValue($p, 'dut-NL')
    return $p
}
function GridCall([string]$since = '') { return Call 'HandleGrid' 'GET' ('/v1/grid?since=' + (Esc $since)) }
function GridOf([string]$since = '') { return (GridCall $since).Body | ConvertFrom-Json }
function Id([int]$n) { return [Guid]('00000000-0000-4000-8000-' + $n.ToString('000000000000')) }
function Src([int]$n) { return "Sentence number $n of the test manual." }
function Tgt([int]$n) { return "Zin nummer $n van de testhandleiding." }

ToolConnected $true
$w = $windowT.GetMethod('Open').Invoke($null, @($DOC))
$tag = [string][char]0xFFFD
$keep = [NullString]::Value   # a plain $null arrives as empty text
try {
    Write-Host '--- memoQ''s rows, one for one'
    $w.Fill(8, $false)
    $w.Set(1, $keep, (Tgt 1), 3000, $false, 0)
    $w.Set(2, "The steering${tag}arrangement turns the front wheels.", '', 0, $false, 0)
    $w.Set(3, 'First here.', 'Iets anders.', 2000, $false, 0)
    $w.Set(4, 'Second here.', '', 6000, $false, 0)
    $w.Set(5, $keep, '', 0, $true, 0)
    $w.Set(6, $keep, 'Uit het geheugen.', 1000, $false, 101)
    $w.Set(7, 'First here.', '', 0, $false, 0)
    $w.Cursor_(4)
    Upsert @((Part 'mQ-default-v-1' (Src 1) (Tgt 1)), (Part 'mQ-default-v-2' 'The steering' ''), (Part 'mQ-default-v-3' 'arrangement turns the front wheels.' ''),
        (Part 'mQ-default-v-4' 'First here. Second here.' 'Iets anders.'), (Part 'mQ-default-v-5' (Src 5) ''), (Part 'mQ-default-v-6' (Src 6) 'Uit het geheugen.'),
        (Part 'mQ-default-v-7' 'First here.' ''), (Part 'mQ-default-v-8' (Src 8) ''))
    $tagged = 'The steering<inline_tag id="0"/>arrangement turns the front wheels.'
    Request @(, @((Id 2), $tagged))
    Stage @(@((Src 1), (Tgt 1)), @($tagged, 'Het stuur<inline_tag id="0"/>draait.'), @('First here.', 'Eerste hier.'), @((Src 5), (Tgt 5)))
    $r = GridCall; $g = $r.Body | ConvertFrom-Json; $x = @($g.rows)
    Check 'eight rows, memoQ''s own, though the live view has eight paragraphs cut elsewhere' ($g.exact -and $x.Count -eq 8) $r.Body
    Check 'numbered 1 to 8' ((($x | ForEach-Object { $_.number }) -join ',') -eq '1,2,3,4,5,6,7,8') $r.Body
    Check 'statuses as memoQ has them' ($x[0].status -eq 3000 -and $x[2].status -eq 2000 -and $x[3].status -eq 6000 -and $x[5].status -eq 1000 -and $x[5].matchRate -eq 101) $r.Body
    Check 'only row 5 is locked, and says a send leaves it out' ($x[4].locked -and @($x | Where-Object { $_.locked }).Count -eq 1 -and $x[4].note -like '*locked in memoQ*') $r.Body
    Check 'the cursor''s row' ($g.activeKey -eq $x[3].key) $r.Body
    Check 'row 1 in memoQ, row 2 waiting, row 4 nothing staged' ($x[0].state -eq 'landed' -and $x[1].state -eq 'waiting' -and $x[3].state -eq 'nothing') $r.Body
    Check 'a tag memoQ has asked about keeps its number' ($x[1].source -eq $tagged) $x[1].source
    Check 'nothing shares a cell' (@($x | Where-Object { $_.shared -or $_.joined }).Count -eq 0)
    Check 'go to: the second sentence of its paragraph' ($x[3].partId -eq 'mQ-default-v-4' -and $x[3].start -eq 12 -and $x[3].length -eq 12) ($x[3] | ConvertTo-Json -Compress)
    Check 'go to: the same words twice, each in its own place' ($x[2].partId -eq 'mQ-default-v-4' -and $x[2].start -eq 0 -and $x[6].partId -eq 'mQ-default-v-7') ($x[6] | ConvertTo-Json -Compress)
    Check 'go to: the row split over two paragraphs, at the first' ($x[1].partId -eq 'mQ-default-v-2' -and $x[7].partId -eq 'mQ-default-v-8')

    Write-Host '--- changes'
    $v = $g.version
    Check 'nothing changed: unchanged' ((GridOf $v).unchanged)
    $w.Set(4, $keep, 'Tweede hier.', 2000, $false, 0); $n = GridOf $v
    Check 'typed in memoQ: seen, without the live view saying so' (-not $n.unchanged -and $n.rows[3].inMemoQ -eq 'Tweede hier.' -and $n.rows[3].status -eq 2000)
    $w.Set(4, $keep, $keep, 3000, $false, 0); $n2 = GridOf $n.version
    Check 'only confirmed: seen' (-not $n2.unchanged -and $n2.rows[3].status -eq 3000)
    $w.Set(4, $keep, $keep, 3000, $true, 0); $n3 = GridOf $n2.version
    Check 'only locked: seen' (-not $n3.unchanged -and $n3.rows[3].locked)
    $w.Cursor_(6); $n4 = GridOf $n3.version
    Check 'the cursor moved: seen' (-not $n4.unchanged -and $n4.activeKey -eq $n4.rows[5].key)
    $w.Filter(5); $n5 = GridOf $n4.version
    Check 'memoQ filtered to row 5 alone: all rows still there, and row 5 is the cursor''s' (@($n5.rows).Count -eq 8 -and $n5.activeKey -eq $n5.rows[4].key)
    $w.Filter(0)

    Write-Host '--- memoQ busy'
    $w.Dialogue($true); $b = GridOf
    Check 'a dialogue open in memoQ: busy, rows not read' ($b.busy -and -not $b.version)
    $w.Dialogue($false)
    Check 'and closed: the rows again' ((GridOf).exact)
    $token = ((Call 'HandleSendBegin' 'POST' '/v1/send/begin?seconds=60').Body | ConvertFrom-Json).token
    Check 'during a send: busy, what is on screen stays' ((GridOf).busy)
    Forget
    $p = GridOf
    Check 'the grid first opened during a send: paragraphs, not an empty grid' (-not $p.busy -and -not $p.exact -and @($p.rows).Count -gt 0)
    Call 'HandleSendEnd' 'POST' ('/v1/send/end?token=' + (Esc $token)) | Out-Null
    Check 'after it: memoQ''s rows' ((GridOf).exact)
    $w.Freeze(4000); $sw = [Diagnostics.Stopwatch]::StartNew(); $b = GridOf
    Check "memoQ frozen: an answer all the same, in $($sw.ElapsedMilliseconds) ms, and not wrong rows" ($sw.ElapsedMilliseconds -lt 3900 -and ($b.busy -or -not $b.exact))
    Start-Sleep -Milliseconds 4500
    $deadline = (Get-Date).AddSeconds(8); do { $b = GridOf; if (-not $b.exact) { Start-Sleep -Milliseconds 300 } } while (-not $b.exact -and (Get-Date) -lt $deadline)
    Check 'and when it answers again: memoQ''s rows' ($b.exact)

    Write-Host '--- many rows'
    $idle = @{}
    foreach ($n in 5000, 10000) {
        $staged.GetMethod('Clear', $Static).Invoke($null, $null) | Out-Null; $capture.GetMethod('Clear', $Static).Invoke($null, $null) | Out-Null; ClearLive; ToolConnected $true; Forget
        $w.Fill($n, $true)
        Upsert @(1..$n | ForEach-Object { Part "mQ-default-v-$_" (Src $_) '' })
        Stage @(1..$n | ForEach-Object { , @((Src $_), (Tgt $_)) }); Request @(1..$n | ForEach-Object { , @((Id $_), (Src $_)) })
        $pulse = $pulseT.GetConstructors()[0].Invoke(@($w)); Start-Sleep -Milliseconds 200; $quiet = $pulse.Longest
        $r = GridCall; $g = $r.Body | ConvertFrom-Json
        $sw.Restart(); $u = GridOf $g.version; $idle[$n] = $sw.ElapsedMilliseconds
        $w.Set(77, $keep, 'Anders.', 2000, $false, 0); $sw.Restart(); $c = GridOf $g.version; $one = $sw.ElapsedMilliseconds
        $pulse.Stop()
        Check "$n rows: all there, in order, placed" (@($g.rows).Count -eq $n -and $g.rows[$n - 1].number -eq $n -and $g.rows[$n - 1].partId -eq "mQ-default-v-$n" -and @($g.rows | Where-Object { $_.state -eq 'landed' }).Count -eq ($n * 9 / 10))
        Write-Host ("    first answer {0} ms, unchanged {1} ms, one row typed {2} ms (parsing included); UI thread held at most {3:N1} ms (idle machine {4:N1} ms)" -f $g.ms, $idle[$n], $one, $pulse.Longest, $quiet)
        Check "$n rows: unchanged is cheap, one change is seen" ($u.unchanged -and $idle[$n] -lt 100 -and $c.rows[76].status -eq 2000)
        Check "$n rows: memoQ's UI thread never held noticeably" ($pulse.Longest -lt 60) "$($pulse.Longest) ms"
        # The live view out of step with the rows: nothing to place, and no slower for it.
        ClearLive; ToolConnected $true; Upsert @(1..$n | ForEach-Object { Part "mQ-default-v-$_" "Unrelated text $_." '' })
        $z = GridOf
        Check "$n rows, none found in the live view: $($z.ms) ms, rows still shown, no go to" ($z.ms -lt 3000 -and @($z.rows).Count -eq $n -and -not $z.rows[0].partId)
    }

    Write-Host '--- memoQ''s rows out of reach'
    $w.Fill(3, $false); $g = GridOf
    Check 'three rows' ($g.exact -and @($g.rows).Count -eq 3)
    Check 'read on memoQ''s UI thread only, and nothing ever written' ($w.C.D.Wrong -eq 0 -and $decoT.GetField('Writes').GetValue($null) -eq 0)
    $w.Shut(); $g2 = GridOf $g.version
    Check 'the editor closed: the live view''s paragraphs, not numbered' (-not $g2.unchanged -and -not $g2.exact -and @($g2.rows).Count -gt 0 -and -not $g2.rows[0].number)
    Check 'asked again: unchanged' ((GridOf $g2.version).unchanged)
    $w = $windowT.GetMethod('Open').Invoke($null, @([Guid]'77777777-aaaa-4bbb-8ccc-0123456789ab')); $w.Fill(5, $false); Forget
    Check 'another document''s editor open: not taken for this one' (-not (GridOf).exact)
    $a = [object[]]@($asm.GetType('MemoQ.Translation.NoLock'), $null)
    $made = $accessT.GetMethod('Of', $Static).Invoke($null, $a)
    Check 'a memoQ without a member: refused, naming it' ($null -eq $made -and $a[1] -like 'memoQ has changed*') $a[1]

    Write-Host '--- the memoQ installed here'
    $real = [Reflection.Assembly]::LoadFile((Join-Path $MemoQPath 'MemoQ.Translation.GUI.dll'))
    $a = [object[]]@($real.GetType('MemoQ.Translation.TranslationControl'), $null)
    $made = $accessT.GetMethod('Of', $Static).Invoke($null, $a)
    Check "has every member the grid needs ($MemoQPath)" ($null -ne $made) $a[1]
}
finally { try { if (-not $w.IsDisposed) { $w.Shut() } } catch { } }
Finish
