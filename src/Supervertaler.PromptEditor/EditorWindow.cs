using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// A second start with <c>--chat</c> (the Start menu's "Supervertaler Chat")
    /// while the editor is already open: bring that editor to the front and tell it
    /// to show its chat. Looks only at other processes of this same program.
    ///
    /// <para>The second process brings the window forward itself because Windows
    /// lets the program the user just started take the foreground, and would refuse
    /// the editor doing it in answer to a message.</para>
    /// </summary>
    internal static class EditorWindow
    {
        /// <summary>The message the editor answers by showing its chat (MainForm.WndProc).</summary>
        internal static readonly int ShowChatMessage = RegisterWindowMessage("Supervertaler.memoQ.Editor.ShowChat");

        private const int SW_RESTORE = 9;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        /// <summary>True when an open editor was found and asked; false leaves the caller to say so.</summary>
        internal static bool ShowChat()
        {
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                using (p)
                {
                    if (p.Id == me.Id) continue;
                    IntPtr h;
                    try { h = p.MainWindowHandle; }
                    catch (InvalidOperationException) { continue; } // it exited meanwhile
                    if (h == IntPtr.Zero) continue;
                    if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
                    SetForegroundWindow(h);
                    return PostMessage(h, ShowChatMessage, IntPtr.Zero, IntPtr.Zero);
                }
            }
            return false;
        }
    }
}
