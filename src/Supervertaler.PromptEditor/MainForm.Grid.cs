using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Supervertaler.MemoQ.Core;
using Supervertaler.PromptEditor.Grid;

namespace Supervertaler.PromptEditor
{
    // The review grid in the middle column: a switch between Prompt and Grid at
    // the top, and Pop out, which moves the grid into a window of its own.
    internal sealed partial class MainForm
    {
        private ToolStrip _middleTabs;
        private ToolStripButton _tabMiddlePrompt, _tabMiddleGrid;
        private Control _promptPane;
        private GridView _grid;
        private GridPopout _gridPopout;
        private Label _gridAway;
        private GridFeed _gridFeed;
        private long _gridSeq;
        private string _gridActive, _gridDocument;

        /// <summary>How long the last refresh took on the UI thread, in milliseconds (for tests and the log).</summary>
        internal long GridApplyMs { get; private set; }

        /// <summary>True when the middle column shows the grid.</summary>
        internal bool GridShown { get; private set; }

        private Control BuildMiddle(Control promptPane)
        {
            _promptPane = promptPane;
            var host = new Panel { Dock = DockStyle.Fill };

            _grid = new GridView { Dock = DockStyle.Fill, Visible = false };
            _grid.PopOutClicked += (s, e) => { if (_gridPopout == null) PopOutGrid(); else PutGridBack(closeWindow: true); };
            _grid.Grid.GoToRow += GoToInMemoQ;
            FormClosed += (s, e) => _gridFeed?.Dispose();

            _gridAway = new Label
            {
                Dock = DockStyle.Fill, Visible = false, TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = SystemColors.GrayText, BackColor = SystemColors.Window,
                Text = "The grid is in its own window. Close that window to put it back here."
            };

            _middleTabs = new ToolStrip
            {
                Dock = DockStyle.Top,
                GripStyle = ToolStripGripStyle.Hidden,
                RenderMode = ToolStripRenderMode.System,
                BackColor = Ui.Chrome,
                Padding = new Padding(6, 2, 6, 2)
            };
            _tabMiddlePrompt = new ToolStripButton("Prompt") { Checked = true };
            _tabMiddleGrid = new ToolStripButton("Grid");
            _tabMiddlePrompt.Click += (s, e) => ShowGrid(false);
            _tabMiddleGrid.Click += (s, e) => ShowGrid(true);
            _middleTabs.Items.Add(_tabMiddlePrompt);
            _middleTabs.Items.Add(_tabMiddleGrid);

            // What is shown and hidden sits in a panel of its own. WinForms can
            // re-sort a pane when it is first shown, and docking goes by that
            // order: beside the strip, the grid went under it and lost its title
            // line and Pop out. The strip and this panel are never hidden.
            var panes = new Panel { Dock = DockStyle.Fill };
            panes.Controls.Add(promptPane);
            panes.Controls.Add(_grid);
            panes.Controls.Add(_gridAway);

            host.Controls.Add(panes);
            host.Controls.Add(_middleTabs);
            return host;
        }

        internal void ShowGrid(bool grid)
        {
            GridShown = grid;
            _tabMiddlePrompt.Checked = !grid;
            _tabMiddleGrid.Checked = grid;
            _promptPane.Visible = !grid;
            // In its own window it always shows, whatever the middle column shows.
            _grid.Visible = grid || _gridPopout != null;
            _gridAway.Visible = grid && _gridPopout != null;

            // Narrow, the middle column is one tab beside Chat: named after what it shows.
            if (_tabPrompt != null) _tabPrompt.Text = grid && _gridPopout == null ? "Grid" : "Prompt";
            FeedGrid();
        }

        /// <summary>Asks memoQ for rows only while the grid can be seen: in the middle column or in its own window.</summary>
        private void FeedGrid()
        {
            var wanted = (GridShown && _gridPopout == null) || _gridPopout != null;
            if (wanted && _gridFeed == null)
                _gridFeed = new GridFeed(GridFeed.BridgeFetch(), DeliverGrid);
            if (_gridFeed != null) _gridFeed.Enabled = wanted;
        }

