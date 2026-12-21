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
            Process[] all;
            try { all = Process.GetProcessesByName("MemoQ"); }
            catch (Exception) { return false; }
            try
            {
                var withWindow = new List<Process>();
                foreach (var p in all)
                {
                    try { if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero) withWindow.Add(p); }
                    catch (Exception) { }
                }
                if (withWindow.Count != 1) return false;

                // MainWindowHandle follows the active window, which during a
                // modal dialogue can be the dialogue itself. The main window is
                // the one nothing owns.
                var h = withWindow[0].MainWindowHandle;
                while (true)
                {
                    var owner = GetWindow(h, GW_OWNER);
                    if (owner == IntPtr.Zero) break;
                    h = owner;
                }
                _main = h;
                _pid = withWindow[0].Id;
                return IsWindow(_main);
            }
            finally
            {
                foreach (var p in all) p.Dispose();
            }
        }

        /// <summary>The modal window: memoQ's only enabled, visible window while its main window is disabled.</summary>
        private IntPtr ModalHandle()
        {
            if (!IsRunning() || IsWindowEnabled(_main)) return IntPtr.Zero;
            var found = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                if (h == _main || !IsWindowVisible(h) || !IsWindowEnabled(h)) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid != _pid || !OwnedByMain(h)) return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>Whether memoQ's main window owns <paramref name="h"/>, directly or through another dialogue.</summary>
        private bool OwnedByMain(IntPtr h)
        {
            for (var owner = GetWindow(h, GW_OWNER); owner != IntPtr.Zero; owner = GetWindow(owner, GW_OWNER))
                if (owner == _main) return true;
            return false;
        }

        public string ModalDialogue()
        {
            if (!IsRunning() || IsWindowEnabled(_main)) return null;
            var h = ModalHandle();
            if (h == IntPtr.Zero) return "";
            if (h == _knownWindow && IsWindow(h)) return _knownId;

            // A new window: whatever a pending press opened has appeared.
            EndPress("a new window is up (" + WindowTitle(h) + ")");
            var id = Call("automation id of " + WindowTitle(h), uia => Text(uia.ElementFromHandle(h), AutomationIdProperty));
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

        public string SelectedRibbonTab()
        {
            if (!IsRunning()) return null;
            EndPress("reading the ribbon");
            var main = _main;
            return Call("selected ribbon tab", uia =>
            {
                var root = uia.ElementFromHandle(main);
                var known = root.FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(NameProperty, SendToMemoQ.RibbonTab));
                if (known == null) return null;
                var strip = uia.get_RawViewWalker().GetParentElement(known);
                var tabs = strip?.FindAll(TreeScope.Children, uia.CreateTrueCondition());
                for (var i = 0; tabs != null && i < tabs.get_Length(); i++)
                {
                    var tab = tabs.GetElement(i);
                    if (IsTrue(tab.GetCurrentPropertyValue(IsSelectedProperty))) return Text(tab, NameProperty);
                }
                return null;
            });
        }

        public bool SelectRibbonTab(string tab)
        {
            if (!IsRunning()) return false;
            EndPress("selecting a ribbon tab");
            var main = _main;
            return Call("select ribbon tab " + tab, uia =>
            {
                var element = uia.ElementFromHandle(main)
                    .FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(NameProperty, tab));
                if (element == null || !(element.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern select))
                    return false;
                select.Select();
                Thread.Sleep(600); // DevExpress builds the page's buttons on showing it
                return true;
            });
        }

        public bool PressRibbonButton(string group, string caption)
        {
            if (!IsRunning()) return false;
            EndPress("pressing again");
            return StartPress("ribbon " + group + " / " + (caption ?? "(first button)"),
                new[] { "ribbon", _main.ToInt64().ToString(), group, caption ?? "-" }) != null;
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
            return StartPress(dialogue + " / " + control, ClickArgs(h, control)) != null;
        }

        public double[] ReadProgress(string dialogue, string control)
        {
            EndPress("reading " + control);
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? null : ReadProgressIn(h, control);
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
            return Call<bool?>("read " + control, uia =>
            {
                var e = Find(uia, window, control);
                return e == null ? (bool?)null : IsOn(e);
            });
        }

        internal static string ReadTextIn(IntPtr window, string control)
        {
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

            var line = p.StandardOutput.ReadLineAsync();
            var answered = line.Wait(CallLimit);
            var answer = answered ? line.Result : null;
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
            Stop(p, _presserWhat);
        }

        private static void Stop(Process p, string what)
        {
            try
            {
                if (!p.WaitForExit(1500))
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
        /// ribbon &lt;main window&gt; &lt;group&gt; &lt;caption or -&gt;</c>,
        /// <c>hwnd &lt;the control's window&gt; &lt;name&gt;</c>, or
        /// <c>control &lt;dialogue window&gt; &lt;automation id&gt;</c>. Prints
        /// "pressed" or "missing", then presses, which may not return until memoQ's
        /// dialogue closes or the send ends this process. Started by Program.Main
        /// before anything else.
        /// </summary>
        internal static int PressMain(string[] args)
        {
            try
            {
                var uia = (IUIAutomation)new CUIAutomationClass();
                var window = new IntPtr(long.Parse(args[2]));
                IUIAutomationElement target = null;
                if (args[1] == "ribbon")
                {
                    var caption = args[4] == "-" ? null : args[4];
                    var g = uia.ElementFromHandle(window)
                        .FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(NameProperty, args[3]));
                    var buttons = g?.FindAll(TreeScope.Children, uia.CreateTrueCondition());
                    for (var i = 0; buttons != null && i < buttons.get_Length(); i++)
                    {
                        var b = buttons.GetElement(i);
                        if (caption == null || SameCaption(Text(b, NameProperty), caption)) { target = b; break; }
                    }
                }
                else
                {
                    // "hwnd": the control's own window; "control": search the dialogue.
                    target = args[1] == "hwnd" ? uia.ElementFromHandle(window) : Find(uia, window, args[3]);
                    if (target != null && !IsTrue(target.GetCurrentPropertyValue(IsEnabledProperty))) target = null;
                }

                var invoke = target?.GetCurrentPattern(InvokePattern) as IUIAutomationInvokePattern;
                Console.Out.WriteLine(invoke != null ? "pressed" : "missing");
                Console.Out.Flush();
                if (invoke == null) return 2;
                invoke.Invoke();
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
            const int chars = 256;
            var process = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
            if (process == IntPtr.Zero)
            {
                SendLog.Write(name + ": could not open memoQ's process to read control names (" + Marshal.GetLastWin32Error() + ")");
                return IntPtr.Zero;
            }
            var remote = VirtualAllocEx(process, IntPtr.Zero, new IntPtr(chars * 2), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            var local = new byte[chars * 2];
            try
            {
                if (remote == IntPtr.Zero) return IntPtr.Zero;
                var unanswered = 0;
                foreach (var child in children)
                {
                    if (SendMessageTimeout(child, GetControlNameMessage, new IntPtr(chars), remote,
                            SMTO_ABORTIFHUNG, 2000, out var result) == IntPtr.Zero)
                    {
                        unanswered++;
                        continue;
                    }
                    if (result.ToInt64() <= 0 || !ReadProcessMemory(process, remote, local, new IntPtr(local.Length), out _)) continue;
                    var text = Encoding.Unicode.GetString(local);
                    var end = text.IndexOf('\0');
                    if (end >= 0) text = text.Substring(0, end);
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
            finally
            {
                if (remote != IntPtr.Zero) VirtualFreeEx(process, remote, IntPtr.Zero, MEM_RELEASE);
                CloseHandle(process);
            }
        }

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

        private const int InvokePattern = 10000, SelectionItemPattern = 10010, TogglePattern = 10015, LegacyPattern = 10018;
        private const int NameProperty = 30005, IsEnabledProperty = 30010, AutomationIdProperty = 30011,
            ValueProperty = 30045, RangeValueProperty = 30047, RangeMaximumProperty = 30050,
            IsSelectedProperty = 30079, ToggleStateProperty = 30086, LegacyStateProperty = 30096;

        internal enum TreeScope { Element = 1, Children = 2, Descendants = 4, Subtree = 7 }

        // The vtable order of each interface is UIAutomationClient.h's; unused
        // slots are placeholders that keep the order and are never called.

        [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e"), ClassInterface(ClassInterfaceType.None)]
        private class CUIAutomationClass { }

        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IUIAutomation
        {
            void _CompareElements(); void _CompareRuntimeIds(); void _GetRootElement();
            IUIAutomationElement ElementFromHandle(IntPtr hwnd);
            void _ElementFromPoint(); void _GetFocusedElement(); void _GetRootElementBuildCache();
            void _ElementFromHandleBuildCache(); void _ElementFromPointBuildCache(); void _GetFocusedElementBuildCache();
            void _CreateTreeWalker(); void _get_ControlViewWalker(); void _get_ContentViewWalker();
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

        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint PROCESS_VM_OPERATION = 0x0008, PROCESS_VM_READ = 0x0010, PROCESS_VM_WRITE = 0x0020;
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000, PAGE_READWRITE = 0x04;
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    }
}
