using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Supervertaler.PromptEditor.Send
{
    /// <summary>
    /// <see cref="IMemoQWindows"/> through Windows' COM UI Automation
    /// (UIAutomationCore), the only route that sees memoQ's DevExpress ribbon:
    /// .NET's managed System.Windows.Automation sees it as one empty pane
    /// (REA, 20 December 2026). The few COM interfaces needed are declared below
    /// rather than taken from a generated interop assembly, so nothing extra
    /// ships and the build needs no Windows SDK tool.
    ///
    /// <para>Three rules from the REA session's live tests:</para>
    /// <list type="bullet">
    /// <item>A ribbon press does not return while the dialogue it opened is
    /// open, so it runs on a thread of its own and is never waited for.</item>
    /// <item>memoQ's modal window is found from Windows' window list, not by a
    /// UI Automation search of the whole tree.</item>
    /// <item>Controls inside a dialogue are looked up by automation ID, not by
    /// walking the tree (a full walk of Pre-translate's dialogue hung).</item>
    /// </list>
    /// <para>Every UI Automation call also runs on its own thread with a time
    /// limit: a memoQ that stops answering makes a step fail, never the
    /// companion window hang.</para>
    /// </summary>
    internal sealed class UiaMemoQWindows : IMemoQWindows, IDisposable
    {
        private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(20);

        /// <summary>
        /// The helper process holding a press (see <see cref="PressMain"/>), or
        /// null. Measured offline 20 December 2026 (tools\send-to-memoq-test.ps1):
        /// while a press is pending - and memoQ's ribbon press stays pending for
        /// as long as the dialogue it opened is open - every other UI Automation
        /// call from this process gets no answer. Ending the process that holds
        /// the press releases them; the press itself has already happened. That
        /// is the sequence the REA session used live. Only the send's thread uses
        /// this field.
        /// </summary>
        private Process _presser;
        private string _presserWhat;

        // The automation ID of the last modal window read, so that polling a
        // window already known asks UI Automation nothing.
        private IntPtr _knownWindow;
        private string _knownId;

        public void Dispose() => EndPress("the send ended");

        // ---- the memoQ process and its windows (plain Win32) ----------------

        private IntPtr _main;
        private int _pid;

        public bool IsRunning()
        {
            // Once found, the main window is kept for as long as it exists.
            // MainWindowHandle is the first visible window nothing owns, and
            // a dialogue memoQ opened without an owner (live run, 21
            // December 2026: Change segment status after a posted Cancel)
            // is one too: taken for the main window, it hid itself.
            var found = FindMain(out var pid, _pid, _main);
            if (found == IntPtr.Zero) return false;
            _main = found;
            _pid = pid;
            return true;
        }

        /// <summary>
        /// memoQ's main window, when exactly one memoQ with a window runs:
        /// <paramref name="known"/> while it still exists in that process, else
        /// the window nothing owns above MainWindowHandle, which during a modal
        /// dialogue can be the dialogue itself. Zero when none, or several.
        /// </summary>
        internal static IntPtr FindMain(out int pid, int knownPid = 0, IntPtr known = default(IntPtr))
        {
            pid = 0;
            Process[] all;
            try { all = Process.GetProcessesByName("MemoQ"); }
            catch (Exception) { return IntPtr.Zero; }
            try
            {
                var withWindow = new List<Process>();
                foreach (var p in all)
                {
                    try { if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero) withWindow.Add(p); }
                    catch (Exception) { }
                }
                if (withWindow.Count != 1) return IntPtr.Zero;
                pid = withWindow[0].Id;
                if (known != IntPtr.Zero && knownPid == pid && IsWindow(known)) return known;

                var h = withWindow[0].MainWindowHandle;
                while (true)
                {
                    var owner = GetWindow(h, GW_OWNER);
                    if (owner == IntPtr.Zero) break;
                    h = owner;
                }
                return IsWindow(h) ? h : IntPtr.Zero;
            }
            finally
            {
                foreach (var p in all) p.Dispose();
            }
        }

        /// <summary>
        /// Brings memoQ's main window to the front, restored if minimised.
        /// Windows allows it only to the process the user is working in, so
        /// call it straight after the user has answered one of this window's
        /// dialogues. False when memoQ was not found or Windows refused.
        /// </summary>
        internal static bool BringMemoQForward()
        {
            var main = FindMain(out _);
            if (main == IntPtr.Zero) return false;
            if (IsIconic(main)) ShowWindow(main, SW_RESTORE);
            return SetForegroundWindow(main);
        }

        /// <summary>The class of a standard Windows dialogue, such as a message box.</summary>
        internal const string MessageBoxClass = "#32770";

        // Per spell of memoQ's main window being disabled: the names asked so
        // far (a window's name does not change), and the windows passed over
        // and already logged. Both are emptied when the main window is enabled.
        private readonly Dictionary<IntPtr, string> _names = new Dictionary<IntPtr, string>();
        private readonly HashSet<IntPtr> _skipped = new HashSet<IntPtr>();
        private bool _loggedNone;

        /// <summary>The modal window while memoQ's main window is disabled; see <see cref="ChooseModal"/>.</summary>
        private IntPtr ModalHandle()
        {
            if (!IsRunning() || IsWindowEnabled(_main)) return IntPtr.Zero;
            return ChooseModal(_main, _pid, _names, _skipped);
        }

        /// <summary>
        /// The dialogue among the visible, enabled windows of process
        /// <paramref name="pid"/> other than <paramref name="main"/>: those owned
        /// by the main window first, then those on its thread with no such owner
        /// (ShowDialog() without an owner takes the thread's active window, and
        /// with memoQ not in front there is none). Among them, in that order:
        /// a WinForms form with a name (memoQ's dialogues all have one:
        /// ProgressForm, PreTranslateAndStatisticsNewForm...); else a standard
        /// Windows dialogue (a message box); else a WinForms window with a title
        /// bar. Anything else (a popup, a tooltip: live, 21 December 2026, a
        /// nameless WinForms window owned by the main window was taken for the
        /// dialogue and hid memoQ's Progress window) is passed over, and logged
        /// once with what it is.
        /// </summary>
        internal static IntPtr ChooseModal(IntPtr main, int pid, Dictionary<IntPtr, string> names, HashSet<IntPtr> skipped)
        {
            var mainThread = GetWindowThreadProcessId(main, out _);
            var owned = new List<IntPtr>();
            var unowned = new List<IntPtr>();
            EnumWindows((h, _) =>
            {
                if (h == main || !IsWindowVisible(h) || !IsWindowEnabled(h)) return true;
                var thread = GetWindowThreadProcessId(h, out var p);
                if (p != pid) return true;
                if (OwnedBy(h, main)) owned.Add(h);
                else if (thread == mainThread) unowned.Add(h);
                return true;
            }, IntPtr.Zero);
            owned.AddRange(unowned);

            IntPtr box = IntPtr.Zero, titled = IntPtr.Zero;
            foreach (var h in owned)
            {
                var cls = ClassName(h);
                if (cls == MessageBoxClass) { if (box == IntPtr.Zero) box = h; continue; }
                if (!cls.StartsWith("WindowsForms10.Window", StringComparison.OrdinalIgnoreCase)) { Skip(h, main, skipped, "not a form"); continue; }
                if (!names.TryGetValue(h, out var name))
                {
                    name = ControlName(h);
                    if (name != null) names[h] = name; // no answer: asked again next time
                }
                if (!string.IsNullOrEmpty(name))
                {
                    if (!OwnedBy(h, main) && skipped.Add(h)) SendLog.Write("a dialogue not owned by memoQ's main window: " + Describe(h, main));
                    return h;
                }
                if (titled == IntPtr.Zero && (GetWindowLong(h, GWL_STYLE) & WS_CAPTION) == WS_CAPTION) titled = h;
                else Skip(h, main, skipped, "a window without a name or title bar");
            }
            return box != IntPtr.Zero ? box : titled;
        }

        private static void Skip(IntPtr h, IntPtr main, HashSet<IntPtr> skipped, string why)
        {
            if (skipped.Add(h)) SendLog.Write("passed over " + why + ": " + Describe(h, main));
        }

        /// <summary>Whether <paramref name="main"/> owns <paramref name="h"/>, directly or through another window.</summary>
        private static bool OwnedBy(IntPtr h, IntPtr main)
        {
            for (var owner = GetWindow(h, GW_OWNER); owner != IntPtr.Zero; owner = GetWindow(owner, GW_OWNER))
                if (owner == main) return true;
            return false;
        }

        /// <summary>What a window is, for editor.log: handle, title, class, state, owner, thread, place and styles.</summary>
        internal static string Describe(IntPtr h, IntPtr main)
        {
            var thread = GetWindowThreadProcessId(h, out _);
            var owner = GetWindow(h, GW_OWNER);
            GetWindowRect(h, out var r);
            return h.ToInt64().ToString("X") + " " + WindowTitle(h) + " class " + ClassName(h)
                   + (IsWindowVisible(h) ? ", visible" : ", hidden")
                   + (IsWindowEnabled(h) ? ", enabled" : ", disabled")
                   + ", owner " + (owner == IntPtr.Zero ? "none" : owner == main ? "main" : owner.ToInt64().ToString("X"))
                   + (thread == GetWindowThreadProcessId(main, out _) ? ", main thread" : ", thread " + thread)
                   + ", at " + r.Left + "," + r.Top + " size " + (r.Right - r.Left) + "x" + (r.Bottom - r.Top)
                   + ", style " + GetWindowLong(h, GWL_STYLE).ToString("X8") + ", ex " + GetWindowLong(h, GWL_EXSTYLE).ToString("X8");
        }


        /// <summary>
        /// When memoQ's main window is disabled and no dialogue is found, every
        /// visible window of memoQ's, once per such spell, for editor.log.
        /// </summary>
        private void LogVisibleWindows()
        {
            if (_loggedNone) return;
            _loggedNone = true;
            var lines = new List<string>();
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var pid);
                if (pid == _pid && h != _main && IsWindowVisible(h) && lines.Count < 20) lines.Add(Describe(h, _main));
                return true;
            }, IntPtr.Zero);
            SendLog.Write("memoQ's main window is disabled and no dialogue was found; its visible windows: "
                          + (lines.Count == 0 ? "none" : string.Join("; ", lines)));
        }

        public bool Responsive()
        {
            if (!IsRunning()) return false;
            return SendMessageTimeout(_main, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 2000, out _) != IntPtr.Zero;
        }

        public string ModalDialogue()
        {
            if (!IsRunning() || IsWindowEnabled(_main)) { _loggedNone = false; _names.Clear(); _skipped.Clear(); return null; }
            var h = ModalHandle();
            if (h == IntPtr.Zero) { LogVisibleWindows(); return ""; }
            _loggedNone = false;
            if (h == _knownWindow && IsWindow(h)) return _knownId;

            // A new window: whatever a pending press opened has appeared.
            EndPress("a new window is up (" + WindowTitle(h) + ")");
            if (ClassName(h) == MessageBoxClass)
            {
                // A standard Windows dialogue (a message box): never one of the send's.
                _knownWindow = h;
                _knownId = MessageBoxClass;
                SendLog.Write("memoQ shows a message box: " + Describe(h, _main));
                return _knownId;
            }
            // The form's own name, through Windows (milliseconds); UI Automation
            // (3 s a question in the third live run) only when that fails.
            string id;
            if (!_names.TryGetValue(h, out id)) id = ControlName(h);
            SendLog.Write("name of " + WindowTitle(h) + " through Windows: " + (id ?? "no answer"));
            if (string.IsNullOrEmpty(id))
                id = Call("automation id of " + WindowTitle(h), uia => Text(uia.ElementFromHandle(h), AutomationIdProperty));
            if (id == null) return "";
            _knownWindow = h;
            _knownId = id;
            SendLog.Write("memoQ shows " + (id.Length == 0 ? "a window without an id" : id) + " (" + WindowTitle(h) + ")");
            return id;
        }

        private static string WindowTitle(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            return "\"" + sb + "\"";
        }

        public string ModalDialogueTitle()
        {
            var h = ModalHandle();
            if (h == IntPtr.Zero) return null;
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        // ---- the ribbon -------------------------------------------------------

        /// <summary>
        /// Remembers the tab; the helper that presses the next ribbon button
        /// shows it first, if it is not shown already. Asking UI Automation here
        /// cost 3 to 4 s a question in the third live run.
        /// </summary>
        public bool SelectRibbonTab(string tab)
        {
            _tab = tab;
            return true;
        }

        private string _tab;

        public bool PressRibbonButton(string group, string caption)
        {
            if (!IsRunning()) return false;
            EndPress("pressing again");
            return StartPress("ribbon " + group + " / " + (caption ?? "(first button)"),
                new[] { "ribbon", _main.ToInt64().ToString(), group, caption ?? "-", _tab ?? "-" }) != null;
        }

        internal static bool SameCaption(string a, string b) =>
            string.Equals((a ?? "").Replace("&", "").Trim(), (b ?? "").Replace("&", "").Trim(), StringComparison.OrdinalIgnoreCase);

        // ---- controls inside memoQ's dialogue, by automation ID --------------

        public bool SelectOption(string dialogue, string control)
        {
            EndPress("setting " + control);
            var h = Dialogue(dialogue);
            return h != IntPtr.Zero && SelectOptionIn(h, control);
        }

        public bool? IsOn(string dialogue, string control)
        {
            EndPress("reading " + control);
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? null : IsOnIn(h, control);
        }

        public string ReadText(string dialogue, string control)
        {
            EndPress("reading " + control);
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? null : ReadTextIn(h, control);
        }

        public bool Press(string dialogue, string control)
        {
            EndPress("pressing " + control);
            var h = Dialogue(dialogue);
            if (h == IntPtr.Zero) return false;
            var own = ControlHandle(h, control);
            if (own != IntPtr.Zero && IsButton(own)) return PostClick(h, own, control);
            if (own != IntPtr.Zero && IsLinkLabel(own)) return ClickLinkIn(own, control);
            return StartPress(dialogue + " / " + control, ClickArgs(h, control)) != null;
        }

        /// <summary>
        /// A WinForms LinkLabel (Pre-translate's "Select TMs and LiveDocs
        /// corpora..."), clicked by mouse messages posted to its own window: the
        /// helper reads where the link is and posts them. Never UI Automation's
        /// Invoke: an Invoke that opens a dialogue does not return while the
        /// dialogue is open, and meanwhile memoQ answers no UI Automation at all
        /// (live, 21 December 2026). memoQ's link is right-aligned in a wider
        /// label, so the link's own rectangle decides where, not the label's.
        /// </summary>
        internal static bool ClickLinkIn(IntPtr link, string control)
        {
            if (!IsWindowEnabled(link)) { SendLog.Write(control + " is greyed out"); return false; }
            var p = StartPressStatic("click " + control, new[] { "click", link.ToInt64().ToString(), control });
            if (p == null) return false;
            Stop(p, "click " + control);
            return true;
        }

        /// <summary>A WinForms label (a LinkLabel is one), by its window class.</summary>
        private static bool IsLinkLabel(IntPtr h) =>
            ClassName(h).IndexOf(".STATIC.", StringComparison.OrdinalIgnoreCase) >= 0;

        public double[] ReadProgress(string dialogue, string control)
        {
            EndPress("reading " + control);
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? null : ReadProgressIn(h, control);
        }

        public int PressNamed(string dialogue, string name, bool thenNoneTicked)
        {
            EndPress("pressing " + name);
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? 0 : PressNamedIn(h, name, thenNoneTicked);
        }

        /// <summary>
        /// Presses every element named <paramref name="name"/> in the window's
        /// WPF content, in tree order (memoQ's layout order), through a helper
        /// process. For the TM selector (one ElementHost): its links and buttons
        /// have no window and no automation ID. memoQ's "Deselect all" is a
        /// TextBlock inside a Hyperlink named " ", so an element that cannot be
        /// invoked has its parent invoked (measured live, 21 December 2026).
        /// With <paramref name="thenNoneTicked"/> every check box must read
        /// unticked within 3 s afterwards. Returns how many were pressed: 0 when
        /// none or no answer within 20 s, -1 when pressed but a box stayed ticked.
        /// </summary>
        internal static int PressNamedIn(IntPtr window, string name, bool thenNoneTicked)
        {
            var what = "press every \"" + name + "\"";
            var sw = Stopwatch.StartNew();
            Process p;
            try
            {
                var psi = new ProcessStartInfo(typeof(UiaMemoQWindows).Assembly.Location,
                    PressArgument + " " + string.Join(" ", Array.ConvertAll(
                        new[] { "named", window.ToInt64().ToString(), name, thenNoneTicked ? "unticked" : "-" }, Quote)))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                };
                p = Process.Start(psi);
            }
            catch (Exception ex)
            {
                SendLog.Write(what + ": could not start the helper: " + ex.Message);
                return 0;
            }

            var pressed = 0;
            var finished = false;
            try
            {
                while (true)
                {
                    var left = CallLimit - sw.Elapsed;
                    if (left <= TimeSpan.Zero) break;
                    var line = p.StandardOutput.ReadLineAsync();
                    if (!line.Wait(left)) break;
                    if (line.Result == null) { finished = true; break; } // the helper ended
                    SendLog.Write(what + ": helper " + p.Id + ": " + line.Result + " (" + sw.ElapsedMilliseconds + " ms)");
                    if (line.Result.StartsWith("pressed ", StringComparison.Ordinal))
                    {
                        int.TryParse(line.Result.Substring(8), out pressed);
                        finished = true;
                        break;
                    }
                    if (line.Result.StartsWith("still ticked ", StringComparison.Ordinal))
                    {
                        pressed = -1;
                        finished = true;
                        break;
                    }
                }
                if (!finished) SendLog.Write(what + ": helper " + p.Id + " gave no result within " + (int)CallLimit.TotalSeconds + " s");
            }
            finally { Stop(p, what, finished ? 1500 : 0); }
            return pressed;
        }

        /// <summary>The window WPF draws an ElementHost's content in, or the window itself when there is none.</summary>
        private static IntPtr WpfRoot(IntPtr window)
        {
            var found = IntPtr.Zero;
            EnumChildWindows(window, (h, _) =>
            {
                if (!ClassName(h).StartsWith("HwndWrapper", StringComparison.Ordinal)) return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            return found == IntPtr.Zero ? window : found;
        }

        internal const int NamedMaxElements = 600, NamedMaxDepth = 25;

        /// <summary>
        /// The raw view under <paramref name="start"/>, depth first in tree
        /// order, at most <see cref="NamedMaxElements"/> elements and
        /// <see cref="NamedMaxDepth"/> levels; progress every 50 elements.
        /// </summary>
        private static List<IUIAutomationElement> Walk(IUIAutomationTreeWalker walker, IUIAutomationElement start,
            Func<IUIAutomationElement, bool> keep, Stopwatch sw, out string summary)
        {
            var kept = new List<IUIAutomationElement>();
            var stack = new Stack<KeyValuePair<IUIAutomationElement, int>>();
            stack.Push(new KeyValuePair<IUIAutomationElement, int>(start, 0));
            int count = 0, deepest = 0;
            var cut = false;
            while (stack.Count > 0)
            {
                var top = stack.Pop();
                var e = top.Key;
                count++;
                if (top.Value > deepest) deepest = top.Value;
                if (count % 50 == 0) Say("walked " + count + " elements, depth " + deepest + ", " + sw.ElapsedMilliseconds + " ms");
                if (keep(e)) kept.Add(e);
                if (count >= NamedMaxElements) { cut = true; break; }
                if (top.Value >= NamedMaxDepth) { cut = true; continue; }

                // Children pushed last first, so they come off the stack in order.
                var children = new List<IUIAutomationElement>();
                for (var c = walker.GetFirstChildElement(e); c != null; c = walker.GetNextSiblingElement(c))
                    children.Add(c);
                for (var i = children.Count - 1; i >= 0; i--)
                    stack.Push(new KeyValuePair<IUIAutomationElement, int>(children[i], top.Value + 1));
            }
            summary = "walked " + count + " elements, depth " + deepest + (cut ? " (limit reached)" : "");
            return kept;
        }

        /// <summary>
        /// The helper's "named" mode: walks the raw view from the WPF window,
        /// presses what it found, in tree order, and prints "pressed N"; with
        /// <paramref name="noneTicked"/> it first reads every check box back and
        /// prints "still ticked M of N" instead when some stay ticked.
        /// </summary>
        private static int PressNamedMain(IUIAutomation uia, IntPtr dialogue, string name, bool noneTicked)
        {
            var sw = Stopwatch.StartNew();
            var root = WpfRoot(dialogue);
            Say("root " + ClassName(root) + " " + root.ToInt64().ToString("X"));
            var walker = uia.get_RawViewWalker();
            var start = uia.ElementFromHandle(root);
            Say("root element in " + sw.ElapsedMilliseconds + " ms");

            string summary;
            var matches = Walk(walker, start, e => Text(e, NameProperty) == name, sw, out summary);
            Say(summary + ", " + matches.Count + " named \"" + name + "\", " + sw.ElapsedMilliseconds + " ms");

            // What to invoke: the element, or else its parent (memoQ's TextBlock
            // in a Hyperlink); each once, as a link and its text both match.
            var targets = new List<IUIAutomationElement>();
            foreach (var e in matches)
            {
                var t = e.GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern ? e : walker.GetParentElement(e);
                if (t == null || !(t.GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern)) continue;
                if (!IsTrue(t.GetCurrentPropertyValue(IsEnabledProperty))) continue;
                if (targets.Exists(x => uia.CompareElements(x, t) != 0)) continue;
                targets.Add(t);
            }
            var pressed = 0;
            foreach (var t in targets)
            {
                ((IUIAutomationInvokePattern)t.GetCurrentPattern(InvokePattern)).Invoke();
                pressed++;
            }
            Say("invoked " + pressed + ", " + sw.ElapsedMilliseconds + " ms");

            if (noneTicked && pressed > 0)
            {
                // memoQ unticks the boxes through its bindings: about 300 ms live.
                int boxes = 0, ticked = -1;
                var until = sw.ElapsedMilliseconds + 3000;
                while (true)
                {
                    var toggles = Walk(walker, start, e => e.GetCurrentPattern(TogglePattern) != null, sw, out summary);
                    boxes = toggles.Count;
                    ticked = toggles.FindAll(e => Number(e.GetCurrentPropertyValue(ToggleStateProperty)) != 0).Count;
                    if (ticked == 0 || sw.ElapsedMilliseconds > until) break;
                    Thread.Sleep(150);
                }
                Say("check boxes: " + boxes + ", ticked: " + ticked + ", " + sw.ElapsedMilliseconds + " ms");
                if (ticked != 0) { Say("still ticked " + ticked + " of " + boxes); return 0; }
            }
            Say("pressed " + pressed);
            return 0;
        }

        /// <summary>
        /// The helper's "click" mode: clicks the link of a WinForms LinkLabel (the
        /// window given) by posted mouse messages, at the middle of the link, or
        /// of the label when it holds no link.
        ///
        /// <para>Where the link is comes from the label's own accessibility
        /// object, as a share of the label's width and height, and is put on the
        /// label's client area. Its rectangle on the screen cannot be used: on a
        /// screen whose scaling is not the main screen's (memoQ on the laptop at
        /// 250% with the main screen at 125%, or on a 100% screen beside it), the
        /// link's rectangle and the label's come back in different coordinates,
        /// measured 21 December 2026: the click was computed thousands of pixels
        /// outside the label and refused, so Send stopped at the TM link. Both
        /// read from one object are in the same coordinates, whatever they are.</para>
        /// </summary>
        private static int ClickMain(IUIAutomation uia, IntPtr label)
        {
            if (!LinkShare(label, out var fx, out var fy, out var how)) { Say(how); Say("missing"); return 2; }
            Say(how);
            if (!PostClickAtShare(label, fx, fy)) { Say("missing"); return 2; }
            Say("pressed");
            return 0;
        }

        /// <summary>
        /// The middle of the label's link, as a share (0 to 1) of the label's
        /// width and height, from the label's accessibility object; the middle
        /// of the label when it has no link. False, with the reason, when the
        /// label or its link has no size or the point is not inside the label.
        /// </summary>
        private static bool LinkShare(IntPtr label, out double fx, out double fy, out string how)
        {
            fx = fy = 0.5;
            var iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71"); // IAccessible
            if (AccessibleObjectFromWindow(label, OBJID_CLIENT, ref iid, out var o) != 0 || o == null)
            {
                how = "the label has no accessibility object";
                return false;
            }
            try
            {
                var acc = (Accessibility.IAccessible)o;
                acc.accLocation(out var l, out var t, out var w, out var h, 0);
                if (w <= 0 || h <= 0) { how = "the label has no size (" + w + "x" + h + ")"; return false; }

                int lx = 0, ly = 0, lw = 0, lh = 0;
                var found = false;
                var count = acc.accChildCount;
                if (count > 0)
                {
                    var kids = new object[count];
                    AccessibleChildren(acc, 0, count, kids, out var got);
                    for (var i = 0; i < got && !found; i++)
                    {
                        if (kids[i] is Accessibility.IAccessible child)
                        {
                            if (Convert.ToInt32(child.get_accRole(0)) == 0x1E) // ROLE_SYSTEM_LINK
                            {
                                child.accLocation(out lx, out ly, out lw, out lh, 0);
                                found = true;
                            }
                        }
                        else if (kids[i] is int id && Convert.ToInt32(acc.get_accRole(id)) == 0x1E)
                        {
                            acc.accLocation(out lx, out ly, out lw, out lh, id);
                            found = true;
                        }
                    }
                }
                if (!found) { how = "no link inside: clicking the label's middle"; return true; }
                if (lw <= 0 || lh <= 0) { how = "the link has no size (" + lw + "x" + lh + ")"; return false; }

                fx = (lx + lw / 2.0 - l) / w;
                fy = (ly + lh / 2.0 - t) / h;
                how = "link at " + fx.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ", "
                      + fy.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " of the label (label "
                      + l + "," + t + " " + w + "x" + h + ", link " + lx + "," + ly + " " + lw + "x" + lh + ")";
                if (fx < 0 || fx > 1 || fy < 0 || fy > 1) { how += ": not inside the label"; return false; }
                return true;
            }
            catch (Exception ex)
            {
                how = "the link's place could not be read: " + ex.Message;
                return false;
            }
            finally { Marshal.ReleaseComObject(o); }
        }

        /// <summary>A posted click at a share of <paramref name="owner"/>'s client area, in the window's own pixels.</summary>
        private static bool PostClickAtShare(IntPtr owner, double fx, double fy)
        {
            var before = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(owner));
            try
            {
                GetClientRect(owner, out RECT client);
                if (client.Right <= 0 || client.Bottom <= 0) { Say("the window has no client area"); return false; }
                var x = Math.Min(client.Right - 1, (int)Math.Floor(fx * client.Right));
                var y = Math.Min(client.Bottom - 1, (int)Math.Floor(fy * client.Bottom));
                Say("click at " + x + "," + y + " in " + ClassName(owner) + " " + owner.ToInt64().ToString("X")
                    + " (client " + client.Right + "x" + client.Bottom + ")");
                return PostClickAt(owner, x, y);
            }
            finally { if (before != IntPtr.Zero) SetThreadDpiAwarenessContext(before); }
        }

        private static bool PostClickAt(IntPtr owner, int x, int y)
        {
            var at = new IntPtr((y << 16) | (x & 0xFFFF));
            return PostMessage(owner, WM_MOUSEMOVE, IntPtr.Zero, at)
                   && PostMessage(owner, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), at)
                   && PostMessage(owner, WM_LBUTTONUP, IntPtr.Zero, at);
        }

        /// <summary>
        /// Posts a left click (move, down, up) at the middle of
        /// <paramref name="target"/>, to <paramref name="owner"/> or else the
        /// nearest window above it, in that window's own client units. memoQ is
        /// system aware, so on a screen at another scale its pixels are not the
        /// screen's, and UI Automation's rectangles may be in either (that
        /// depends on this process's awareness, which its manifest fixes). So
        /// the window's own rectangle is read through UI Automation too, and in
        /// the window's own pixels: the two give the origin and the ratio.
        /// Nothing waits for memoQ: it handles the click from its message loop.
        /// </summary>
        private static bool PostMouseClick(IUIAutomation uia, IUIAutomationElement target, IntPtr owner)
        {
            var r = target.GetCurrentPropertyValue(BoundingRectangleProperty) as double[];
            if (r == null || r.Length < 4 || r[2] <= 0 || r[3] <= 0) { Say("no rectangle for the click"); return false; }
            if (owner == IntPtr.Zero)
            {
                var walker = uia.get_RawViewWalker();
                for (var e = target; e != null && owner == IntPtr.Zero; e = walker.GetParentElement(e))
                    owner = new IntPtr((long)Number(e.GetCurrentPropertyValue(NativeWindowHandleProperty)));
                if (owner == IntPtr.Zero) { Say("no window to click in"); return false; }
            }
            double px = r[0] + r[2] / 2, py = r[1] + r[3] / 2;

            var w = uia.ElementFromHandle(owner).GetCurrentPropertyValue(BoundingRectangleProperty) as double[];
            if (w == null || w.Length < 4 || w[2] <= 0) { Say("no rectangle for the window " + owner.ToInt64().ToString("X")); return false; }
            // Everything from here in the window's own awareness, the posting
            // too: Windows rescales a posted mouse message's coordinates when the
            // posting thread's awareness differs from the window's (measured
            // offline: 50,20 arrived as 62,24).
            var before = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(owner));
            try
            {
                RECT logical, client;
                var origin = new POINT();
                GetWindowRect(owner, out logical);
                GetClientRect(owner, out client);
                ClientToScreen(owner, ref origin);
                var scale = (logical.Right - logical.Left) / w[2];
                var x = (int)Math.Round(logical.Left + (px - w[0]) * scale - origin.X);
                var y = (int)Math.Round(logical.Top + (py - w[1]) * scale - origin.Y);
                Say("click at " + x + "," + y + " in " + ClassName(owner) + " " + owner.ToInt64().ToString("X")
                    + " (client " + client.Right + "x" + client.Bottom + ", scale " + scale.ToString("0.###",
                    System.Globalization.CultureInfo.InvariantCulture) + ")");
                if (x < 0 || y < 0 || x >= client.Right || y >= client.Bottom) { Say("the click would land outside the window"); return false; }
                return PostClickAt(owner, x, y);
            }
            finally { if (before != IntPtr.Zero) SetThreadDpiAwarenessContext(before); }
        }

        private static void Say(string line)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }

        /// <summary>The modal window, if it is <paramref name="dialogue"/>.</summary>
        private IntPtr Dialogue(string dialogue)
        {
            var id = ModalDialogue();
            if (id != dialogue)
            {
                SendLog.Write("expected " + dialogue + ", memoQ shows " + (id ?? "no dialogue"));
                return IntPtr.Zero;
            }
            return _knownWindow;
        }

        // The window-handle forms below are what tools\send-to-memoq-test.ps1
        // drives against a test window of its own, off screen, so the COM
        // declarations are proven without memoQ.

        /// <summary>
        /// Ticks an option: read first, and when it is already on (memoQ's
        /// defaults usually are) do nothing at all. Otherwise the helper clicks
        /// it - a click from this process can leave it waiting for memoQ - and
        /// it is read back from here. A WinForms radio button (memoQ's scope
        /// options are) ignores UI Automation's Select, which reports success
        /// anyway (measured 20 December 2026), so it is clicked.
        /// </summary>
        internal static bool SelectOptionIn(IntPtr window, string control)
        {
            var on = IsOnIn(window, control);
            if (on == true) { SendLog.Write(control + " is already on: nothing to do"); return true; }
            if (on == null) return false;

            var own = ControlHandle(window, control);
            if (own != IntPtr.Zero && IsButton(own))
            {
                // A click posted to the option's own window: memoQ handles it when
                // it gets to it, and nobody waits on memoQ for it. Never followed
                // by a helper's click: two clicks could undo each other.
                if (!IsWindowEnabled(own)) { SendLog.Write(control + " is greyed out"); return false; }
                PostMessage(own, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                for (var i = 0; i < 16; i++)
                {
                    Thread.Sleep(125);
                    if (IsOnIn(window, control) == true) { SendLog.Write(control + " ticked by a posted click"); return true; }
                }
                SendLog.Write(control + ": the posted click did not tick it within 2 s");
                return false;
            }
            var p = StartPressStatic("click " + control, ClickArgs(window, control));
            if (p == null) return false;
            Stop(p, "click " + control);
            for (var i = 0; i < 4; i++)
            {
                if (IsOnIn(window, control) == true) return true;
                Thread.Sleep(250);
            }
            SendLog.Write(control + " is still off after the click");
            return false;
        }

        /// <summary>The helper's arguments for clicking a control: by its own window when it has one, else by a search.</summary>
        private static string[] ClickArgs(IntPtr window, string control)
        {
            var own = ControlHandle(window, control);
            return own != IntPtr.Zero
                ? new[] { "hwnd", own.ToInt64().ToString(), control }
                : new[] { "control", window.ToInt64().ToString(), control };
        }

        internal static bool? IsOnIn(IntPtr window, string control)
        {
            var own = ControlHandle(window, control);
            if (own != IntPtr.Zero)
            {
                var state = Timed("checked state of " + control, () => CheckedState(own));
                if (state != null) return state;
            }
            return Call<bool?>("read " + control, uia =>
            {
                var e = Find(uia, window, control);
                return e == null ? (bool?)null : IsOn(e);
            });
        }

        internal static string ReadTextIn(IntPtr window, string control)
        {
            var own = ControlHandle(window, control);
            if (own != IntPtr.Zero)
            {
                var text = Timed("text of " + control, () => WindowText(own));
                if (text != null) return text;
            }
            return Call("read " + control, uia =>
            {
                var e = Find(uia, window, control);
                if (e == null) return null;
                var value = Text(e, ValueProperty);
                return string.IsNullOrEmpty(value) ? Text(e, NameProperty) : value;
            });
        }

        /// <summary>
        /// Presses a button in <paramref name="window"/> through the helper
        /// process, then gives the press 1.5 s to finish before ending the
        /// helper. For tools\send-to-memoq-test.ps1; the send keeps its helper
        /// until it sees what the press did.
        /// </summary>
        internal static bool PressIn(IntPtr window, string control)
        {
            var own = ControlHandle(window, control);
            if (own != IntPtr.Zero && IsButton(own)) return PostClick(window, own, control);
            if (own != IntPtr.Zero && IsLinkLabel(own)) return ClickLinkIn(own, control);
            return PressThroughHelperIn(window, control);
        }

        /// <summary>The helper's ribbon click alone, for tools\send-to-memoq-test.ps1.</summary>
        internal static bool PressRibbonIn(IntPtr window, string group, string caption)
        {
            var p = StartPressStatic("ribbon " + group + " / " + caption, new[] { "ribbon", window.ToInt64().ToString(), group, caption, "-" });
            if (p == null) return false;
            Stop(p, "test ribbon " + caption);
            return true;
        }

        /// <summary>The helper's press alone, for tools\send-to-memoq-test.ps1 (memoQ's ribbon is pressed this way).</summary>
        internal static bool PressThroughHelperIn(IntPtr window, string control)
        {
            var p = StartPressStatic("press " + control, ClickArgs(window, control));
            if (p == null) return false;
            Stop(p, "test press " + control);
            return true;
        }

        // ---- presses, in a helper process ----------------------------------------

        /// <summary>
        /// Starts this exe as a helper that finds the button and presses it, and
        /// waits for it to say which. Returns the helper, still running if the
        /// press is still pending, or null when the button was not found.
        /// </summary>
        private Process StartPress(string what, string[] args)
        {
            var p = StartPressStatic(what, args);
            if (p != null) { _presser = p; _presserWhat = what; }
            return p;
        }

        private static Process StartPressStatic(string what, string[] args)
        {
            var sw = Stopwatch.StartNew();
            Process p;
            try
            {
                var psi = new ProcessStartInfo(typeof(UiaMemoQWindows).Assembly.Location,
                    PressArgument + " " + string.Join(" ", Array.ConvertAll(args, Quote)))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                };
                p = Process.Start(psi);
            }
            catch (Exception ex)
            {
                SendLog.Write("press " + what + ": could not start the helper: " + ex.Message);
                return null;
            }

            // Lines before the verdict say what the helper saw (where it clicked).
            string answer = null;
            var answered = false;
            while (true)
            {
                var left = CallLimit - sw.Elapsed;
                if (left <= TimeSpan.Zero) break;
                var line = p.StandardOutput.ReadLineAsync();
                if (!line.Wait(left)) break;
                answered = true;
                answer = line.Result;
                if (answer == null || answer == "pressed" || answer == "missing" || answer.StartsWith("error ", StringComparison.Ordinal)) break;
                SendLog.Write("press " + what + ": helper " + p.Id + ": " + answer);
            }
            SendLog.Write("press " + what + ": helper " + p.Id + " said " + (answer ?? (answered ? "nothing" : "nothing within 20 s"))
                          + " after " + sw.ElapsedMilliseconds + " ms");
            if (answer == "pressed") return p;
            Stop(p, what);
            return null;
        }

        /// <summary>
        /// Ends the helper holding a press, so that UI Automation answers again.
        /// Called before every UI Automation call; does nothing when there is none.
        /// </summary>
        private void EndPress(string why)
        {
            var p = _presser;
            if (p == null) return;
            _presser = null;
            SendLog.Write("ending the press of " + _presserWhat + ": " + why);
            Stop(p, _presserWhat, 200);
        }

        private static void Stop(Process p, string what, int graceMs = 1500)
        {
            try
            {
                if (!p.WaitForExit(graceMs))
                {
                    p.Kill();
                    p.WaitForExit(5000);
                    SendLog.Write("helper for " + what + " ended (its press was still pending)");
                }
                else SendLog.Write("helper for " + what + " finished by itself, exit code " + p.ExitCode);
            }
            catch (Exception ex) { SendLog.Write("helper for " + what + ": " + ex.Message); }
            finally { p.Dispose(); }
        }

        private static string Quote(string a) => "\"" + (a ?? "").Replace("\"", "") + "\"";

        internal const string PressArgument = "--send-to-memoq-press";

        /// <summary>
        /// The helper: <c>Supervertaler.PromptEditor.exe --send-to-memoq-press
        /// ribbon &lt;main window&gt; &lt;group&gt; &lt;caption or -&gt; &lt;tab or -&gt;</c>,
        /// <c>hwnd &lt;the control's window&gt; &lt;name&gt;</c>,
        /// <c>named &lt;dialogue window&gt; &lt;UI Automation name&gt;</c> (see
        /// <see cref="PressNamedIn"/>; prints progress lines, then "pressed N"), or
        /// <c>control &lt;dialogue window&gt; &lt;automation id&gt;</c>. Prints
        /// "pressed" or "missing", then presses, which may not return until memoQ's
        /// dialogue closes or the send ends this process. Started by Program.Main
        /// before anything else.
        /// </summary>
        internal static int PressMain(string[] args)
        {
            try
            {
                // Per-monitor aware, so UI Automation's rectangles and Windows'
                // agree in physical pixels (memoQ on a 125% screen, the laptop at 250%).
                try { SetProcessDpiAwarenessContext(PerMonitorAwareV2); } catch (Exception) { }
                try { SetThreadDpiAwarenessContext(PerMonitorAwareV2); } catch (Exception) { }
                var uia = (IUIAutomation)new CUIAutomationClass();
                var window = new IntPtr(long.Parse(args[2]));
                if (args[1] == "named") return PressNamedMain(uia, window, args[3], args.Length > 4 && args[4] == "unticked");
                if (args[1] == "click") return ClickMain(uia, window);
                IUIAutomationElement target = null;
                if (args[1] == "ribbon")
                {
                    var caption = args[4] == "-" ? null : args[4];
                    if (args.Length > 5 && args[5] != "-")
                    {
                        // Show the tab first: DevExpress builds a page's buttons on showing it.
                        var tab = uia.ElementFromHandle(window).FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(NameProperty, args[5]));
                        if (tab?.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern select
                            && !IsTrue(tab.GetCurrentPropertyValue(IsSelectedProperty)))
                        {
                            select.Select();
                            Thread.Sleep(600);
                        }
                    }
                    var g = uia.ElementFromHandle(window)
                        .FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(NameProperty, args[3]));
                    var buttons = g?.FindAll(TreeScope.Children, uia.CreateTrueCondition());
                    for (var i = 0; buttons != null && i < buttons.get_Length(); i++)
                    {
                        var b = buttons.GetElement(i);
                        if (caption == null || SameCaption(Text(b, NameProperty), caption)) { target = b; break; }
                    }
                    // A ribbon button opens a dialogue: a posted mouse click, never
                    // Invoke (see ClickLinkIn). Its rectangle is read now, while
                    // no dialogue is open and memoQ answers.
                    if (target == null) { Say("missing"); return 2; }
                    if (!PostMouseClick(uia, target, IntPtr.Zero)) { Say("missing"); return 2; }
                    Say("pressed");
                    return 0;
                }
                else
                {
                    // "hwnd": the control's own window; "control": search the dialogue.
                    target = args[1] == "hwnd" ? uia.ElementFromHandle(window) : Find(uia, window, args[3]);
                    if (target != null && !IsTrue(target.GetCurrentPropertyValue(IsEnabledProperty))) target = null;
                }

                var invoke = target?.GetCurrentPattern(InvokePattern) as IUIAutomationInvokePattern;
                IUIAutomationLegacyIAccessiblePattern legacy = null;
                if (invoke == null && target != null)
                {
                    // A WinForms LinkLabel (Pre-translate's "Select TMs and LiveDocs
                    // corpora..."): its link is a child, pressed by its default action.
                    var children = target.FindAll(TreeScope.Children, uia.CreateTrueCondition());
                    for (var i = 0; children != null && i < children.get_Length() && invoke == null && legacy == null; i++)
                    {
                        var c = children.GetElement(i);
                        invoke = c.GetCurrentPattern(InvokePattern) as IUIAutomationInvokePattern;
                        if (invoke == null && IsLink(c)) legacy = c.GetCurrentPattern(LegacyPattern) as IUIAutomationLegacyIAccessiblePattern;
                    }
                }
                Console.Out.WriteLine(invoke != null || legacy != null ? "pressed" : "missing");
                Console.Out.Flush();
                if (invoke != null) invoke.Invoke();
                else if (legacy != null) legacy.DoDefaultAction();
                else return 2;
                return 0;
            }
            catch (Exception ex)
            {
                try { Console.Out.WriteLine("error " + ex.Message.Replace("\r", " ").Replace("\n", " ")); Console.Out.Flush(); } catch { }
                return 3;
            }
        }

        internal static double[] ReadProgressIn(IntPtr window, string control)
        {
            var own = ControlHandle(window, control);
            if (own != IntPtr.Zero && ClassName(own).IndexOf("msctls_progress32", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var pos = Timed("position of " + control, () => Message(own, PBM_GETPOS, IntPtr.Zero));
                var max = Timed("maximum of " + control, () => Message(own, PBM_GETRANGE, IntPtr.Zero)); // FALSE: the high limit
                if (pos != null && max != null) return new double[] { pos.Value, max.Value };
            }
            return Call("read " + control, uia =>
            {
                var e = Find(uia, window, control);
                if (e == null) return null;
                return new[] { Number(e.GetCurrentPropertyValue(RangeValueProperty)), Number(e.GetCurrentPropertyValue(RangeMaximumProperty)) };
            });
        }

        // ---- UI Automation plumbing -------------------------------------------

        /// <summary>
        /// A control of the dialogue, from its own window found by name
        /// (<see cref="ControlHandle"/>). Only when it has none is the dialogue's
        /// tree searched: a search walks the tree, and walks of memoQ's dialogues
        /// have hung (REA, and the second live run: 20 s without an answer).
        /// </summary>
        private static IUIAutomationElement Find(IUIAutomation uia, IntPtr window, string automationId)
        {
            var own = ControlHandle(window, automationId);
            if (own != IntPtr.Zero) return uia.ElementFromHandle(own);
            SendLog.Write(automationId + ": no window of its own, searching the dialogue");
            return uia.ElementFromHandle(window).FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(AutomationIdProperty, automationId));
        }

        // ---- controls by name, through Windows alone ---------------------------

        private static readonly uint GetControlNameMessage = RegisterWindowMessage("WM_GETCONTROLNAME");

        /// <summary>
        /// The window of the control named <paramref name="name"/> in
        /// <paramref name="dialogue"/>: every WinForms control has a window of its
        /// own and answers WM_GETCONTROLNAME with its Name - the very thing UI
        /// Automation reports as its automation ID. The answer is written into a
        /// buffer in memoQ's process. Each question waits at most 2 s.
        /// </summary>
        internal static IntPtr ControlHandle(IntPtr dialogue, string name)
        {
            var sw = Stopwatch.StartNew();
            var children = new List<IntPtr>();
            EnumChildWindows(dialogue, (h, _) => { children.Add(h); return true; }, IntPtr.Zero);

            GetWindowThreadProcessId(dialogue, out var pid);
            using (var buffer = RemoteBuffer.Open(pid))
            {
                if (buffer == null)
                {
                    SendLog.Write(name + ": could not open memoQ's process to read control names");
                    return IntPtr.Zero;
                }
                var unanswered = 0;
                foreach (var child in children)
                {
                    var text = buffer.ControlName(child);
                    if (text == null) { unanswered++; continue; }
                    if (text == name)
                    {
                        SendLog.Write(name + " is window " + child.ToInt64().ToString("X") + " (" + children.Count
                                      + " child windows, " + sw.ElapsedMilliseconds + " ms)");
                        return child;
                    }
                }
                SendLog.Write(name + " is not among " + children.Count + " child windows" + (unanswered > 0 ? " (" + unanswered + " did not answer)" : "")
                              + ", " + sw.ElapsedMilliseconds + " ms");
                return IntPtr.Zero;
            }
        }

        /// <summary>
        /// A buffer in memoQ's process for WM_GETCONTROLNAME, which writes its
        /// answer into the caller's memory: that is memoQ's own memory. Freed on
        /// every path by Dispose.
        /// </summary>
        private sealed class RemoteBuffer : IDisposable
        {
            private const int Chars = 256;
            private readonly IntPtr _process, _remote;
            private readonly byte[] _local = new byte[Chars * 2];

            private RemoteBuffer(IntPtr process, IntPtr remote) { _process = process; _remote = remote; }

            internal static RemoteBuffer Open(int pid)
            {
                var process = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
                if (process == IntPtr.Zero) return null;
                var remote = VirtualAllocEx(process, IntPtr.Zero, new IntPtr(Chars * 2), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (remote == IntPtr.Zero) { CloseHandle(process); return null; }
                return new RemoteBuffer(process, remote);
            }

            /// <summary>The window's control name, "" for none, null when it did not answer within 2 s.</summary>
            internal string ControlName(IntPtr window)
            {
                if (SendMessageTimeout(window, GetControlNameMessage, new IntPtr(Chars), _remote, SMTO_ABORTIFHUNG, 2000, out var result) == IntPtr.Zero)
                    return null;
                if (result.ToInt64() <= 0) return "";
                Array.Clear(_local, 0, _local.Length);
                if (!ReadProcessMemory(_process, _remote, _local, new IntPtr(_local.Length), out _)) return null;
                var text = Encoding.Unicode.GetString(_local);
                var end = text.IndexOf('\0');
                return end >= 0 ? text.Substring(0, end) : text;
            }

            public void Dispose()
            {
                VirtualFreeEx(_process, _remote, IntPtr.Zero, MEM_RELEASE);
                CloseHandle(_process);
            }
        }

        /// <summary>
        /// Posts a click to a button's own window. Posting waits for nothing: a
        /// UI Automation press from this process could wait on memoQ for good
        /// (second live run), and a helper's press costs about 3 s (third). It is
        /// never followed by a second press, since a click already posted may
        /// still arrive: the sequencer watches for what it did. Up to 3 s are
        /// spent here only to log when the dialogue reacted.
        /// </summary>
        private static bool PostClick(IntPtr dialogue, IntPtr button, string control)
        {
            if (!IsWindowEnabled(button)) { SendLog.Write(control + " is greyed out"); return false; }
            var sw = Stopwatch.StartNew();
            if (!PostMessage(button, BM_CLICK, IntPtr.Zero, IntPtr.Zero))
            {
                SendLog.Write(control + ": the click could not be posted (" + Marshal.GetLastWin32Error() + ")");
                return false;
            }
            while (sw.ElapsedMilliseconds < 3000)
            {
                Thread.Sleep(50);
                if (!IsWindow(dialogue) || !IsWindowVisible(dialogue) || !IsWindowEnabled(dialogue))
                {
                    SendLog.Write(control + " pressed by a posted click; the dialogue reacted in " + sw.ElapsedMilliseconds + " ms");
                    return true;
                }
            }
            SendLog.Write(control + " pressed by a posted click; the dialogue had not reacted after 3 s");
            return true;
        }

        /// <summary>
        /// A standard Windows button (push, radio or check box) takes BM_CLICK;
        /// WinForms' are, by class name. A control drawn some other way (a
        /// DevExpress button) goes through the helper's UI Automation press.
        /// </summary>
        private static bool IsButton(IntPtr h)
        {
            var name = ClassName(h);
            return name.Equals("Button", StringComparison.OrdinalIgnoreCase)
                   || name.IndexOf(".BUTTON.", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// The WinForms name of a window (the automation ID UI Automation
        /// reports), asked through WM_GETCONTROLNAME; null when it does not answer.
        /// </summary>
        internal static string ControlName(IntPtr window)
        {
            GetWindowThreadProcessId(window, out var pid);
            using (var buffer = RemoteBuffer.Open(pid))
                return buffer == null ? null : buffer.ControlName(window);
        }

        /// <summary>
        /// A check box's or radio button's state, through the control's own
        /// accessibility object (MSAA): WinForms draws its buttons itself, so
        /// BM_GETCHECK always answers 0 (measured 21 December 2026).
        /// </summary>
        private static bool? CheckedState(IntPtr control)
        {
            var style = GetWindowLong(control, GWL_STYLE) & 0xF;
            if (style != BS_OWNERDRAW && (style == BS_AUTORADIOBUTTON || style == BS_RADIOBUTTON || style == BS_CHECKBOX || style == BS_AUTOCHECKBOX))
                return Message(control, BM_GETCHECK, IntPtr.Zero) is long c ? c == 1 : (bool?)null;

            var iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71"); // IAccessible
            if (AccessibleObjectFromWindow(control, OBJID_CLIENT, ref iid, out var o) != 0 || o == null) return null;
            try
            {
                var state = ((Accessibility.IAccessible)o).get_accState(0);
                return (Convert.ToInt32(state) & 0x10) != 0; // STATE_SYSTEM_CHECKED
            }
            finally { Marshal.ReleaseComObject(o); }
        }

        private static string WindowText(IntPtr control)
        {
            var sb = new StringBuilder(32768);
            return SendMessageTimeout(control, WM_GETTEXT, new IntPtr(sb.Capacity), sb, SMTO_ABORTIFHUNG, 2000, out _) == IntPtr.Zero
                ? null : sb.ToString();
        }

        private static long? Message(IntPtr control, uint msg, IntPtr wParam) =>
            SendMessageTimeout(control, msg, wParam, IntPtr.Zero, SMTO_ABORTIFHUNG, 2000, out var r) == IntPtr.Zero ? (long?)null : r.ToInt64();

        private static string ClassName(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>A read through Windows, logged with its duration, given up after 5 s.</summary>
        private static T Timed<T>(string what, Func<T> read)
        {
            var result = default(T);
            string error = null;
            var sw = Stopwatch.StartNew();
            var thread = new Thread(() =>
            {
                try { result = read(); }
                catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
            }) { IsBackground = true, Name = "Send to memoQ: Windows read" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            if (!thread.Join(5000))
            {
                SendLog.Write("Windows: " + what + ": no answer within 5 s");
                return default(T);
            }
            SendLog.Write("Windows: " + what + " = " + Show(result) + (error == null ? "" : " (" + error + ")") + ", " + sw.ElapsedMilliseconds + " ms");
            return result;
        }

        /// <summary>An MSAA link (ROLE_SYSTEM_LINK), as WinForms reports a LinkLabel's link.</summary>
        private static bool IsLink(IUIAutomationElement e) =>
            e.GetCurrentPropertyValue(LegacyRoleProperty) is int role && role == 0x1E;

        private static bool? IsOn(IUIAutomationElement e)
        {
            var toggle = e.GetCurrentPropertyValue(ToggleStateProperty);
            if (toggle is int t && e.GetCurrentPattern(TogglePattern) != null) return t == 1;
            if (e.GetCurrentPattern(SelectionItemPattern) != null) return IsTrue(e.GetCurrentPropertyValue(IsSelectedProperty));
            var state = e.GetCurrentPropertyValue(LegacyStateProperty);
            if (state is int s) return (s & 0x10) != 0; // STATE_SYSTEM_CHECKED
            return null;
        }

        /// <summary>
        /// Runs <paramref name="call"/> on a fresh MTA thread with its own
        /// automation object, and gives up after <see cref="CallLimit"/>: the
        /// default of T then, and the stuck thread is left to end with memoQ's
        /// answer or the process. Every call is logged with its duration.
        /// </summary>
        private static T Call<T>(string what, Func<IUIAutomation, T> call)
        {
            var result = default(T);
            string error = null;
            var sw = Stopwatch.StartNew();
            var thread = new Thread(() =>
            {
                try { result = call((IUIAutomation)new CUIAutomationClass()); }
                catch (Exception ex) { result = default(T); error = ex.GetType().Name + ": " + ex.Message; }
            }) { IsBackground = true, Name = "Send to memoQ: UI Automation" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            if (!thread.Join(CallLimit))
            {
                SendLog.Write("UI Automation: " + what + ": NO ANSWER within " + (int)CallLimit.TotalSeconds + " s");
                return default(T);
            }
            SendLog.Write("UI Automation: " + what + " = " + Show(result) + (error == null ? "" : " (" + error + ")")
                          + ", " + sw.ElapsedMilliseconds + " ms");
            return result;
        }

        private static string Show(object v)
        {
            if (v == null) return "(nothing)";
            if (v is double[] d) return string.Join("/", d);
            var text = v.ToString();
            return text.Length > 80 ? text.Substring(0, 80) + "..." : text;
        }

        private static string Text(IUIAutomationElement e, int property) =>
            e?.GetCurrentPropertyValue(property) as string;

        private static bool IsTrue(object v) => v is bool b && b;

        private static double Number(object v)
        {
            try { return v == null ? 0 : Convert.ToDouble(v); }
            catch (Exception) { return 0; }
        }

        private const int BoundingRectangleProperty = 30001, NativeWindowHandleProperty = 30020;
        private const int InvokePattern = 10000, SelectionItemPattern = 10010, TogglePattern = 10015, LegacyPattern = 10018;
        private const int NameProperty = 30005, IsEnabledProperty = 30010, AutomationIdProperty = 30011,
            ValueProperty = 30045, RangeValueProperty = 30047, RangeMaximumProperty = 30050,
            IsSelectedProperty = 30079, ToggleStateProperty = 30086, LegacyRoleProperty = 30095, LegacyStateProperty = 30096;

        internal enum TreeScope { Element = 1, Children = 2, Descendants = 4, Subtree = 7 }

        // The vtable order of each interface is UIAutomationClient.h's; unused
        // slots are placeholders that keep the order and are never called.

        [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e"), ClassInterface(ClassInterfaceType.None)]
        private class CUIAutomationClass { }

        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomation
        {
            int CompareElements(IUIAutomationElement a, IUIAutomationElement b);
            void _CompareRuntimeIds(); void _GetRootElement();
            IUIAutomationElement ElementFromHandle(IntPtr hwnd);
            void _ElementFromPoint(); void _GetFocusedElement(); void _GetRootElementBuildCache();
            void _ElementFromHandleBuildCache(); void _ElementFromPointBuildCache(); void _GetFocusedElementBuildCache();
            void _CreateTreeWalker();
            IUIAutomationTreeWalker get_ControlViewWalker();
            void _get_ContentViewWalker();
            IUIAutomationTreeWalker get_RawViewWalker();
            void _get_RawViewCondition(); void _get_ControlViewCondition(); void _get_ContentViewCondition();
            void _CreateCacheRequest();
            IUIAutomationCondition CreateTrueCondition();
            void _CreateFalseCondition();
            IUIAutomationCondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
        }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomationElement
        {
            void _SetFocus(); void _GetRuntimeId();
            IUIAutomationElement FindFirst(TreeScope scope, IUIAutomationCondition condition);
            IUIAutomationElementArray FindAll(TreeScope scope, IUIAutomationCondition condition);
            void _FindFirstBuildCache(); void _FindAllBuildCache(); void _BuildUpdatedCache();
            [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int propertyId);
            void _GetCurrentPropertyValueEx(); void _GetCachedPropertyValue(); void _GetCachedPropertyValueEx();
            void _GetCurrentPatternAs(); void _GetCachedPatternAs();
            [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int patternId);
        }

        [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomationElementArray
        {
            int get_Length();
            IUIAutomationElement GetElement(int index);
        }

        [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomationCondition { }

        [ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomationTreeWalker
        {
            IUIAutomationElement GetParentElement(IUIAutomationElement element);
            IUIAutomationElement GetFirstChildElement(IUIAutomationElement element);
            IUIAutomationElement GetLastChildElement(IUIAutomationElement element);
            IUIAutomationElement GetNextSiblingElement(IUIAutomationElement element);
        }

        [ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomationInvokePattern
        {
            void Invoke();
        }

        [ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomationSelectionItemPattern
        {
            void Select();
        }

        [ComImport, Guid("828055ad-355b-4435-86d5-3b51c14a9b1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomationLegacyIAccessiblePattern
        {
            void _Select();
            void DoDefaultAction();
        }

        // ---- Win32 ---------------------------------------------------------------

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        private static readonly IntPtr PerMonitorAwareV2 = new IntPtr(-4);
        private const uint WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
        private const int MK_LBUTTON = 0x0001;

        private const uint GW_OWNER = 4;
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, IntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll")] private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, IntPtr size, uint type);
        [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam, uint flags, uint timeoutMs, out IntPtr result);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
        [DllImport("oleacc.dll")]
        private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint objectId, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object accessible);

        [DllImport("oleacc.dll")]
        private static extern int AccessibleChildren(Accessibility.IAccessible container, int start, int count,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int obtained);

        private const uint BM_CLICK = 0x00F5, BM_GETCHECK = 0x00F0, WM_GETTEXT = 0x000D, PBM_GETRANGE = 0x0407, PBM_GETPOS = 0x0408;
        private const uint OBJID_CLIENT = 0xFFFFFFFC;
        private const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
        private const int WS_CAPTION = 0x00C00000;
        private const uint WM_NULL = 0x0000;
        private const int BS_CHECKBOX = 2, BS_AUTOCHECKBOX = 3, BS_RADIOBUTTON = 4, BS_AUTORADIOBUTTON = 9, BS_OWNERDRAW = 0xB;

        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint PROCESS_VM_OPERATION = 0x0008, PROCESS_VM_READ = 0x0010, PROCESS_VM_WRITE = 0x0020;
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000, PAGE_READWRITE = 0x04;
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        private const int SW_RESTORE = 9;
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    }
}
