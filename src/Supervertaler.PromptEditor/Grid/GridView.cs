using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using Supervertaler.MemoQ.Core;

namespace Supervertaler.PromptEditor.Grid
{
    /// <summary>
    /// The grid with its frame: a line naming the document and whether the rows
    /// are live, a banner when they may not be, and Pop out.
    /// </summary>
    internal sealed class GridView : Panel
    {
        /// <summary>What the live link says about the rows on show.</summary>
        internal enum Link
        {
            /// <summary>Rows are memoQ's, as of now.</summary>
            Live,
            /// <summary>The preview tool stopped answering: the rows are the last known.</summary>
            Disconnected,
            /// <summary>memoQ is not running: no rows.</summary>
            MemoQClosed,
            /// <summary>Never connected, or no document open: no rows.</summary>
            NoDocument,
        }

        public readonly GridPanel Grid = new GridPanel { Dock = DockStyle.Fill };
        private readonly Label _title = new Label { AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false };
        private readonly Label _counts = new Label { AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false, ForeColor = SystemColors.GrayText };
        private readonly Button _popOut = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Right, FlatStyle = FlatStyle.System };
        private readonly Label _banner = new Label { Dock = DockStyle.Top, AutoSize = false, Visible = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };

        public event EventHandler PopOutClicked;

        public GridView()
        {
            BackColor = SystemColors.Window;
            var pad = Dpi.Scale(6);

            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3, RowCount = 1, BackColor = Ui.Chrome, Padding = new Padding(pad, pad / 2, pad, pad / 2)
            };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.Controls.Add(_title, 0, 0);
            bar.Controls.Add(_counts, 1, 0);
            bar.Controls.Add(_popOut, 2, 0);
            _title.Font = new Font(Ui.Default, FontStyle.Bold);
            _title.Margin = new Padding(0, 0, Dpi.Scale(10), 0);
            _popOut.Text = "Pop out";
            _popOut.Click += (s, e) => PopOutClicked?.Invoke(this, EventArgs.Empty);

            _banner.Padding = new Padding(pad, 0, pad, 0);
            _banner.BackColor = Color.FromArgb(0xFF, 0xF1, 0xD6);
            _banner.ForeColor = Ui.Caution;

            Controls.Add(Grid);
            Controls.Add(_banner);
            Controls.Add(bar);
            Display(Link.NoDocument, null, null);
        }

        public bool PoppedOut { set => _popOut.Text = value ? "Put back" : "Pop out"; }

        /// <summary>
        /// Shows <paramref name="rows"/> of <paramref name="document"/>, as the live
        /// link stands. Rows that are not live are never drawn as if they were:
        /// disconnected, they are greyed under a banner; with memoQ closed or no
        /// document, there are none.
        /// </summary>
        public void Display(Link link, string document, IList<GridRow> rows, DateTime? lastUpdate = null)
        {
            // Visible reads false while the window is hidden, so whether the banner
            // shows is decided here, not read back from it.
            var banner = link == Link.Disconnected;
            switch (link)
            {
                case Link.Live:
                    _banner.Visible = false;
                    Grid.Stale = false;
                    Grid.SetRows(rows);
                    break;
                case Link.Disconnected:
                    _banner.Text = "Not connected to memoQ's live document view, so these rows may be out of date"
                                   + (lastUpdate.HasValue ? " (last updated " + lastUpdate.Value.ToLocalTime().ToString("HH:mm") + ")" : "")
                                   + ". They update again when it reconnects.";
                    _banner.Visible = true;
                    Grid.Stale = true;
                    Grid.SetRows(rows);
                    break;
                case Link.MemoQClosed:
                    _banner.Visible = false;
                    Grid.EmptyText = "memoQ is not running. Open a document in memoQ to see its rows here.";
                    Grid.SetRows(null);
                    break;
                default:
                    _banner.Visible = false;
                    Grid.EmptyText = "No document from memoQ yet. Open a document in memoQ, with Supervertaler's preview tool connected, to see its rows here.";
                    Grid.SetRows(null);
                    break;
            }
            _banner.Height = banner ? Font.Height * 2 : 0;
            _title.Text = link == Link.Live || link == Link.Disconnected ? document ?? "" : "Grid";
            _counts.Text = Counts(link, Grid.Rows);
        }

        private static string Counts(Link link, IList<GridRow> rows)
        {
            if (link != Link.Live && link != Link.Disconnected) return "";
            int staged = 0, landed = 0, waiting = 0, problems = 0;
            foreach (var r in rows)
            {
                if (r.State == RowState.NothingStaged) continue;
                staged++;
                if (r.State == RowState.Landed) landed++;
                else if (r.State == RowState.Waiting) waiting++;
                else if (r.State == RowState.TagsNotPlaced || r.State == RowState.NotDelivered) problems++;
            }
            var text = rows.Count.ToString("N0") + (rows.Count == 1 ? " row" : " rows") + ", " + staged.ToString("N0") + " staged: "
                       + landed.ToString("N0") + " in memoQ, " + waiting.ToString("N0") + " waiting";
            if (problems > 0) text += ", " + problems.ToString("N0") + " to check";
            return text + (link == Link.Live ? " \u2013 live" : "");
        }
    }

    /// <summary>The grid in a window of its own, as the chat's Pop out does.</summary>
    internal sealed class GridPopout : Form
    {
        internal const string WindowTitle = "Supervertaler Grid";
        private readonly Action _putBack;

        public GridPopout(Action putBack)
        {
            _putBack = putBack;
            Font = Ui.Default;
            AutoScaleMode = AutoScaleMode.None;
            Text = WindowTitle;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(Dpi.Scale(1100), Dpi.Scale(700));
            MinimumSize = new Size(Dpi.Scale(500), Dpi.Scale(300));
            AppIcon.Apply(this);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (Controls.Count > 0) _putBack();
            base.OnFormClosing(e);
        }
    }
}
