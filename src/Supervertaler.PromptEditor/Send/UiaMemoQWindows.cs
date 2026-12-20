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
    internal sealed class UiaMemoQWindows : IMemoQWindows
    {
        private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(20);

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
            return Call(uia => Text(uia.ElementFromHandle(h), AutomationIdProperty)) ?? "";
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
            var main = _main;
            return Call(uia =>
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
            var main = _main;
            return Call(uia =>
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
            var main = _main;
            var found = new ManualResetEventSlim(false);
            var ok = false;

            // Found and pressed on one thread of its own, which the press then
            // holds for as long as memoQ's dialogue is open. Never joined.
            var thread = new Thread(() =>
            {
                try
                {
                    var uia = (IUIAutomation)new CUIAutomationClass();
                    var g = uia.ElementFromHandle(main)
                        .FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(NameProperty, group));
                    var buttons = g?.FindAll(TreeScope.Children, uia.CreateTrueCondition());
                    IUIAutomationElement button = null;
                    for (var i = 0; buttons != null && i < buttons.get_Length(); i++)
                    {
                        var b = buttons.GetElement(i);
                        if (caption == null || SameCaption(Text(b, NameProperty), caption)) { button = b; break; }
                    }
                    var invoke = button?.GetCurrentPattern(InvokePattern) as IUIAutomationInvokePattern;
                    ok = invoke != null;
                    found.Set();
                    invoke?.Invoke();
                }
                catch (Exception)
                {
                    found.Set();
                }
            }) { IsBackground = true, Name = "Send to memoQ: ribbon press" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();

            found.Wait(CallLimit);
            return ok;
        }

        internal static bool SameCaption(string a, string b) =>
            string.Equals((a ?? "").Replace("&", "").Trim(), (b ?? "").Replace("&", "").Trim(), StringComparison.OrdinalIgnoreCase);

        // ---- controls inside memoQ's dialogue, by automation ID --------------

        public bool SelectOption(string dialogue, string control)
        {
            var h = Dialogue(dialogue);
            return h != IntPtr.Zero && SelectOptionIn(h, control);
        }

        public bool? IsOn(string dialogue, string control)
        {
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? null : IsOnIn(h, control);
        }

        public string ReadText(string dialogue, string control)
        {
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? null : ReadTextIn(h, control);
        }

        public bool Press(string dialogue, string control)
        {
            var h = Dialogue(dialogue);
            return h != IntPtr.Zero && PressIn(h, control);
        }

        public double[] ReadProgress(string dialogue, string control)
        {
            var h = Dialogue(dialogue);
            return h == IntPtr.Zero ? null : ReadProgressIn(h, control);
        }

        /// <summary>The modal window, if it is <paramref name="dialogue"/>.</summary>
        private IntPtr Dialogue(string dialogue)
        {
            var h = ModalHandle();
            if (h == IntPtr.Zero) return IntPtr.Zero;
            var id = Call(uia => Text(uia.ElementFromHandle(h), AutomationIdProperty));
            return id == dialogue ? h : IntPtr.Zero;
        }

        // The window-handle forms below are what tools\send-to-memoq-test.ps1
        // drives against a test window of its own, off screen, so the COM
        // declarations are proven without memoQ.

        internal static bool SelectOptionIn(IntPtr window, string control)
        {
            return Call(uia =>
            {
                var e = Find(uia, window, control);
                if (e == null) return false;
                if (IsOn(e) == true) return true;

                // A WinForms radio button (memoQ's scope options are) offers
                // SelectionItem, and Select reports success and does nothing
                // (measured 20 December 2026, tools\send-to-memoq-test.ps1).
                // A click, through Invoke or MSAA's default action, selects it.
                if (e.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern select)
                {
                    select.Select();
                    Thread.Sleep(100);
                    if (IsOn(e) == true) return true;
                }
                if (e.GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern invoke) invoke.Invoke();
                else if (e.GetCurrentPattern(LegacyPattern) is IUIAutomationLegacyIAccessiblePattern legacy) legacy.DoDefaultAction();
                else return false;
                Thread.Sleep(150);
                return IsOn(e) == true;
            });
        }

        internal static bool? IsOnIn(IntPtr window, string control)
        {
            return Call<bool?>(uia =>
            {
                var e = Find(uia, window, control);
                return e == null ? (bool?)null : IsOn(e);
            });
        }

        internal static string ReadTextIn(IntPtr window, string control)
        {
            return Call(uia =>
            {
                var e = Find(uia, window, control);
                if (e == null) return null;
                var value = Text(e, ValueProperty);
                return string.IsNullOrEmpty(value) ? Text(e, NameProperty) : value;
            });
        }

        internal static bool PressIn(IntPtr window, string control)
        {
            // A dialogue's own button returns at once (REA), but it is pressed
            // on a thread of its own like the ribbon, in case it opens something.
            var found = new ManualResetEventSlim(false);
            var ok = false;
            var thread = new Thread(() =>
            {
                try
                {
                    var uia = (IUIAutomation)new CUIAutomationClass();
                    var e = Find(uia, window, control);
                    var invoke = e?.GetCurrentPattern(InvokePattern) as IUIAutomationInvokePattern;
                    var enabled = e != null && IsTrue(e.GetCurrentPropertyValue(IsEnabledProperty));
                    ok = invoke != null && enabled;
                    found.Set();
                    if (ok) invoke.Invoke();
                }
                catch (Exception)
                {
                    found.Set();
                }
            }) { IsBackground = true, Name = "Send to memoQ: press" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            found.Wait(CallLimit);
            return ok;
        }

        internal static double[] ReadProgressIn(IntPtr window, string control)
        {
            return Call(uia =>
            {
                var e = Find(uia, window, control);
                if (e == null) return null;
                return new[] { Number(e.GetCurrentPropertyValue(RangeValueProperty)), Number(e.GetCurrentPropertyValue(RangeMaximumProperty)) };
            });
        }

        // ---- UI Automation plumbing -------------------------------------------

        private static IUIAutomationElement Find(IUIAutomation uia, IntPtr window, string automationId) =>
            uia.ElementFromHandle(window).FindFirst(TreeScope.Descendants, uia.CreatePropertyCondition(AutomationIdProperty, automationId));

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
        /// answer or the process.
        /// </summary>
        private static T Call<T>(Func<IUIAutomation, T> call)
        {
            var result = default(T);
            var thread = new Thread(() =>
            {
                try { result = call((IUIAutomation)new CUIAutomationClass()); }
                catch (Exception) { result = default(T); }
            }) { IsBackground = true, Name = "Send to memoQ: UI Automation" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            return thread.Join(CallLimit) ? result : default(T);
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
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    }
}
