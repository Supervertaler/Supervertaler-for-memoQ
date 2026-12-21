using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace Supervertaler.PromptEditor.Send
{
    /// <summary>
    /// A small notice above memoQ while Send to memoQ works, so the translator
    /// can see it is working and knows not to click: memoQ's dialogues sit
    /// untouched for a few seconds each, which looks like nothing happening.
    /// It never takes the focus (that would pull memoQ's dialogue out of the
    /// front), and it is topmost through its window style: Form.TopMost is
    /// applied on activation, which a window shown without activation never
    /// gets (the plugin's LocalProgress notice learned this on 13 October 2026).
    /// </summary>
    internal sealed class SendStatusWindow : Form
    {
        private const int WS_EX_TOPMOST = 0x00000008, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000;

        private readonly Label _step;

        internal SendStatusWindow()
        {
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ControlBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Supervertaler";
            AutoScaleMode = AutoScaleMode.None;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(Font.Height / 2);

            var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, RowCount = 2, Dock = DockStyle.Fill };
            layout.Controls.Add(new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                Text = "Working in memoQ \u2013 please don't click in memoQ until this closes.",
            }, 0, 0);
            _step = new Label { AutoSize = true, Text = "Starting...", Margin = new Padding(3, Font.Height / 2, 3, 3) };
            layout.Controls.Add(_step, 0, 1);
            Controls.Add(layout);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        internal void SetStep(string line) => _step.Text = line;

        /// <summary>Shows it in the bottom-right corner of the screen memoQ is on.</summary>
        internal void ShowNearMemoQ()
        {
            var screen = Screen.PrimaryScreen;
            try
            {
                foreach (var p in Process.GetProcessesByName("MemoQ"))
                    using (p)
                        if (p.MainWindowHandle != IntPtr.Zero) screen = Screen.FromHandle(p.MainWindowHandle);
            }
            catch (Exception) { /* the primary screen, then */ }

            CreateControl();
            var size = GetPreferredSize(Size.Empty);
            var area = screen.WorkingArea;
            var margin = Font.Height;
            Location = new Point(area.Right - size.Width - margin, area.Bottom - size.Height - margin);
            Show();
        }
    }
}
