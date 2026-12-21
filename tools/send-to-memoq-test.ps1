# Send to memoQ, the companion window's button (docs/design/memoq-review-grid.md, step 2).
#
# Three parts, none of which drives memoQ:
#   1. SendChecks: the facts and files that must be right before memoQ is touched.
#   2. SendToMemoQ, the sequencer, against a scripted fake memoQ on a fake clock:
#      the happy path, memoQ's warnings, and every way a send can stop
#      (dialogue never appears, wrong dialogue, memoQ closed, cancelled in memoQ
#      or from the window, a check failing with the dialogue left open...).
#      In every one, the plugin's send window must be closed again.
#   3. UiaMemoQWindows, the real UI Automation code, against a test window of
#      this script's own: off screen, never activated, not in the taskbar. This
#      proves the hand-declared COM interfaces, not memoQ's control names.
#
# Run through tools\run-harness.ps1 only.
# ASCII only: Windows PowerShell 5.1 misreads a file without a byte order mark.
$ErrorActionPreference = 'Stop'
if (-not $env:SUPERVERTALER_HARNESS) { Write-Host 'Run this through tools\run-harness.ps1, never directly.'; exit 2 }

$EditorExe = (Resolve-Path "$PSScriptRoot\..\src\Supervertaler.PromptEditor\bin\Release\Supervertaler.PromptEditor.exe").Path
Add-Type -AssemblyName System.Windows.Forms
$editor = [Reflection.Assembly]::LoadFrom($EditorExe)

# Add-Type takes a reference only as a .dll path, so the fake below compiles
# against a copy, and its reference is answered at run time with the editor
# already loaded.
$RefCopy = Join-Path $env:SV_TEST_DATA 'Supervertaler.PromptEditor.dll'
Copy-Item $EditorExe $RefCopy -Force
[AppDomain]::CurrentDomain.add_AssemblyResolve([ResolveEventHandler]{
    param($s, $e)
    if ($e.Name -like 'Supervertaler.PromptEditor,*') { return $editor }
    return $null
})

$fails = 0
function Check($ok, $what) {
    if ($ok) { Write-Host "PASS  $what" } else { Write-Host "FAIL  $what"; $script:fails++ }
}

$fakeCs = @'
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Supervertaler.PromptEditor.Send;

// A memoQ that does what the REA session saw memoQ do, on a clock that only
// moves when the sequencer sleeps.
public class FakeMemoQ : IMemoQWindows
{
    public long Now;
    public List<string> Log = new List<string>();
    public bool Running = true;
    public string Modal;
    public string Tab = "rpEdit";
    public HashSet<string> Selected = new HashSet<string>();

    // scenario
    public int StatusOpensAfterMs = 600;      // -1: never
    public string StatusOpensAs = "ChangeSegmentStatusForm";
    public int PreOpensAfterMs = 7000;        // big documents: 6-8 s
    public string PreOpensAs = "PreTranslateAndStatisticsNewForm";
    public int IgnorePresses;
    public string ButtonMissing;
    public bool UseMT = true;
    public bool? Fragments = false;
    public string TmCount = "TMs: 0, LiveDocs corpora: 0";
    // memoQ's saved Pre-translate choice for the project: what Pre-translate
    // opens with. memoQ's code saves it on Pre-translate's OK (REA), but live
    // the selector's OK kept it through Pre-translate's Cancel (21 December
    // 2026). SelectorOkKeeps picks the live behaviour; false is the code's.
    public string SavedTmCount = "TMs: 0, LiveDocs corpora: 0";
    public bool SelectorOkKeeps = true;
    public int SelectorOpensAfterMs = 400;     // -1: never
    public int DeselectLinks = 2;              // TMs and corpora
    public int DeselectWorksTimes = 99;        // then "Deselect all" is not found
    public bool DeselectIgnored;               // OK, but the count stays
    public bool DeselectLeavesTicked;          // pressed, but a check box stays ticked
    bool deselectPressed;
    public string FailSelect;
    public string UserClosesOn;
    public string CloseMemoQOn;
    public string CancelEvent;
    public CancellationTokenSource Cancel;
    public string StatusWarnings;
    public string Warnings;
    public bool PreNeverEnds;
    public int PreRunsMs = 20000;
    public string ForeignAfterPre;
    public int ProgressGapMs;                 // nothing shown between OK and Progress (1.7 s live)
    public bool NoProgress;                   // a Progress window that came and went unseen

    string pending; long pendingAt;
    long progressEndsAt = -1; bool progressSticks; string progressText; string afterProgress;

    void Event(string e)
    {
        Log.Add(e);
        if (e == CloseMemoQOn) { Running = false; Modal = null; }
        if (Cancel != null && e == CancelEvent) Cancel.Cancel();
    }

    void Update()
    {
        if (pending != null && Now >= pendingAt)
        {
            Modal = pending; pending = null;
            if (Modal == "PreTranslateAndStatisticsNewForm") { TmCount = SavedTmCount; Selected.Clear(); }
        }
        if (Modal == "ProgressForm" && progressEndsAt >= 0 && Now >= progressEndsAt && !progressSticks)
        {
            Modal = afterProgress; progressEndsAt = -1;
            Log.Add("progress-closed");
        }
    }

    void StartProgress(int runsMs, string warnings, string after)
    {
        if (NoProgress) { Modal = null; progressEndsAt = -1; Log.Add("progress-closed"); return; }
        if (ProgressGapMs > 0)
        {
            // memoQ's moment with nothing shown, then Progress.
            Modal = null; pending = "ProgressForm"; pendingAt = Now + ProgressGapMs;
            progressEndsAt = runsMs < 0 ? -1 : Now + ProgressGapMs + runsMs;
            progressSticks = warnings != null; progressText = warnings; afterProgress = after;
            return;
        }
        Modal = "ProgressForm";
        progressEndsAt = runsMs < 0 ? -1 : Now + runsMs;
        progressSticks = warnings != null;
        progressText = warnings;
        afterProgress = after;
    }

    public void LeaveProgressOpen(string text)
    {
        Modal = "ProgressForm"; progressEndsAt = Now; progressSticks = true; progressText = text;
    }

    public bool IsRunning() { return Running; }

    public long UnresponsiveUntilMs = -1;      // memoQ busy unwinding a dialogue
    public long UnresponsiveAfterCancelMs = -1;
    public bool Responsive() { Event("responsive?"); return Running && Now >= UnresponsiveUntilMs; }

    public string ModalDialogue()
    {
        if (!Running) return null;
        Update();
        if (Modal != null && Modal == Unanswered) return "";
        return Modal;
    }

    // memoQ 12.7's real captions (live test, 21 December 2026).
    public string ModalDialogueTitle()
    {
        if (Modal == null) return null;
        if (Modal == "ChangeSegmentStatusForm") return "Change segment status";
        if (Modal == "PreTranslateAndStatisticsNewForm") return "Pre-translate and statistics";
        if (Modal == "ProgressForm") return "Progress";
        if (Modal == "PreTranslateTMAndCorporaSelectorForm") return "Select TMs and LiveDocs corpora for pre-translation";
        return "Title of " + Modal;
    }

    // UI Automation got no answer about this window (the first live run).
    public string Unanswered;
    public string SelectedRibbonTab() { return Running ? Tab : null; }
    public bool SelectRibbonTab(string tab) { Event("tab:" + tab); Tab = tab; return true; }

    public bool PressRibbonButton(string group, string caption)
    {
        Event("press:" + group);
        if (!Running || group == ButtonMissing) return false;
        if (Tab != "rpPreparation") return false; // only the shown tab's buttons exist
        if (IgnorePresses > 0) { IgnorePresses--; return true; }
        // The live run of 21 December 2026: a press while memoQ was still
        // unwinding Pre-translate opened a dialogue nobody could identify.
        if (Now < UnresponsiveUntilMs) { pending = "LostDialogue"; pendingAt = Now + 500; Unanswered = "LostDialogue"; return true; }
        if (group == "rpgPreparationSegmentStatus")
        {
            if (caption != "Change Segment Status") return false;
            if (StatusOpensAfterMs >= 0) { pending = StatusOpensAs; pendingAt = Now + StatusOpensAfterMs; }
        }
        else if (group == "rpgPreparationTranslations")
        {
            if (caption != null) return false;
            if (PreOpensAfterMs >= 0) { pending = PreOpensAs; pendingAt = Now + PreOpensAfterMs; }
        }
        return true;
    }

    public bool SelectOption(string dialogue, string control)
    {
        Event("select:" + control);
        if (!Running) return false;
        Update();
        if (Modal != dialogue) return false;
        if (control == UserClosesOn) { Modal = null; return false; }
        if (control == FailSelect) return false;
        Selected.Add(control);
        return true;
    }

    public bool? IsOn(string dialogue, string control)
    {
        Event("ison:" + control);
        if (!Running || Modal != dialogue) return null;
        if (control == "cbUseMT") return UseMT;
        if (control == "cbFragmentSearch") return Fragments;
        return Selected.Contains(control);
    }

    public string ReadText(string dialogue, string control)
    {
        Event("read:" + control);
        if (!Running || Modal != dialogue) return null;
        if (control == "lbTMsAndCorporaCount") return TmCount;
        if (control == "rtbMain") return progressText;
        return null;
    }

