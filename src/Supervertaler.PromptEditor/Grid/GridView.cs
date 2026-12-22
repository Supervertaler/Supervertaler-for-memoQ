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
            /// <summary>memoQ's add-in answered with an error: the rows are the last known.</summary>
            Error,
        }

        private string _documentKey;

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
        public void Display(Link link, string document, IList<GridRow> rows, DateTime? lastUpdate = null,
            string documentKey = null, string error = null, bool paragraphs = false)
        {
            // Visible reads false while the window is hidden, so whether the banner
            // shows is decided here, not read back from it.
            var banner = link == Link.Disconnected || link == Link.Error || (link == Link.Live && paragraphs);

            // Another document: its rows start at the top, with nothing selected.
            var fromTop = documentKey != null && _documentKey != null && documentKey != _documentKey;
            if (documentKey != null) _documentKey = documentKey;
            switch (link)
            {
                case Link.Live:
                    _banner.Text = "memoQ's own segments cannot be read at the moment, so this shows its paragraphs, without segment numbers, statuses or locks.";
                    _banner.Visible = paragraphs;
                    Grid.Stale = false;
                    Grid.SetRows(rows, fromTop);
                    break;
                case Link.Error:
                    _banner.Text = "memoQ's Supervertaler add-in could not give the rows (" + (error ?? "no reason given")
                                   + "), so these may be out of date. Trying again.";
                    _banner.Visible = true;
                    Grid.Stale = true;
                    Grid.SetRows(rows, fromTop);
                    break;
                case Link.Disconnected:
                    _banner.Text = "Not connected to memoQ's live document view, so these rows may be out of date"
                                   + (lastUpdate.HasValue ? " (last updated " + lastUpdate.Value.ToLocalTime().ToString("HH:mm") + ")" : "")
                                   + ". They update again when it reconnects.";
                    _banner.Visible = true;
                    Grid.Stale = true;
                    Grid.SetRows(rows, fromTop);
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
            if (link == Link.MemoQClosed || link == Link.NoDocument) _documentKey = null;
            _title.Text = link == Link.Live || link == Link.Disconnected || link == Link.Error ? document ?? "" : "Grid";
            _counts.Text = Counts(link, Grid.Rows);
        }

        /// <summary>
        /// Staged rows by what became of them. Every staged row is in exactly one
        /// of in memoQ, waiting, changed and to check; a state added later must
        /// be given a place here (grid-test checks every state).
        /// </summary>
        internal static int[] Tally(IList<GridRow> rows)
        {
            int staged = 0, landed = 0, waiting = 0, changed = 0, check = 0;
            foreach (var r in rows)
            {
                if (r.State == RowState.NothingStaged) continue;
                staged++;
                switch (r.State)
                {
                    case RowState.Landed: landed++; break;
                    case RowState.Waiting: waiting++; break;
                    case RowState.ChangedInMemoQ: changed++; break;
                    case RowState.TagsNotPlaced: case RowState.NotDelivered: check++; break;
                }
            }
            return new[] { staged, landed, waiting, changed, check };
        }

        internal static string Counts(Link link, IList<GridRow> rows)
        {
            if (link != Link.Live && link != Link.Disconnected && link != Link.Error) return "";
            var t = Tally(rows);
            var text = rows.Count.ToString("N0") + (rows.Count == 1 ? " row" : " rows") + ", " + t[0].ToString("N0") + " staged";
            if (t[0] > 0)
            {
                var parts = new List<string> { t[1].ToString("N0") + " in memoQ" };
                if (t[2] > 0) parts.Add(t[2].ToString("N0") + " waiting");
                if (t[3] > 0) parts.Add(t[3].ToString("N0") + " changed in memoQ");
                if (t[4] > 0) parts.Add(t[4].ToString("N0") + " to check");
                text += ": " + string.Join(", ", parts);
            }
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
