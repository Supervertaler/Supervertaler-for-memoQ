using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// Brings an already open Supervertaler Chat to the front, for a second start
    /// (the Start menu, the editor's menu, later a shortcut in memoQ). Looks only at
    /// processes of this same program, by the window title.
    /// </summary>
    internal static class ChatWindowFinder
    {
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);

        internal static void BringToFront(string title)
        {
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                using (p)
                {
                    if (p.Id == me.Id) continue;
                    IntPtr h;
                    try
                    {
                        if (!p.MainWindowTitle.StartsWith(title, StringComparison.Ordinal)) continue;
                        h = p.MainWindowHandle;
                    }
                    catch (InvalidOperationException) { continue; } // it exited meanwhile
                    if (h == IntPtr.Zero) continue;
                    if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
                    SetForegroundWindow(h);
                    return;
                }
            }
        }
    }
}
