using System;
using System.Drawing;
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

        /// <summary>True when the middle column shows the grid.</summary>
        internal bool GridShown { get; private set; }

        private Control BuildMiddle(Control promptPane)
        {
            _promptPane = promptPane;
            var host = new Panel { Dock = DockStyle.Fill };

            _grid = new GridView { Dock = DockStyle.Fill, Visible = false };
            _grid.PopOutClicked += (s, e) => { if (_gridPopout == null) PopOutGrid(); else PutGridBack(closeWindow: true); };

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

            host.Controls.Add(promptPane);
            host.Controls.Add(_grid);
            host.Controls.Add(_gridAway);
            host.Controls.Add(_middleTabs);
            return host;
        }

        internal void ShowGrid(bool grid)
        {
            GridShown = grid;
            _tabMiddlePrompt.Checked = !grid;
            _tabMiddleGrid.Checked = grid;
            _promptPane.Visible = !grid;
            _grid.Visible = grid && _gridPopout == null;
            _gridAway.Visible = grid && _gridPopout != null;
        }

        internal GridView GridViewForTests => _grid;
        internal GridPopout GridPopoutForTests => _gridPopout;

        internal void PopOutGrid()
        {
            if (_gridPopout != null) return;
            var parent = _grid.Parent;
            parent.Controls.Remove(_grid);
            _gridPopout = new GridPopout(() => PutGridBack(closeWindow: false));
            var screen = Screen.FromControl(this).WorkingArea;
            _gridPopout.Location = new Point(Math.Max(screen.Left, Right - _gridPopout.Width), Math.Max(screen.Top, Top + Dpi.Scale(40)));
            _grid.Visible = true;
            _grid.PoppedOut = true;
            _gridPopout.Controls.Add(_grid);
            _gridPopout.Show(this);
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
            _grid.SendToBack();
            _promptPane.SendToBack();
            if (closeWindow) pop.Close();
            ShowGrid(true);
        }
    }
}