    public bool Press(string dialogue, string control)
    {
        Log.Add("ok:" + dialogue + "/" + control);
        if (Cancel != null && "ok:" + dialogue + "/" + control == CancelEvent) Cancel.Cancel();
        if (!Running) return false;
        Update();
        if (Modal != dialogue) return false;
        if (dialogue == "ChangeSegmentStatusForm" && control == "bOK") StartProgress(3000, StatusWarnings, null);
        else if (dialogue == "PreTranslateAndStatisticsNewForm" && control == "btnOk")
        {
            SavedTmCount = TmCount; // memoQ saves the project's choice on OK
            StartProgress(PreNeverEnds ? -1 : PreRunsMs, Warnings, ForeignAfterPre);
        }
        else if (dialogue == "PreTranslateAndStatisticsNewForm" && control == "llSelectTMsAndCorpora")
        {
            if (SelectorOpensAfterMs >= 0) { pending = "PreTranslateTMAndCorporaSelectorForm"; pendingAt = Now + SelectorOpensAfterMs; }
        }
        else if (dialogue == "ProgressForm" && control == "bClose") { Modal = null; progressEndsAt = -1; }
        else if (control == "bCancel") { Modal = null; if (UnresponsiveAfterCancelMs >= 0) UnresponsiveUntilMs = Now + UnresponsiveAfterCancelMs; }
        if ("ok:" + dialogue + "/" + control == CloseMemoQOn) { Running = false; Modal = null; } // the press went through, then memoQ went
        return true;
    }

    public int PressNamed(string dialogue, string name, bool thenNoneTicked)
    {
        Event("named:" + name);
        if (name == "Deselect all" && thenNoneTicked != true) return 0; // the send must ask for the tick check
        if (!Running) return 0;
        Update();
        if (Modal != dialogue) return 0;
        if (name == "Deselect all")
        {
            if (DeselectWorksTimes <= 0) return 0;
            DeselectWorksTimes--;
            if (DeselectLeavesTicked) return -1;
            deselectPressed = true;
            return DeselectLinks;
        }
        if (name == "OK")
        {
            Modal = "PreTranslateAndStatisticsNewForm";
            if (deselectPressed && !DeselectIgnored) TmCount = "TMs: 0, LiveDocs corpora: 0";
            deselectPressed = false;
            if (SelectorOkKeeps) SavedTmCount = TmCount;
            return 1;
        }
        return 0;
    }

    public double[] ReadProgress(string dialogue, string control)
    {
        if (!Running || Modal != dialogue) return null;
        bool done = progressEndsAt >= 0 && Now >= progressEndsAt;
        return new double[] { done ? 100 : 40, 100 };
    }
}

public static class SendDriver
{
    public static int Begins, Ends;
    public static string EndedToken;
    public static bool BeginThrows;

    // Outcome, Message, Details, StatusesReset
    public static string[] Run(Assembly editor, FakeMemoQ fake, CancellationTokenSource cts)
    {
        Begins = 0; Ends = 0; EndedToken = null;
        Type t = editor.GetType("Supervertaler.PromptEditor.Send.SendToMemoQ", true);
        Func<string> begin = delegate
        {
            Begins++;
            if (BeginThrows) throw new InvalidOperationException("The memoQ plugin did not answer the start of the send.");
            return "tok";
        };
        Action<string> end = delegate (string token) { Ends++; EndedToken = token; fake.Log.Add("end-send"); };
        Action<string> say = delegate (string line) { fake.Log.Add("say:" + line); };
        Func<long> now = delegate { return fake.Now; };
        Action<int> sleep = delegate (int ms) { fake.Now += ms; };
        Action<string> log = delegate (string line) { fake.Log.Add("log:" + line); };
        object send = Activator.CreateInstance(t, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            new object[] { fake, begin, end, say, now, sleep, log }, null);
        if (cts == null) cts = new CancellationTokenSource();
        object result = t.GetMethod("Run", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Invoke(send, new object[] { cts.Token });
        Type rt = result.GetType();
        return new string[]
        {
            rt.GetField("Outcome").GetValue(result).ToString(),
            (string)rt.GetField("Message").GetValue(result),
            (string)rt.GetField("Details").GetValue(result),
            rt.GetField("StatusesReset").GetValue(result).ToString()
        };
    }
}

'@

# The test window for parts 3 and 4: memoQ's control kinds under memoQ-style
# names. Part 4 runs it in a process of its own, as memoQ is.
$dialogueCs = @'
using System;
using System.Threading;
using System.Windows.Forms;

// The test window: memoQ's control kinds under memoQ-style names.
public class OffScreenDialogue : Form
{
    public int OkClicks;
    public IntPtr Hwnd;
    public CheckBox Ticked, Unticked;
    public RadioButton RadioA, RadioB;

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return p;
        }
    }

    public OffScreenDialogue()
    {
        Name = "TestDialogueForm";
        Text = "Send to memoQ test window";
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new System.Drawing.Point(-32000, -32000);
        Size = new System.Drawing.Size(400, 300);
        var box = new GroupBox { Name = "gbScope", Left = 5, Top = 5, Width = 200, Height = 80 };
        RadioA = new RadioButton { Name = "rbAllDocuments", Text = "All", Left = 5, Top = 15, Checked = true };
        RadioB = new RadioButton { Name = "rbActiveDoc", Text = "Active document", Left = 5, Top = 40 };
        box.Controls.Add(RadioA); box.Controls.Add(RadioB);
        Ticked = new CheckBox { Name = "cbUseMT", Text = "Use MT", Left = 5, Top = 90, Checked = true };
        Unticked = new CheckBox { Name = "cbFragmentSearch", Text = "Fragments", Left = 5, Top = 115 };
        var label = new Label { Name = "lbTMsAndCorporaCount", Text = "TMs: 0, LiveDocs corpora: 0", Left = 5, Top = 140, Width = 250 };
        var rtb = new RichTextBox { Name = "rtbMain", Text = "Segment 12: tag missing.", Left = 5, Top = 165, Width = 250, Height = 40 };
        var bar = new ProgressBar { Name = "progressBarAll", Left = 5, Top = 210, Width = 200, Maximum = 100, Value = 100 };
        var ok = new Button { Name = "bOK", Text = "OK", Left = 250, Top = 230 };
        ok.Click += delegate { OkClicks++; };
        Controls.AddRange(new Control[] { box, Ticked, Unticked, label, rtb, bar, ok });
    }

    public static OffScreenDialogue ShowOnOwnThread()
    {
        OffScreenDialogue form = null;
        var ready = new ManualResetEventSlim(false);
        var thread = new Thread(delegate ()
        {
            form = new OffScreenDialogue();
            form.Shown += delegate { form.Hwnd = form.Handle; ready.Set(); };
            Application.Run(form);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        ready.Wait(10000);
        return form;
    }

    public void CloseFromAnyThread() { BeginInvoke(new Action(Close)); }
}
'@
Add-Type -ReferencedAssemblies @($RefCopy, 'System.Windows.Forms', 'System.Drawing') -TypeDefinition ($fakeCs + "`n" + ($dialogueCs -replace '(?m)^using [^;]+;\s*$', ''))

# memoQ's TM selector, as REA read it (MemoQ.Project 12.7): a WinForms form
# whose whole content is one ElementHost with a WPF control, where "Deselect
# all" is a Hyperlink (memoQ's LinkLabelEx) and OK a WPF Button with "_OK";
# and Pre-translate's "Select TMs and LiveDocs corpora..." is a WinForms
# LinkLabel. Off screen and never activated, like the window above.
$wpfRefs = @('System.Windows.Forms', 'System.Drawing', 'System.Xaml') + @('WindowsFormsIntegration', 'PresentationFramework', 'PresentationCore', 'WindowsBase' |
    ForEach-Object { [Reflection.Assembly]::LoadWithPartialName($_).Location })
Add-Type -ReferencedAssemblies $wpfRefs -TypeDefinition @'
using System;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Forms.Integration;

// memoQ's ribbon is one DevExpress window whose buttons are drawn; this
// stands in for a button: a window that counts the mouse messages it gets.
public class ClickCounter : Control
{
    public int Downs, Ups, X = -1, Y = -1;
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) Downs++; }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        Ups++; X = e.X; Y = e.Y;
    }
}

