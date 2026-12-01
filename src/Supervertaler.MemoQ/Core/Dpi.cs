using System;
using System.Drawing;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// The screen's real DPI, for the add-in's dialogs and the editor alike (the
    /// editor compiles this file through a link).
    ///
    /// <para>Not <c>Control.DeviceDpi</c>: on .NET Framework 4.8 it answers 96
    /// unless the application's config opts into WinForms' per-monitor DPI
    /// support, which neither memoQ nor the editor does. At 250% that drew the
    /// editor's icons at a third of their size and opened its prompt list at a
    /// sliver (2026-12-01, the second laptop). Both processes are system-DPI
    /// aware, so the desktop's DPI is the one every window of theirs is laid out
    /// at.</para>
    /// </summary>
    internal static class Dpi
    {
        private static int _system;

        /// <summary>The system DPI: 96 at 100%, 240 at 250%. Never below 96.</summary>
        public static int System
        {
            get
            {
                if (_system == 0)
                {
                    var dpi = 96;
                    try
                    {
                        using (var g = Graphics.FromHwnd(IntPtr.Zero))
                            dpi = (int)Math.Round(g.DpiX);
                    }
                    catch
                    {
                        // No desktop to ask (a service, a harness): 100%.
                    }
                    _system = Math.Max(96, dpi);
                }
                return _system;
            }
        }

        /// <summary>A size designed at 100%, in pixels at this screen's scale.</summary>
        public static int Scale(int logical) => (int)Math.Round(logical * System / 96.0);

        /// <summary>Pixels at this screen's scale, back to their size at 100%.</summary>
        public static int ToLogical(int pixels) => (int)Math.Round(pixels * 96.0 / System);
    }
}