        // On the feed's thread: hand the snapshot to the UI thread, unless the window has gone.
        private void DeliverGrid(GridSnapshot s)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((Action)(() => ApplyGrid(s))); }
            catch (InvalidOperationException) { } // closing (ObjectDisposedException is one too)
        }

        /// <summary>
        /// Shows a snapshot. One older than what is on screen is dropped. The
        /// grid follows memoQ's cursor only when its row was in view, so someone
        /// reading elsewhere is never moved.
        /// </summary>
        internal void ApplyGrid(GridSnapshot s)
        {
            if (s == null || s.Seq <= _gridSeq || _grid.IsDisposed) return;
            var sw = Stopwatch.StartNew();
            _gridSeq = s.Seq;

            var switched = s.DocumentKey != null && s.DocumentKey != _gridDocument;
            var follow = s.ActiveKey != null && s.ActiveKey != _gridActive
                         && (_gridActive == null || switched || _grid.Grid.InView(_gridActive));

            _grid.Display(s.Link, s.Document, s.Rows, s.LastUpdate, s.DocumentKey, s.Error, s.Paragraphs);
            if (follow) _grid.Grid.ShowKey(s.ActiveKey);
            if (s.DocumentKey != null) _gridDocument = s.DocumentKey;
            _gridActive = s.Link == GridView.Link.Live || s.Link == GridView.Link.Disconnected ? s.ActiveKey : null;
            GridApplyMs = sw.ElapsedMilliseconds;
        }

        /// <summary>Double-click or Enter: memoQ moves there. Away from the UI thread; a failure says so in the status bar.</summary>
        private void GoToInMemoQ(GridRow row)
        {
            if (row == null) return;
            if (row.PartId == null) { _status.Text = "This row was not found in memoQ's live view, so memoQ cannot be moved to it."; return; }
            _status.Text = "Moving memoQ to the row...";
            Task.Run(() =>
            {
                string problem = null;
                try
                {
                    using (var client = MemoQBridgeClient.TryConnect(out var reason, TimeSpan.FromSeconds(15)))
                    {
                        if (client == null) problem = reason;
                        else client.GoTo(row.PartId, row.SourceStart, row.SourceLength);
                    }
                }
                catch (Exception e) { problem = e.Message; }
                _gridFeed?.Wake();
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke((Action)(() => _status.Text = problem == null
                        ? "memoQ moved to the row."
                        : "memoQ could not be moved to the row: " + problem));
                }
                catch (InvalidOperationException) { }
            });
        }

        internal GridView GridViewForTests => _grid;
        internal GridPopout GridPopoutForTests => _gridPopout;

        internal void PopOutGrid()
        {
            if (_gridPopout != null) return;
            var pop = new GridPopout(() => PutGridBack(closeWindow: false));
            var screen = Screen.FromControl(this).WorkingArea;
            pop.Location = new Point(Math.Max(screen.Left, Right - pop.Width), Math.Max(screen.Top, Top + Dpi.Scale(40)));
            MoveGridTo(pop);
            pop.Show(this);
        }

        /// <summary>Pop out without showing the window, so a test can do it unseen.</summary>
        internal void MoveGridTo(GridPopout pop)
        {
            _grid.Parent.Controls.Remove(_grid);
            _gridPopout = pop;
            _grid.PoppedOut = true;
            pop.Controls.Add(_grid);
            ShowGrid(false);
        }

        internal void PutGridBack(bool closeWindow)
        {
            if (_gridPopout == null) return;
            var pop = _gridPopout;
            pop.Controls.Remove(_grid);
            _gridPopout = null;
            _grid.PoppedOut = false;
            _promptPane.Parent.Controls.Add(_grid);
            if (closeWindow) pop.Close();
            ShowGrid(true);
        }
    }
}