public class OffScreenSelector : Form
{
    public int TmDeselects, CorporaDeselects, OkClicks, LinkClicks;
    public IntPtr Hwnd;
    public bool LeaveTicked;
    public System.Windows.Controls.CheckBox Tm1, Tm2, Corpus1;
    public ClickCounter RibbonButton, OtherButton;

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x00000080; return p; }
    }

    public OffScreenSelector()
    {
        Name = "PreTranslateTMAndCorporaSelectorForm";
        Text = "Select TMs and LiveDocs corpora for pre-translation";
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new System.Drawing.Point(-32000, -32000);
        Size = new System.Drawing.Size(500, 300);

        // memoQ's: right-aligned in a wider label (TextAlign TopRight, 240 x 17).
        var link = new LinkLabel { Name = "llSelectTMsAndCorpora", Text = "Select TMs and LiveDocs corpora...", Left = 5, Top = 5,
            Width = 360, Height = 17, AutoSize = false, TextAlign = System.Drawing.ContentAlignment.TopRight };
        link.LinkClicked += delegate { LinkClicks++; };
        Controls.Add(link);

        var group = new Panel { Name = "rpgTest", AccessibleName = "rpgTest", Left = 5, Top = 245, Width = 300, Height = 40 };
        OtherButton = new ClickCounter { AccessibleName = "Other", Left = 0, Top = 0, Width = 100, Height = 40 };
        RibbonButton = new ClickCounter { AccessibleName = "Pre-translate", Left = 120, Top = 0, Width = 100, Height = 40 };
        group.Controls.Add(OtherButton);
        group.Controls.Add(RibbonButton);
        Controls.Add(group);

        Tm1 = new System.Windows.Controls.CheckBox { Content = "TEST-TM", IsChecked = true };
        Tm2 = new System.Windows.Controls.CheckBox { Content = "OTHER-TM", IsChecked = true };
        Corpus1 = new System.Windows.Controls.CheckBox { Content = "Corpus", IsChecked = true };
        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(LinkText("Select all", delegate { }));
        // memoQ's shape (live, 21 December 2026): a Hyperlink named " " holding
        // a TextBlock "Deselect all", which itself cannot be invoked.
        panel.Children.Add(MemoQLink("Deselect all", delegate { TmDeselects++; if (!LeaveTicked) { Tm1.IsChecked = false; Tm2.IsChecked = false; } }));
        panel.Children.Add(Tm1);
        panel.Children.Add(Tm2);
        panel.Children.Add(LinkText("Select all", delegate { }));
        panel.Children.Add(LinkText("Deselect all", delegate { CorporaDeselects++; Corpus1.IsChecked = false; }));
        panel.Children.Add(Corpus1);
        var ok = new System.Windows.Controls.Button { Content = "_OK" };
        ok.Click += delegate { OkClicks++; };
        panel.Children.Add(ok);
        Controls.Add(new ElementHost { Name = "elementHost", Left = 5, Top = 40, Width = 400, Height = 200, Child = panel });
    }

    static System.Windows.Controls.TextBlock MemoQLink(string text, System.Windows.RoutedEventHandler click)
    {
        var inner = new System.Windows.Controls.TextBlock { Text = text, Name = "lnkTextBlock" };
        var h = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.InlineUIContainer(inner));
        System.Windows.Automation.AutomationProperties.SetName(h, " ");
        h.Click += click;
        var t = new System.Windows.Controls.TextBlock();
        t.Inlines.Add(h);
        return t;
    }

    public void Retick() { BeginInvoke(new Action(delegate { Tm1.IsChecked = true; Tm2.IsChecked = true; Corpus1.IsChecked = true; })); }
    public void MoveFromAnyThread(int x, int y) { Invoke(new Action(delegate { Location = new System.Drawing.Point(x, y); })); }

    // Off-screen places for this window, one nearest each connected screen
    // (Windows gives a window the scale of the screen nearest it), each with
    // that screen's name. Never on any screen.
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [System.Runtime.InteropServices.DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    public static string[] PlacesNearEachScreen(int width, int height)
    {
        var screens = Screen.AllScreens;
        var places = new System.Collections.Generic.List<string>();
        foreach (var s in screens)
        {
            var b = s.Bounds;
            int cx = b.X + b.Width / 2 - width / 2, cy = b.Y + b.Height / 2 - height / 2;
            var tries = new[] {
                new System.Drawing.Point(b.Left - width - 2000, cy), new System.Drawing.Point(b.Right + 2000, cy),
                new System.Drawing.Point(cx, b.Top - height - 2000), new System.Drawing.Point(cx, b.Bottom + 2000) };
            foreach (var at in tries)
            {
                var r = new System.Drawing.Rectangle(at, new System.Drawing.Size(width, height));
                var onOne = false;
                foreach (var o in screens) if (o.Bounds.IntersectsWith(r)) onOne = true;
                if (onOne || Screen.FromRectangle(r).DeviceName != s.DeviceName) continue;
                places.Add(at.X + "," + at.Y + "," + s.DeviceName.TrimStart('\\', '.') + (s.Primary ? ", the main screen" : ""));
                break;
            }
        }
        return places.ToArray();
    }

    /// <summary>The scale of the screen this window is nearest, as that screen has it.</summary>
    public int Scale()
    {
        var before = SetThreadDpiAwarenessContext(new IntPtr(-4)); // per monitor: the screen's own scale
        try
        {
            uint x, y;
            return GetDpiForMonitor(MonitorFromWindow(Hwnd, 2), 0, out x, out y) == 0 ? (int)(x * 100 / 96) : 0;
        }
        finally { if (before != IntPtr.Zero) SetThreadDpiAwarenessContext(before); }
    }

    static System.Windows.Controls.TextBlock LinkText(string text, System.Windows.RoutedEventHandler click)
    {
        var h = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text));
        h.Click += click;
        var t = new System.Windows.Controls.TextBlock();
        t.Inlines.Add(h);
        return t;
    }

    public static OffScreenSelector ShowOnOwnThread()
    {
        OffScreenSelector form = null;
        var ready = new ManualResetEventSlim(false);
        var thread = new Thread(delegate ()
        {
            form = new OffScreenSelector();
            form.Shown += delegate { form.Hwnd = form.Handle; ready.Set(); };
            Application.Run(form);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        ready.Wait(15000);
        return form;
    }

    public void CloseFromAnyThread() { BeginInvoke(new Action(Close)); }
}
'@

$S = [Reflection.BindingFlags]'Static,NonPublic,Public'
$I = [Reflection.BindingFlags]'Instance,NonPublic,Public'
$checksT = $editor.GetType('Supervertaler.PromptEditor.Send.SendChecks', $true)
$factsT = $editor.GetType('Supervertaler.PromptEditor.Send.SendChecks+Facts', $true)

# ---- 1. SendChecks ------------------------------------------------------------
Write-Host '--- 1. checks before memoQ is touched'
$guid = '5746af75-7e66-432b-8662-3b8631548f5a'
$prefsGood = '<Preferences><PreTransMT>true</PreTransMT><PreTransFragments>false</PreTransFragments>' +
    '<PreTransLockPretranslated>false</PreTransLockPretranslated><PreTransSegmentsToConfirm>0</PreTransSegmentsToConfirm></Preferences>'
function ProjectXml($plugins) {
    $p = ($plugins | ForEach-Object { "<MTPluginLanguagePair><PluginId>$_</PluginId><TargetLangCode>nl</TargetLangCode></MTPluginLanguagePair>" }) -join ''
    return "<ProjectPreferencesStore><Preferences><Item><Key><guid>$guid</guid></Key><Value><ProjectPreferences>" +
        "<PreTransSelectedMTPlugins><Plugins>$p</Plugins></PreTransSelectedMTPlugins></ProjectPreferences></Value></Item></Preferences></ProjectPreferencesStore>"
}
function Problems($prefs, $project, $projectGuid = "{$($guid.ToUpper())}", $current = $true, $bridge = $true, $staged = 5) {
    $f = [Activator]::CreateInstance($factsT, $true)
    $factsT.GetField('PreferencesXml').SetValue($f, $prefs)
    $factsT.GetField('ProjectPreferencesXml').SetValue($f, $project)
    $factsT.GetField('ProjectGuid').SetValue($f, $projectGuid)
    $factsT.GetField('ProjectIsCurrent').SetValue($f, $current)
    $factsT.GetField('BridgeMode').SetValue($f, $bridge)
    $factsT.GetField('Staged').SetValue($f, $staged)
    return @($checksT.GetMethod('Problems', $S).Invoke($null, @($f)))
}
function Has($list, $text) { return [bool]($list | Where-Object { $_ -like "*$text*" }) }

$p = Problems $prefsGood (ProjectXml @('Supervertaler'))
Check ($p.Count -eq 0) "all in order: may send (GUID in braces and capitals still matches) [$($p -join ' | ')]"
$p = Problems $prefsGood (ProjectXml @('Supervertaler')) -bridge $false
Check ((Has $p 'switched off') -and $p.Count -eq 1) 'bridge mode off: refused'
$p = Problems $prefsGood (ProjectXml @('Supervertaler')) -staged 0
Check (Has $p 'Nothing is staged') 'nothing staged: refused'
$p = Problems $prefsGood (ProjectXml @('Supervertaler')) -current $false
Check (Has $p 'which project is open') 'project from an earlier memoQ session: refused'
$p = Problems $prefsGood (ProjectXml @('Supervertaler')) -projectGuid $null
Check (Has $p 'which project is open') 'project unknown: refused'
$p = Problems $null (ProjectXml @('Supervertaler'))
Check (Has $p 'could not be read') 'Preferences.xml unreadable: refused'
$p = Problems '<Preferences><broken' (ProjectXml @('Supervertaler'))
Check (Has $p 'could not be read') 'Preferences.xml malformed: refused'
foreach ($case in @(
    @('PreTransMT', 'false', 'Use machine translation'),
    @('PreTransLockPretranslated', 'true', 'lock'),
    @('PreTransSegmentsToConfirm', '2', 'confirm rows'),
    @('PreTransFragments', 'true', 'fragment'))) {
    $bad = $prefsGood -replace "<$($case[0])>[^<]*<", "<$($case[0])>$($case[1])<"
    Check (Has (Problems $bad (ProjectXml @('Supervertaler'))) $case[2]) "$($case[0]) = $($case[1]): refused"
    $missing = $prefsGood -replace "<$($case[0])>[^<]*</$($case[0])>", ''
    Check ((Problems $missing (ProjectXml @('Supervertaler'))).Count -gt 0) "$($case[0]) missing from the file: refused"
}
$p = Problems $prefsGood (ProjectXml @('Supervertaler', 'DeepL'))
Check (Has $p 'Another MT service') 'another MT engine selected too: refused, and named'
$p = Problems $prefsGood (ProjectXml @('DeepL'))
Check ((Has $p 'not selected') -and (Has $p 'Another MT service')) 'Supervertaler not selected: refused'
$p = Problems $prefsGood (ProjectXml @())
Check (Has $p 'not selected') 'no MT engine selected: refused'
$p = Problems $prefsGood ((ProjectXml @('Supervertaler')) -replace $guid, '11111111-2222-3333-4444-555555555555')
Check (Has $p 'no saved Pre-translate choices') 'no saved choices for this project: refused'
$p = Problems $prefsGood $null
Check (Has $p 'could not be read') 'Preferences-project.xml unreadable: refused'

$none = $checksT.GetMethod('NoTmsOrCorpora', $S)
Check ($none.Invoke($null, @('TMs: 0, LiveDocs corpora: 0'))) 'TM count "TMs: 0, LiveDocs corpora: 0" is none'
Check (-not $none.Invoke($null, @('TMs: 1, LiveDocs corpora: 0'))) 'a TM selected is not none'
Check (-not $none.Invoke($null, @('TMs: 0, LiveDocs corpora: 10'))) 'a corpus selected is not none'
Check (-not $none.Invoke($null, @(''))) 'an empty count is not none'
Check (-not $none.Invoke($null, @('TMs: -'))) 'a count without numbers is not none'
# Live run of 21 December 2026: "All" (memoQ's default for a project with TMs)
# was taken for none, because only the digits were read.
foreach ($c in @('TMs: All, LiveDocs corpora: 0', 'TMs: All, LiveDocs corpora: All', 'TMs: 0, LiveDocs corpora: All',
                 'TMs: 3, LiveDocs corpora: 0', 'TMs: 00, LiveDocs corpora: 0', 'TMs: 0', 'LiveDocs corpora: 0',
                 'TM-ek: 0, LiveDocs korpuszok: 0', 'TMs: 0, LiveDocs corpora: 0 (all)', 'TMs: 0; LiveDocs corpora: 0', $null)) {
    Check (-not $none.Invoke($null, @($c))) "TM count `"$c`" is not none (only the exact 0/0 text is)"
}
Check ($none.Invoke($null, @(' TMs:  0 ,  LiveDocs corpora: 0 '))) 'extra spaces around the exact 0/0 text are still none'

# ---- 2. the sequencer ---------------------------------------------------------
Write-Host '--- 2. the send, against a fake memoQ'
function Send($setup, $cts = $null) {
    $fake = New-Object FakeMemoQ
    if ($setup) { & $setup $fake }
    $r = [SendDriver]::Run($editor, $fake, $cts)
    return [pscustomobject]@{ Outcome = $r[0]; Message = $r[1]; Details = $r[2]; Reset = $r[3] -eq 'True'; Fake = $fake;
        Log = @($fake.Log); Begins = [SendDriver]::Begins; Ends = [SendDriver]::Ends; Token = [SendDriver]::EndedToken }
}
function Count($log, $entry) { return @($log | Where-Object { $_ -eq $entry }).Count }
function NoDash($text) { return -not ($text -match [char]0x2014) }
function Ended($r, $what) { Check ($r.Ends -eq $r.Begins -and ($r.Begins -eq 0 -or $r.Token -eq 'tok')) "$what - the plugin's send window is closed again" }

$r = Send $null
Check ($r.Outcome -eq 'Done') "happy path: Done ($($r.Message))"
$ops = @($r.Log | Where-Object { $_ -like 'ok:*' -or $_ -like 'select:*' -or $_ -like 'press:*' })
$expected = @('press:rpgPreparationTranslations', 'select:rbActiveDoc', 'ok:PreTranslateAndStatisticsNewForm/bCancel',
    'press:rpgPreparationSegmentStatus', 'select:rbActiveDoc', 'select:rbAllRows', 'select:rbNewNotStarted',
    'ok:ChangeSegmentStatusForm/bOK', 'press:rpgPreparationTranslations', 'select:rbActiveDoc',
    'ok:PreTranslateAndStatisticsNewForm/btnOk')
Check (($ops -join ',') -eq ($expected -join ',')) "happy path: Pre-translate checked and cancelled first, then the reset, then Pre-translate checked again and confirmed ($($ops -join ','))"
Check ($r.Message -notlike '*no TMs*') 'happy path: nothing deselected, so nothing said about TMs'
$iBegin = [array]::IndexOf($r.Log, 'tab:rpPreparation')
Check ($r.Begins -eq 1 -and $r.Ends -eq 1) 'happy path: send window opened once and closed once'
Check ($r.Fake.Tab -eq 'rpPreparation' -and (@($r.Log | Where-Object { $_ -like 'tab:*' -and $_ -ne 'tab:rpPreparation' }).Count -eq 0)) 'happy path: the ribbon stays on Preparation (no tab read or restored: 6 to 8 s live)'
$says = @($r.Log | Where-Object { $_ -like 'say:Step *' })
Check (($says -join '|') -eq "say:Step 1 of 5: checking memoQ's Pre-translate settings...|say:Step 2 of 5: opening Change segment status...|say:Step 3 of 5: resetting every row to Not started...|say:Step 4 of 5: opening Pre-translate...|say:Step 5 of 5: memoQ is pre-translating...") "happy path: the notice shows each of the five steps in turn ($($says -join ' | '))"
Check ($r.Reset -and (NoDash $r.Message)) 'happy path: reports the reset; no em dash in the message'
Check ((@($r.Log | Where-Object { $_ -like 'log:*' }).Count -ge 8) -and ($r.Log -contains 'log:OK pressed in Pre-translate') -and (@($r.Log | Where-Object { $_ -like 'log:finished: Done*' }).Count -eq 1)) 'happy path: every step is logged, ending with the outcome'
Check ($r.Fake.Now -lt 60000) "happy path: took $([int]($r.Fake.Now/1000)) s of memoQ's time with a 7 s Pre-translate dialogue"

# The timing run of 21 December 2026: memoQ showed nothing for 1.7 s between
# Pre-translate's OK and its Progress window, the send took that for the end and
# closed the plugin's send window, and memoQ's MT requests then got errors.
function EndAfterProgress($r) {
    $closes = @(); for ($i = 0; $i -lt $r.Log.Count; $i++) { if ($r.Log[$i] -eq 'progress-closed') { $closes += $i } }
    $end = [array]::IndexOf($r.Log, 'end-send')
    return ($closes.Count -eq 2 -and $end -gt $closes[1])
}
$r = Send { param($f) $f.ProgressGapMs = 1700 }
Check ($r.Outcome -eq 'Done' -and (EndAfterProgress $r)) "a 1.7 s gap before Progress: the send window stays open until Pre-translate's Progress has closed ($($r.Outcome): $($r.Message))"
Check (@($r.Log | Where-Object { $_ -eq "log:memoQ's Progress window is up" }).Count -eq 2) 'both Progress windows are waited for, the reset and Pre-translate'
$r = Send { param($f) $f.ProgressGapMs = 1700; $f.PreRunsMs = 600000 }
Check ($r.Outcome -eq 'Done' -and (EndAfterProgress $r) -and $r.Fake.Now -ge 600000) "a 10-minute Pre-translate after the gap: still waited for to the end ($([int]($r.Fake.Now/1000)) s)"
$r = Send { param($f) $f.ProgressGapMs = 1700; $f.Warnings = 'There was an error while performing machine translation on one or more segments.' }
Check ($r.Outcome -eq 'DoneWithWarnings' -and $r.Details -like '*machine translation*' -and [array]::IndexOf($r.Log, 'ok:ProgressForm/bClose') -lt [array]::IndexOf($r.Log, 'end-send')) 'warnings after the gap: reported as warnings, Progress closed, and only then the send window'
$r = Send { param($f) $f.NoProgress = $true }
Check ($r.Outcome -eq 'Done' -and @($r.Log | Where-Object { $_ -like 'log:memoQ showed no Progress window for 15 s*' }).Count -eq 2) 'no Progress window seen at all: finished only after 15 quiet seconds, and logged'
Ended $r 'no Progress window'

$r = Send { param($f) $f.Warnings = 'Segment 12: no staged translation matched its tags.' }
Check ($r.Outcome -eq 'DoneWithWarnings' -and $r.Details -like '*Segment 12*') "memoQ's warnings: read from its Progress window and shown"
Check ((Count $r.Log 'ok:ProgressForm/bClose') -eq 1 -and $r.Fake.Modal -eq $null) "memoQ's warnings: its Progress window closed afterwards"
Ended $r "memoQ's warnings"

$r = Send { param($f) $f.StatusOpensAfterMs = -1 }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*did not open*') 'dialogue never appears: stopped'
Check ((Count $r.Log 'press:rpgPreparationSegmentStatus') -eq 2) 'dialogue never appears: pressed once more, and no more'
Check ($r.Message -like '*Nothing was changed*' -and -not $r.Reset) 'dialogue never appears: says nothing was changed'
Ended $r 'dialogue never appears'

$r = Send { param($f) $f.IgnorePresses = 1 }
Check ($r.Outcome -eq 'Done' -and (Count $r.Log 'press:rpgPreparationTranslations') -eq 3) 'a first press that comes to nothing: pressed again, then Done'

$r = Send { param($f) $f.PreOpensAfterMs = 12000 }
Check ($r.Outcome -eq 'Done' -and (Count $r.Log 'press:rpgPreparationTranslations') -eq 2) 'a 12 s Pre-translate dialogue: waited for, pressed once for each of its two openings'

# Live run of 21 December 2026: Pre-translate's posted Cancel, then the
# ribbon press 14 ms later, while memoQ was still unwinding the dialogue.
$r = Send { param($f) $f.UnresponsiveAfterCancelMs = 1500 }
$logA = @($r.Log | Where-Object { $_ -notlike 'log:*' }); $iPress = [Array]::IndexOf($logA, 'press:rpgPreparationSegmentStatus')
Check ($r.Outcome -eq 'Done' -and $iPress -gt 1 -and $logA[$iPress - 2] -eq 'responsive?' -and $logA[$iPress - 1] -eq 'tab:rpPreparation') "memoQ busy for 1.5 s after Cancel: waited until it answered, then pressed, then Done ($($r.Outcome); $(($logA[[Math]::Max(0,$iPress-4)..$iPress]) -join ","))"
$r = Send { param($f) $f.UnresponsiveAfterCancelMs = 60000 }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*did not respond*' -and -not $r.Reset -and (Count $r.Log 'press:rpgPreparationSegmentStatus') -eq 0) "memoQ never answers after Cancel: stopped before pressing anything more, no status changed ($($r.Message))"
Ended $r 'memoQ never answers'

$r = Send { param($f) $f.Unanswered = 'ChangeSegmentStatusForm' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*could not tell which window*' -and $r.Message -like '*"Change segment status"*' -and $r.Message -notlike '*another window*') 'memoQ does not answer which window it shows (first live run): says so, not "another window"'
Check ((Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0 -and $r.Fake.Modal -eq 'ChangeSegmentStatusForm') 'and presses nothing, leaving the dialogue open'
Ended $r 'memoQ does not answer'

$r = Send { param($f) $f.StatusOpensAs = 'SomeOtherForm' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*another window*' -and $r.Message -like '*Title of SomeOtherForm*') 'wrong dialogue: stopped, and named by its title'
Check ($r.Fake.Modal -eq 'SomeOtherForm' -and (Count $r.Log 'ok:SomeOtherForm/bOK') -eq 0) 'wrong dialogue: left open, nothing pressed in it'
Ended $r 'wrong dialogue'

$r = Send { param($f) $f.PreOpensAs = 'SomeOtherForm' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*Nothing was changed*' -and -not $r.Reset -and (Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0) 'another window instead of Pre-translate: stopped before any reset, nothing changed'
Ended $r 'another window instead of Pre-translate'

$r = Send { param($f) $f.CloseMemoQOn = 'ok:ChangeSegmentStatusForm/bOK' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*memoQ closed*' -and $r.Reset) 'memoQ closed mid-send: stopped, statuses reported reset'
Ended $r 'memoQ closed mid-send'

$r = Send { param($f) $f.CloseMemoQOn = 'ok:PreTranslateAndStatisticsNewForm/btnOk' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*memoQ closed*' -and $r.Message -like '*Pre-translate was started*') 'memoQ closed during Pre-translate: stopped, says Pre-translate was started'
Ended $r 'memoQ closed during Pre-translate'

$r = Send { param($f) $f.CloseMemoQOn = 'press:rpgPreparationSegmentStatus' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*memoQ closed*' -and $r.Message -like '*Nothing was changed*') 'memoQ closed before the reset: nothing changed'

$r = Send { param($f) $f.UserClosesOn = 'rbAllRows' }
Check ($r.Outcome -eq 'Cancelled' -and $r.Message -like '*closed before*' -and $r.Message -like '*Nothing was changed*') 'translator cancels the status dialogue in memoQ: Cancelled, nothing changed'
Check ((Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0) 'translator cancels: OK never pressed'
Ended $r 'translator cancels in memoQ'

$r = Send { param($f) $f.UserClosesOn = 'rbActiveDoc'; $f.Selected.Add('x') | Out-Null; $f.StatusOpensAs = 'ChangeSegmentStatusForm' }
Check ($r.Outcome -eq 'Cancelled') 'translator cancels at the first option: Cancelled'

$cts = New-Object Threading.CancellationTokenSource
$r = Send { param($f) $f.Cancel = $cts; $f.CancelEvent = 'ok:ChangeSegmentStatusForm/bOK' } $cts
Check ($r.Outcome -eq 'Cancelled' -and $r.Message -like '*already reset*') "window closed during the send: Cancelled, says the statuses were reset ($($r.Outcome): $($r.Message))"
Check ((Count $r.Log 'ok:PreTranslateAndStatisticsNewForm/btnOk') -eq 0) 'window closed during the send: Pre-translate never confirmed'
Ended $r 'window closed during the send'
$cts = New-Object Threading.CancellationTokenSource
$r = Send { param($f) $f.Cancel = $cts; $f.CancelEvent = 'ok:PreTranslateAndStatisticsNewForm/btnOk' } $cts
Check ($r.Outcome -eq 'Cancelled' -and $r.Message -like '*Pre-translate was started*') "cancelled as Pre-translate's OK goes in: says Pre-translate was started ($($r.Message))"

# A real job (21 December 2026): 12 TMs selected in Pre-translate.
$noTms = '*Pre-translate now has no TMs or LiveDocs corpora selected for this project*'
$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 3' }
Check ($r.Outcome -eq 'Done') "12 TMs and 3 corpora selected: deselected, then Done ($($r.Message))"
$ops = @($r.Log | Where-Object { $_ -like 'ok:*' -or $_ -like 'named:*' })
Check (($ops -join ',') -eq 'ok:PreTranslateAndStatisticsNewForm/llSelectTMsAndCorpora,named:Deselect all,named:OK,ok:PreTranslateAndStatisticsNewForm/bCancel,ok:ChangeSegmentStatusForm/bOK,ok:PreTranslateAndStatisticsNewForm/btnOk') "deselected before the reset; the second look finds them still deselected, as seen live ($($ops -join ','))"
Check ((Count $r.Log 'named:Deselect all') -eq 1) 'one "Deselect all" press per opening that needs it, however many TMs (it presses both links at once)'
Check ($r.Message -like $noTms -and (NoDash $r.Message)) 'and the message says memoQ now remembers no TMs for the project'
Check ($r.Fake.SavedTmCount -eq 'TMs: 0, LiveDocs corpora: 0') '(the fake memoQ kept the choice, as memoQ did live)'
Ended $r 'TMs deselected'

# memoQ's code as read (the choice saved only on Pre-translate's OK): the
# second look finds the TMs back, and deselects them again.
$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 3'; $f.SelectorOkKeeps = $false }
$ops = @($r.Log | Where-Object { $_ -like 'ok:*' -or $_ -like 'named:*' })
Check ($r.Outcome -eq 'Done' -and ($ops -join ',') -eq 'ok:PreTranslateAndStatisticsNewForm/llSelectTMsAndCorpora,named:Deselect all,named:OK,ok:PreTranslateAndStatisticsNewForm/bCancel,ok:ChangeSegmentStatusForm/bOK,ok:PreTranslateAndStatisticsNewForm/llSelectTMsAndCorpora,named:Deselect all,named:OK,ok:PreTranslateAndStatisticsNewForm/btnOk') "if Cancel keeps nothing: deselected again just before OK, then Done ($($ops -join ','))"
Check ($r.Message -like $noTms -and $r.Fake.SavedTmCount -eq 'TMs: 0, LiveDocs corpora: 0') 'and the message says so, and the project has no TMs after the OK'
Ended $r 'TMs deselected twice'

# "All" is not none: memoQ's default for a project with TMs (the live run
# of 21 December 2026 accepted it and would have pre-translated with them).
foreach ($c in @('TMs: All, LiveDocs corpora: 0', 'TMs: All, LiveDocs corpora: All', 'TMs: 3, LiveDocs corpora: 0', 'TMs: ?')) {
    $r = Send { param($f) $f.SavedTmCount = $c }
    $ops = @($r.Log | Where-Object { $_ -like 'ok:*' -or $_ -like 'named:*' })
    Check ($r.Outcome -eq 'Done' -and ($ops -join ',').StartsWith('ok:PreTranslateAndStatisticsNewForm/llSelectTMsAndCorpora,named:Deselect all,named:OK,ok:PreTranslateAndStatisticsNewForm/bCancel,ok:ChangeSegmentStatusForm/bOK')) "Pre-translate shows `"$c`": deselected before the reset ($($ops -join ','))"
    Check ($r.Fake.SavedTmCount -eq 'TMs: 0, LiveDocs corpora: 0') "  and the project ends with no TMs (`"$c`")"
}
$r = Send { param($f) $f.SavedTmCount = 'TMs: All, LiveDocs corpora: 0'; $f.DeselectIgnored = $true }
Check ($r.Outcome -eq 'Stopped' -and -not $r.Reset -and $r.Message -like '*still shows*TMs: All*' -and (Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0 -and (Count $r.Log 'ok:PreTranslateAndStatisticsNewForm/btnOk') -eq 0) '"TMs: All" still shown after deselecting: stopped before any reset'
$r = Send { param($f) $f.SavedTmCount = 'TM-ek: 0, LiveDocs korpuszok: 0'; $f.DeselectIgnored = $true }
Check ($r.Outcome -eq 'Stopped' -and -not $r.Reset -and (Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0) 'a count in another language: never taken for none, stopped before any reset'

# The live finding: a stop after the first look, before any reset, has
# already changed the project's TM choice, so "nothing was changed" is wrong.
$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 0'; $f.StatusOpensAfterMs = -1 }
Check ($r.Outcome -eq 'Stopped' -and -not $r.Reset -and $r.Message -like '*No row was changed*' -and $r.Message -like $noTms -and $r.Message -notlike '*Nothing was changed*' -and (NoDash $r.Message)) "stopped after deselecting, before the reset: no row changed, and the TMs are now deselected ($($r.Message))"
Ended $r 'stopped after deselecting'

$cts = New-Object Threading.CancellationTokenSource
$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 0'; $f.Cancel = $cts; $f.CancelEvent = 'ok:PreTranslateAndStatisticsNewForm/bCancel' } $cts
Check ($r.Outcome -eq 'Cancelled' -and -not $r.Reset -and $r.Message -like '*No row was changed*' -and $r.Message -like $noTms) "cancelled after deselecting: says no row changed and the TMs are deselected ($($r.Message))"
Ended $r 'cancelled after deselecting'

$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 0'; $f.DeselectLinks = 0 }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*Deselect all*' -and $r.Message -like '*Nothing was changed*' -and -not $r.Reset) 'Deselect all not found: stopped before any reset, nothing changed'
Check ((Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0 -and $r.Fake.Modal -eq 'PreTranslateTMAndCorporaSelectorForm') 'and the TM selection is left open, no status touched'
Ended $r 'Deselect all not found'

$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 0'; $f.DeselectLeavesTicked = $true }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*stayed ticked*' -and $r.Message -like '*Nothing was changed*' -and -not $r.Reset) "Deselect all pressed but a box stays ticked: stopped before OK and any reset ($($r.Message))"
Check ((Count $r.Log 'named:OK') -eq 0 -and $r.Fake.Modal -eq 'PreTranslateTMAndCorporaSelectorForm') 'and OK is not pressed: the TM selection is left open'
Ended $r 'a box stays ticked'

$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 0'; $f.SelectorOpensAfterMs = -1 }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*did not open*' -and $r.Message -like '*Nothing was changed*' -and (Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0) 'the TM selection never opens: stopped before any reset'
Check ($r.Fake.Modal -eq 'PreTranslateAndStatisticsNewForm') 'and Pre-translate is left open'

$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 0'; $f.DeselectIgnored = $true }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*still shows*TMs: 12*' -and $r.Message -like '*No row was changed*' -and $r.Message -like '*may now have a different choice of TMs*' -and $r.Message -notlike $noTms -and (Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0) 'TMs still selected after the selector''s OK: stopped before any reset, says what memoQ shows and that the TM choice may have changed'
Check ($r.Fake.Modal -eq 'PreTranslateAndStatisticsNewForm' -and (Count $r.Log 'ok:PreTranslateAndStatisticsNewForm/btnOk') -eq 0) 'and Pre-translate is left open, OK not pressed'

$r = Send { param($f) $f.SavedTmCount = 'TMs: 12, LiveDocs corpora: 0'; $f.DeselectWorksTimes = 1; $f.SelectorOkKeeps = $false }
Check ($r.Outcome -eq 'Stopped' -and $r.Reset -and $r.Message -like '*already reset to Not started*' -and $r.Message -like '*keeps its text*' -and $r.Message -like '*nothing was pre-translated*' -and $r.Message -like $noTms) 'second deselect fails after the reset: stopped, and says exactly what state the rows and TMs are in'
Check ((Count $r.Log 'ok:PreTranslateAndStatisticsNewForm/btnOk') -eq 0 -and $r.Fake.SavedTmCount -eq 'TMs: 12, LiveDocs corpora: 0') 'and Pre-translate was never confirmed, so the project keeps its TMs'

$r = Send { param($f) $f.Fragments = $null }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*fragment*' -and $r.Message -like '*Nothing was changed*' -and (Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0) 'fragment assembly unreadable: stopped before any reset'
$r = Send { param($f) $f.Fragments = $true }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*fragment*' -and -not $r.Reset) 'fragment assembly ticked: stopped before any reset'
$r = Send { param($f) $f.UseMT = $false }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*machine translation*' -and -not $r.Reset -and $r.Fake.Modal -eq 'PreTranslateAndStatisticsNewForm') "MT unticked in Pre-translate: stopped before any reset, Pre-translate left open"

$r = Send { param($f) $f.FailSelect = 'rbNewNotStarted' }
Check ($r.Outcome -eq 'Stopped' -and (Count $r.Log 'ok:ChangeSegmentStatusForm/bOK') -eq 0 -and $r.Fake.Modal -eq 'ChangeSegmentStatusForm') 'new status not settable: stopped, OK not pressed, dialogue left open'
Ended $r 'new status not settable'

$r = Send { param($f) $f.LeaveProgressOpen('From yesterday') }
Check ($r.Outcome -eq 'Done' -and @($r.Log | Where-Object { $_ -like 'ok:*' })[0] -eq 'ok:ProgressForm/bClose') 'a Progress window left from earlier: closed first, then Done'

$r = Send { param($f) $f.Modal = 'OptionsForm' }
Check ($r.Outcome -eq 'Stopped' -and $r.Begins -eq 0 -and $r.Message -like '*Close it*') 'memoQ already shows a dialogue: stopped before anything, send never begun'

$r = Send { param($f) $f.Running = $false }
Check ($r.Outcome -eq 'Stopped' -and $r.Begins -eq 0 -and $r.Message -like '*not running*') 'memoQ not running: stopped before anything'

[SendDriver]::BeginThrows = $true
$r = Send $null
[SendDriver]::BeginThrows = $false
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*did not answer*' -and @($r.Log | Where-Object { $_ -like 'press:*' }).Count -eq 0) 'the plugin refuses the start: stopped, memoQ untouched'

$r = Send { param($f) $f.PreNeverEnds = $true }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*did not finish*' -and $r.Message -like '*may still be running*') 'Pre-translate that never ends: stopped after the limit, says it may still be running'
Check ($r.Fake.Now -ge 25 * 60 * 1000) "Pre-translate that never ends: waited the full 25 minutes of memoQ's time"
Ended $r 'Pre-translate that never ends'

$r = Send { param($f) $f.ForeignAfterPre = 'MessageBoxForm' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*another window*' -and $r.Fake.Modal -eq 'MessageBoxForm') "a message from memoQ after Pre-translate: stopped, left for the translator"

# Live run of 21 December 2026: a nameless window hid memoQ's Progress window,
# and an unrecognised window was stopped for after a minute. A Pre-translate of
# 1,900 rows whose Progress is not recognised must be waited for, not ended.
$r = Send { param($f) $f.Unanswered = 'ProgressForm'; $f.PreRunsMs = 10 * 60 * 1000 }
Check ($r.Outcome -eq 'Done' -and $r.Fake.Now -ge 10 * 60 * 1000) "Progress not recognised for 10 minutes: waited until it closed, then Done ($($r.Outcome), $([int]($r.Fake.Now / 1000)) s)"
Check (@($r.Log | Where-Object { $_ -like 'log:*does not recognise*' }).Count -ge 1) 'and the log says it waited for a window it does not recognise'
Ended $r 'Progress not recognised'

$r = Send { param($f) $f.Unanswered = 'ProgressForm'; $f.PreNeverEnds = $true }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*did not finish*' -and $r.Fake.Now -ge 25 * 60 * 1000) 'an unrecognised window that never closes: waited the full 25 minutes, then stopped'
Ended $r 'unrecognised window never closes'

$r = Send { param($f) $f.ForeignAfterPre = '#32770' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*another window*' -and $r.Fake.Now -lt 5 * 60 * 1000) "a Windows message box during Pre-translate: stopped at once, left for the translator ($([int]($r.Fake.Now / 1000)) s)"

$r = Send { param($f) $f.ButtonMissing = 'rpgPreparationSegmentStatus' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*interface language*') 'status button not found (another interface language): stopped, says why'

$r = Send { param($f) $f.StatusWarnings = 'Locked rows were skipped.' }
Check ($r.Outcome -eq 'Stopped' -and $r.Message -like '*Locked rows*' -and (Count $r.Log 'ok:PreTranslateAndStatisticsNewForm/btnOk') -eq 0) 'memoQ warns during the reset: stopped before Pre-translate'

# ---- 3. the real UI Automation code, against an off-screen window -----------
Write-Host '--- 3. UI Automation against an off-screen test window'
$uiaT = $editor.GetType('Supervertaler.PromptEditor.Send.UiaMemoQWindows', $true)
$uia = [Activator]::CreateInstance($uiaT, $true)
Check (-not $uiaT.GetMethod('IsRunning').Invoke($uia, @()) -and $uiaT.GetMethod('ModalDialogue').Invoke($uia, @()) -eq $null) 'no memoQ: not running, no dialogue'
$same = $uiaT.GetMethod('SameCaption', $S)
Check ($same.Invoke($null, @('Change &Segment Status', 'change segment status'))) 'captions compare without & and case'

$form = [OffScreenDialogue]::ShowOnOwnThread()
try {
    $h = $form.Hwnd
    function Call($name, $a) { return $uiaT.GetMethod($name, $S).Invoke($null, $a) }
    Check ((Call 'IsOnIn' @($h, 'cbUseMT')) -eq $true) 'a ticked check box reads as on'
    Check ((Call 'IsOnIn' @($h, 'cbFragmentSearch')) -eq $false) 'an unticked check box reads as off'
    Check ((Call 'IsOnIn' @($h, 'rbActiveDoc')) -eq $false) 'an unselected radio button reads as off'
    Check ((Call 'IsOnIn' @($h, 'noSuchControl')) -eq $null) 'a missing control reads as unknown'
    Check ((Call 'SelectOptionIn' @($h, 'rbActiveDoc')) -and $form.RadioB.Checked -and -not $form.RadioA.Checked) 'selecting a radio button selects it, and reads it back'
    Check (-not (Call 'SelectOptionIn' @($h, 'noSuchControl'))) 'selecting a missing control fails'
    Check (Call 'SelectOptionIn' @($h, 'cbUseMT')) 'an option already on is accepted'
    $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    Check (($log3 -like '*cbUseMT is already on: nothing to do*').Count -ge 1 -and ($log3 -like '*click cbUseMT*').Count -eq 0) '...and nothing is clicked for it (the normal case in memoQ: its defaults are already right)'
    Check (($log3 -like '*rbActiveDoc ticked by a posted click*').Count -ge 1 -and ($log3 -like '*click rbActiveDoc: helper*').Count -eq 0) 'an option that is off is ticked by a posted click (no helper, nothing waits on memoQ)'
    Check (($log3 -like '*Windows: checked state of cbUseMT = True*').Count -ge 1 -and ($log3 -like '*Windows: checked state of cbFragmentSearch = False*').Count -ge 1) 'option states are read through Windows (MSAA on the control), not UI Automation'
    Check ((Call 'ControlName' @($h)) -eq 'TestDialogueForm') "the dialogue is named through Windows (WM_GETCONTROLNAME on the form)"
    Check (($log3 -like '*rbActiveDoc is window *').Count -ge 1) "controls are found by their own window's name, with no search of the dialogue"
    Check (($log3 -like '*searching the dialogue*' | Where-Object { $_ -notlike '*noSuch*' }).Count -eq 0) 'no tree search was needed for any control that exists'
    Check ((Call 'ReadTextIn' @($h, 'lbTMsAndCorporaCount')) -eq 'TMs: 0, LiveDocs corpora: 0') 'a label is read'
    Check ((Call 'ReadTextIn' @($h, 'rtbMain')) -like '*Segment 12*') 'a rich text box is read'
    $pr = Call 'ReadProgressIn' @($h, 'progressBarAll')
    Check ($pr -ne $null -and $pr[0] -eq 100 -and $pr[1] -eq 100) "a progress bar is read ($($pr -join '/'))"
    $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    Check (($log3 -like '*Windows: text of lbTMsAndCorporaCount = TMs: 0*').Count -ge 1 -and ($log3 -like '*Windows: position of progressBarAll = 100*').Count -ge 1 -and ($log3 -like '*Windows: maximum of progressBarAll = 100*').Count -ge 1) 'text and progress are read through Windows'
    Check (@($log3 | Where-Object { $_ -like '*UI Automation:*' -and $_ -notlike '*noSuch*' }).Count -eq 0) 'no UI Automation call at all for controls that have a window of their own'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $null = Call 'IsOnIn' @($h, 'cbUseMT'); $null = Call 'ReadTextIn' @($h, 'lbTMsAndCorporaCount')
    Check ($sw.ElapsedMilliseconds -lt 1000) "a lookup and a read take $($sw.ElapsedMilliseconds) ms together (UI Automation: 3 s each, live)"
    Check (Call 'PressIn' @($h, 'bOK')) 'a button is pressed'
    $deadline = [DateTime]::Now.AddSeconds(5)
    while ($form.OkClicks -lt 1 -and [DateTime]::Now -lt $deadline) { Start-Sleep -Milliseconds 50 }
    Check ($form.OkClicks -eq 1) 'and the button saw exactly one click'
    $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    Check (($log3 -like '*bOK pressed by a posted click*').Count -ge 1) 'the button was pressed by a posted click'
    Check (-not (Call 'PressIn' @($h, 'noSuchButton'))) 'pressing a missing button fails'
    Check ($form.Location.X -le -30000) 'the test window stayed off screen'

    # The notice during a send: topmost by its style, never taking the focus. Built, never shown.
    $nt = $editor.GetType('Supervertaler.PromptEditor.Send.SendStatusWindow', $true)
    $notice = [Activator]::CreateInstance($nt, $true)
    try {
        $cp = $nt.GetProperty('CreateParams', $I).GetValue($notice)
        $swa = $nt.GetProperty('ShowWithoutActivation', $I).GetValue($notice)
        Check ((($cp.ExStyle -band 0x08000008) -eq 0x08000008) -and $swa) 'the notice is topmost and never activated (WS_EX_TOPMOST, WS_EX_NOACTIVATE in its style)'
        $texts = @($notice.Controls[0].Controls | ForEach-Object { $_.Text }) -join ' '
        Check ($texts -like "*please don't click in memoQ*" -and (NoDash $texts)) "the notice says not to click, with no em dash ($texts)"
        $nt.GetMethod('SetStep', $I).Invoke($notice, @('Step 2 of 4: resetting every row to Not started...'))
        Check ($notice.Controls[0].Controls[1].Text -like 'Step 2 of 4*') 'the notice shows the step it is given'
        Check (-not $notice.IsHandleCreated) 'and no window was made for it in this test'
    }
    finally { $notice.Dispose() }
}
finally {
    $form.CloseFromAnyThread()
}

$sel = [OffScreenSelector]::ShowOnOwnThread()
try {
    $h = $sel.Hwnd
    function Call($name, $a) { return $uiaT.GetMethod($name, $S).Invoke($null, $a) }
    function WaitFor($cond) { $d = [DateTime]::Now.AddSeconds(5); while (-not (& $cond) -and [DateTime]::Now -lt $d) { Start-Sleep -Milliseconds 50 } }
    Check ((Call 'ControlName' @($h)) -eq 'PreTranslateTMAndCorporaSelectorForm') 'the TM selection is named through Windows'
    Check ((Call 'PressNamedIn' @($h, 'Deselect all', $true)) -eq 2) 'both WPF "Deselect all" links are found and pressed (memoQ''s TextBlock in a Hyperlink, by its parent), and every box then reads unticked'
    WaitFor { $sel.TmDeselects -ge 1 -and $sel.CorporaDeselects -ge 1 }
    Check ($sel.TmDeselects -eq 1 -and $sel.CorporaDeselects -eq 1) "each exactly once: TMs and corpora (TMs $($sel.TmDeselects), corpora $($sel.CorporaDeselects))"
    $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    $boxes = @($log3 | Where-Object { $_ -like '*press every "Deselect all": helper *: check boxes: *' }) | Select-Object -Last 1
    Check ($boxes -like '*check boxes: 3, ticked: 0*') "the helper read the three check boxes back, none ticked ($boxes)"
    $sel.LeaveTicked = $true
    $sel.Retick()
    Start-Sleep -Milliseconds 300
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Check ((Call 'PressNamedIn' @($h, 'Deselect all', $true)) -eq -1) "when a box stays ticked after Deselect all, the press says so (-1), after $($sw.ElapsedMilliseconds) ms"
    $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    Check (@($log3 | Where-Object { $_ -like '*helper *: still ticked 2 of 3*' }).Count -ge 1) 'and the log names how many stayed ticked'
    $sel.LeaveTicked = $false
    Check ((Call 'PressNamedIn' @($h, 'OK', $false)) -eq 1) 'the WPF "_OK" button is found by its name OK and pressed'
    WaitFor { $sel.OkClicks -ge 1 }
    Check ($sel.OkClicks -eq 1) 'and saw exactly one click'
    Check ((Call 'PressNamedIn' @($h, 'Nothing like this', $false)) -eq 0) 'a name that is not there presses nothing'
    # Live run of 21 December 2026: a search of memoQ's whole selector from the
    # editor got no answer in 20 s. The press now runs in a helper that walks
    # from the WPF window alone, and says how far it got.
    $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    Check (@($log3 | Where-Object { $_ -like '*press every "Deselect all": helper *: root HwndWrapper*' }).Count -ge 1) 'the WPF press runs in a helper process, from the WPF window (HwndWrapper), not the whole form'
    $walked = @($log3 | Where-Object { $_ -like '*press every "Deselect all": helper *: walked * elements, depth *named "Deselect all"*' }) | Select-Object -Last 1
    Check ($walked -and $walked -notlike '*limit reached*') "and logs how many elements it walked, how deep, and what it found, within its limits ($walked)"
    Check (@($log3 | Where-Object { $_ -like '*UI Automation: press every*' }).Count -eq 0) 'and no WPF press runs on the editor''s own threads any more'
    # Live, 21 December 2026: an Invoke that opens a dialogue never returns
    # while it is open, and memoQ then answers no UI Automation. So the link and
    # the ribbon get posted mouse messages, at the link's own rectangle (memoQ's
    # is right-aligned), converted to the window's own pixels.
    #
    # Live, 21 December 2026: with a screen at 100% beside the main one at 125%
    # (and the laptop at 250%), the link's rectangle and the label's came back
    # in different coordinates, the click was computed outside the label and
    # refused. So both clicks are tried with the window off screen nearest
    # EACH connected screen, since a window takes the scale of the screen
    # nearest it. With one screen connected, mixed scales cannot be tested here.
    $places = @([OffScreenSelector]::PlacesNearEachScreen($sel.Width, $sel.Height))
    Check ($places.Count -eq [Windows.Forms.Screen]::AllScreens.Count) "an off-screen place nearest each connected screen ($($places.Count) of $([Windows.Forms.Screen]::AllScreens.Count))"
    if ($places.Count -lt 2) { Write-Host '      (one screen connected: a screen at another scale is not tested in this run)' }
    $offScreen = $true
    foreach ($place in $places) {
        $x, $y, $screen = $place -split ',', 3
        $sel.MoveFromAnyThread([int]$x, [int]$y)
        $r = New-Object Drawing.Rectangle($sel.Location, $sel.Size)
        foreach ($o in [Windows.Forms.Screen]::AllScreens) { if ($o.Bounds.IntersectsWith($r)) { $offScreen = $false } }
        $sel.LinkClicks = 0; $sel.RibbonButton.Downs = 0; $sel.RibbonButton.Ups = 0; $sel.OtherButton.Downs = 0
        $screen = "$(($screen -split ',')[0]) at $($sel.Scale())%$(if ($screen -like '*main screen*') { ', the main screen' })"
        Write-Host "      window off screen nearest $screen"

        Check (Call 'PressIn' @($h, 'llSelectTMsAndCorpora')) "a WinForms LinkLabel (Pre-translate's TM link) is clicked by posted mouse messages (nearest $screen)"
        WaitFor { $sel.LinkClicks -ge 1 }
        Check ($sel.LinkClicks -eq 1) "and its link saw exactly one click, although it is right-aligned ($($sel.LinkClicks))"
        $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
        $at = @($log3 | Where-Object { $_ -like '*press click llSelectTMsAndCorpora: helper *: click at *' }) | Select-Object -Last 1
        Check ($at -ne $null) "the helper logs where it clicked ($at)"
        $share = @($log3 | Where-Object { $_ -like '*press click llSelectTMsAndCorpora: helper *: link at *of the label*' }) | Select-Object -Last 1
        Check ($share -ne $null) "and where the link is in the label ($share)"

        Check (Call 'PressRibbonIn' @($h, 'rpgTest', 'Pre-translate')) "a ribbon button is clicked by posted mouse messages, not Invoke (nearest $screen)"
        WaitFor { $sel.RibbonButton.Ups -ge 1 }
        $rb = $sel.RibbonButton
        Check ($rb.Downs -eq 1 -and $rb.Ups -eq 1 -and $sel.OtherButton.Downs -eq 0) "exactly one down and up, on that button only (down $($rb.Downs), up $($rb.Ups), other $($sel.OtherButton.Downs))"
        Check ([Math]::Abs($rb.X - $rb.Width / 2) -le 2 -and [Math]::Abs($rb.Y - $rb.Height / 2) -le 2) "at its middle in its own pixels, whatever this screen's scale ($($rb.X),$($rb.Y) in $($rb.Width)x$($rb.Height))"
    }
    Check (-not (Call 'PressRibbonIn' @($h, 'rpgTest', 'No such button'))) 'a ribbon button that is not there is not clicked'
    $log3 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    $where = @($log3 | Where-Object { $_ -like '*ribbon rpgTest / Pre-translate: helper *: click at *scale*' }) | Select-Object -Last 1
    Check ($where -ne $null) "and the log says where, in which window, at which scale ($where)"

    Check $offScreen 'the selector test window stayed off every screen'
}
finally {
    $sel.CloseFromAnyThread()
}

# ---- 3b. which window is memoQ's dialogue ---------------------------------
# Live run of 21 December 2026: a nameless WinForms window owned by memoQ's
# main window, above the Progress window, was taken for the dialogue. The
# choice now prefers a named form, then a message box, then a form with a title
# bar, and passes over (and logs) anything else.
Write-Host '--- 3b. the dialogue among memoQ''s windows'
Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
using System;
using System.Threading;
using System.Windows.Forms;

public class OffScreenOwnedSet
{
    public Form Main, Progress, Popup, Titled;
    public IntPtr MainH, ProgressH, PopupH, TitledH;

    static Form Make(string name, bool caption)
    {
        var f = new NoActivateForm { Name = name, Text = caption ? name : "", ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new System.Drawing.Point(-32000, -32000),
            Size = new System.Drawing.Size(300, 120) };
        if (!caption) f.FormBorderStyle = FormBorderStyle.None;
        return f;
    }

    class NoActivateForm : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x00000080; return p; }
        }
    }

    public static OffScreenOwnedSet Start()
    {
        var set = new OffScreenOwnedSet();
        var ready = new ManualResetEventSlim(false);
        var thread = new Thread(delegate ()
        {
            set.Main = Make("MainForm", true);
            set.Main.Shown += delegate
            {
                set.MainH = set.Main.Handle;
                set.Progress = Make("ProgressForm", true);
                set.Progress.Show(set.Main);
                set.ProgressH = set.Progress.Handle;
                // Shown last, so it is above Progress, like the live one.
                set.Popup = Make("", false);
                set.Popup.Show(set.Main);
                set.PopupH = set.Popup.Handle;
                ready.Set();
            };
            Application.Run(set.Main);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        ready.Wait(15000);
        return set;
    }

    public void Do(Action a) { Main.Invoke(a); }
    public void HideProgress() { Do(delegate { Progress.Hide(); }); }
    public void AddTitled() { Do(delegate { Titled = Make("", true); Titled.Show(Main); TitledH = Titled.Handle; }); }
    public void Close() { Main.BeginInvoke(new Action(Main.Close)); }
}
'@
$set = [OffScreenOwnedSet]::Start()
try {
    function Choose {
        $names = [System.Collections.Generic.Dictionary[IntPtr,string]]::new()
        $seen = [System.Collections.Generic.HashSet[IntPtr]]::new()
        $a = [object[]]::new(4)
        $a[0] = $set.MainH; $a[1] = [int]$PID; $a[2] = $names; $a[3] = $seen
        return $uiaT.GetMethod('ChooseModal', $S).Invoke($null, $a)
    }
    Check ((Choose) -eq $set.ProgressH) 'with a nameless popup above it, memoQ''s Progress window is still chosen, by its name'
    $log4 = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
    $passed = @($log4 | Where-Object { $_ -like "*passed over a window without a name or title bar: $($set.PopupH.ToInt64().ToString('X')) *" }) | Select-Object -Last 1
    Check ($passed -like '*class WindowsForms10.Window*owner main*at *size*style*ex*') "and the popup is logged once with what it is ($passed)"
    $set.HideProgress()
    Check ((Choose) -eq [IntPtr]::Zero) 'the nameless popup alone is never taken for a dialogue'
    $set.AddTitled()
    Check ((Choose) -eq $set.TitledH) 'a form with a title bar but no name is taken (as an unknown window: the send then waits for it)'
}
finally { $set.Close() }

# ---- 4. a press that stays pending, in another process --------------------
# memoQ's ribbon click does not return while the dialogue it opened is open.
# The live test of 21 December 2026 stalled there: the press was pending on a
# thread of the send's own process, and UI Automation answered nothing else
# from that process (as the REA session had seen). Presses now go through a
# helper process, which the send ends as soon as the press has had its effect.
#
# What this part can and cannot show: the test window runs in a process of its
# own and its OK click stays busy for 25 s in a message loop (no window, no
# focus). A WinForms button pressed this way does not answer UI Automation from
# ANY process until its click returns (measured: 20 s with no answer); memoQ's
# DevExpress ribbon, by the REA session's live test, does answer a fresh process.
# So this checks the helper's handling - pressed, still pending, ended, and UI
# Automation answering again afterwards - not memoQ's ribbon itself.
Write-Host '--- 4. a pending press does not stall the send'
$events = Join-Path $env:SV_TEST_DATA 'busy-events.txt'
$hostOut = Join-Path $env:SV_TEST_DATA 'busy-host.txt'
$hostPs1 = Join-Path $env:SV_TEST_DATA 'busy-host.ps1'
Remove-Item $events, $hostOut -ErrorAction SilentlyContinue
$hostScript = @"
`$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
$dialogueCs
'@
`$form = New-Object OffScreenDialogue
`$form.add_Shown({ [Console]::Out.WriteLine('HWND ' + `$form.Handle.ToInt64()); [Console]::Out.Flush() })
`$form.Controls['bOK'].add_Click({
    Add-Content -Path '$events' -Value 'click'
    `$sw = [Diagnostics.Stopwatch]::StartNew()
    while (`$sw.ElapsedMilliseconds -lt 8000) { [Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 10 }
    Add-Content -Path '$events' -Value 'click returned'
})
`$quit = New-Object Windows.Forms.Timer
`$quit.Interval = 90000
`$quit.add_Tick({ `$form.Close() })
`$quit.Start()
[Windows.Forms.Application]::Run(`$form)
"@
Set-Content -Path $hostPs1 -Value $hostScript -Encoding UTF8
$busy = Start-Process powershell -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $hostPs1 `
    -RedirectStandardOutput $hostOut -WindowStyle Hidden -PassThru
try {
    $line = $null
    $deadline = [DateTime]::Now.AddSeconds(30)
    while (-not $line -and [DateTime]::Now -lt $deadline) {
        $line = Get-Content $hostOut -ErrorAction SilentlyContinue | Where-Object { $_ -like 'HWND *' } | Select-Object -First 1
        Start-Sleep -Milliseconds 200
    }
    Check ($line -ne $null) 'the busy test window started in its own process'
    $bh = [IntPtr][long]($line -replace 'HWND ', '')
    function Call($name, $a) { return $uiaT.GetMethod($name, $S).Invoke($null, $a) }
    function Clicks { return @(Get-Content $events -ErrorAction SilentlyContinue | Where-Object { $_ -eq 'click' }).Count }
    function WaitReturned($n) {
        $deadline = [DateTime]::Now.AddSeconds(30)
        while (@(Get-Content $events -ErrorAction SilentlyContinue | Where-Object { $_ -eq 'click returned' }).Count -lt $n -and [DateTime]::Now -lt $deadline) { Start-Sleep -Milliseconds 250 }
    }

    # A posted click: nothing waits on the busy click, and no second press follows.
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Check (Call 'PressIn' @($bh, 'bOK')) 'the busy button is pressed by a posted click'
    Check ($sw.ElapsedMilliseconds -lt 4500) "and the press came back in $($sw.ElapsedMilliseconds) ms although the click stays busy for 8 s"
    Start-Sleep -Milliseconds 300
    Check ((Clicks) -eq 1 -and -not ((Get-Content $events) -contains 'click returned')) 'its click is still busy, and it was clicked exactly once (no helper press after it)'
    WaitReturned 1

    # The helper (memoQ's ribbon is pressed this way): pressed, pending, ended.
    Check (Call 'PressThroughHelperIn' @($bh, 'bOK')) 'the busy button is pressed through the helper'
    # The click crosses into another process and is written to a file: under
    # load that took longer than a fixed 300 ms once. It stays busy 8 s, so
    # waiting up to 5 s for it still sees it busy.
    $deadline = [DateTime]::Now.AddSeconds(5)
    while ((Clicks) -lt 2 -and [DateTime]::Now -lt $deadline) { Start-Sleep -Milliseconds 100 }
    Check ((Clicks) -eq 2 -and @(Get-Content $events | Where-Object { $_ -eq 'click returned' }).Count -eq 1) 'and its click is still busy'
    WaitReturned 2
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $on = Call 'IsOnIn' @($bh, 'cbUseMT')
    Check ($on -eq $true -and $sw.ElapsedMilliseconds -lt 5000) "once the click has returned, the state is read at once ($($sw.ElapsedMilliseconds) ms)"
}
finally {
    if (-not $busy.HasExited) { $busy.Kill() }
}
$log = Get-Content (Join-Path $env:SV_TEST_DATA 'editor.log') -ErrorAction SilentlyContinue
# Normally the helper is still inside its Invoke after 1.5 s and is ended
# with the press pending. Under load it once ended by itself first; either way
# the press reached the window and nothing waited on it, which is what matters.
$ended = @($log | Where-Object { $_ -like '*helper for test press bOK ended (its press was still pending)*' -or $_ -like '*helper for test press bOK finished by itself, exit code 0*' }) | Select-Object -Last 1
Check ($ended -ne $null) "the log says how the helper ended: with its press pending, or by itself once pressed ($ended)"
Check (@($log | Where-Object { $_ -like '*Windows: checked state of cbUseMT = True*' }).Count -ge 1) "every read is in the harness's own editor.log, not the real one"

Write-Host ''
Write-Host "SEND TO MEMOQ TEST COMPLETE - $fails failure(s)"
if ($fails -gt 0) { exit 1 }
