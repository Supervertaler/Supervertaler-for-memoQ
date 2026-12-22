using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Supervertaler.MemoQ.Core;

namespace Supervertaler.PromptEditor.Grid
{
    /// <summary>
    /// The review grid itself: memoQ's rows, read-only, drawn by hand.
    ///
    /// <para>Virtual: it scrolls by row, as memoQ's own grid does, and measures and
    /// draws only the rows on screen, so 10,000 rows cost what 20 do. A row is as
    /// tall as its longest cell, wrapped, and never taller than the view.</para>
    ///
    /// <para>memoQ's row numbers, locks and statuses show when the rows are memoQ's
    /// own. When only the live view's paragraphs are known they are left out: a
    /// number made up here could name a row memoQ numbers differently.</para>
    ///
    /// <para>Rows are found again by <see cref="GridRow.Key"/>, so new rows keep
    /// the top row and the selection where they were.</para>
    /// </summary>
    internal sealed class GridPanel : Control
    {
        private IList<GridRow> _rows = new GridRow[0];
        private readonly VScrollBar _scroll = new VScrollBar { Dock = DockStyle.Right, Minimum = 0, SmallChange = 1, LargeChange = 1 };
        private string _selected;
        private readonly Dictionary<GridRow, Laid> _laid = new Dictionary<GridRow, Laid>();
        private int _laidWidth = -1;
        private Font _tagFont, _headFont;

        // Where each visible row was drawn, for the mouse.
        private readonly List<KeyValuePair<int, Rectangle>> _drawn = new List<KeyValuePair<int, Rectangle>>();

        private sealed class Laid
        {
            public GridText Source, InMemoQ, Staged, Note;
            public int Height;
        }

        /// <summary>A row asked for in memoQ: double-click or Enter.</summary>
        public event Action<GridRow> GoToRow;

        /// <summary>When true the rows are not known to be current: drawn in grey.</summary>
        public bool Stale { get => _stale; set { _stale = value; Invalidate(); } }
        private bool _stale;

        /// <summary>Shown in the middle when there are no rows.</summary>
        public string EmptyText { get => _empty; set { _empty = value; Invalidate(); } }
        private string _empty = "";

        public GridPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                     | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = SystemColors.Window;
            Controls.Add(_scroll);
            _scroll.ValueChanged += (s, e) => Invalidate();
        }

        public IList<GridRow> Rows => _rows;

        public GridRow SelectedRow
        {
            get { var i = IndexOf(_selected); return i < 0 ? null : _rows[i]; }
        }

        public int TopRow => _scroll.Value;

        /// <summary>
        /// The rows to show. The row at the top and the selected row stay where
        /// they were when they are still there (by key); nothing scrolls by itself.
        /// </summary>
        public void SetRows(IList<GridRow> rows, bool fromTop = false)
        {
            var topKey = !fromTop && _rows.Count > 0 && _scroll.Value < _rows.Count ? _rows[_scroll.Value].Key : null;
            if (fromTop) { _selected = null; _scroll.Value = 0; }
            _rows = rows ?? new GridRow[0];
            _laid.Clear();
            _index = null;
            _numbered = _rows.Count > 0 && _rows[0].Number > 0;
            _lastNumber = _numbered ? _rows[_rows.Count - 1].Number : 0;
            _scroll.Maximum = Math.Max(0, _rows.Count - 1);
            var top = IndexOf(topKey);
            _scroll.Value = top >= 0 ? top : Math.Min(_scroll.Value, _scroll.Maximum);
            if (IndexOf(_selected) < 0) _selected = null;
            Invalidate();
        }

        public void SelectKey(string key, bool show)
        {
            _selected = key;
            var i = IndexOf(key);
            if (show && i >= 0) ShowRow(i);
            Invalidate();
        }

        public void ScrollTo(int row) => _scroll.Value = Math.Max(0, Math.Min(_scroll.Maximum, row));

        /// <summary>Whether row <paramref name="key"/> was wholly on screen when the grid last painted.</summary>
        public bool InView(string key)
        {
            var i = IndexOf(key);
            if (i < 0) return false;
            foreach (var d in _drawn)
                if (d.Key == i) return d.Value.Bottom <= ClientSize.Height;
            return false;
        }

        /// <summary>Scrolls just enough to show row <paramref name="key"/>, if it is there.</summary>
        public void ShowKey(string key)
        {
            var i = IndexOf(key);
            if (i >= 0) ShowRow(i);
        }

        /// <summary>The scroll bar's width while it shows; it hides when every row fits.</summary>
        // Control.Visible reads false while the window is hidden, so the grid keeps its own.
        private bool _scrollShown = true;
        private int ScrollWidth => _scrollShown ? _scroll.Width : 0;

        // Key to index, built on first use after a change: one pass, then lookups.
        private Dictionary<string, int> _index;

        private int IndexOf(string key)
        {
            if (key == null) return -1;
            if (_index == null)
            {
                _index = new Dictionary<string, int>(_rows.Count, StringComparer.Ordinal);
                for (var i = 0; i < _rows.Count; i++)
                    if (_rows[i].Key != null) _index[_rows[i].Key] = i;
            }
            return _index.TryGetValue(key, out var n) ? n : -1;
        }

        // ---- measures, all from the font --------------------------------------

        private int Pad => Dpi.Scale(5);
        private bool _numbered;
        private int _lastNumber;
        private int LockSize => Font.Height * 2 / 3;
        /// <summary>The cursor's bar, the row number and room for a padlock.</summary>
        private int Gutter => !_numbered ? Dpi.Scale(14)
            : Dpi.Scale(8) + LockSize + Dpi.Scale(4) + TextRenderer.MeasureText(Math.Max(100, _lastNumber).ToString(), Font, Size.Empty, TextFormatFlags.NoPadding).Width + Pad;
        private int StatusWidth => _numbered ? TextRenderer.MeasureText("Reviewer 1 confirmed", Font).Width + Pad * 2 : 0;
        private int StateWidth => Math.Max(Dpi.Scale(130), TextRenderer.MeasureText("Changed in memoQ", Font).Width + Dpi.Scale(28));
        private int HeaderHeight => Font.Height + Pad * 2;

        private Font TagFont => _tagFont ?? (_tagFont = new Font(Font.FontFamily, Font.SizeInPoints * 0.85f, FontStyle.Regular, GraphicsUnit.Point));
        private Font HeadFont => _headFont ?? (_headFont = new Font(Font, FontStyle.Bold));

        protected override void OnFontChanged(EventArgs e)
        {
            _tagFont?.Dispose(); _tagFont = null;
            _headFont?.Dispose(); _headFont = null;
            _laid.Clear();
            base.OnFontChanged(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _tagFont?.Dispose(); _headFont?.Dispose(); }
            base.Dispose(disposing);
        }

        /// <summary>The left edge and width of each column: Source, In memoQ now, Staged, State, memoQ status (no width without numbers).</summary>
        private int[] Columns(out int[] widths)
        {
            var inner = ClientSize.Width - ScrollWidth - Gutter;
            var state = StateWidth;
            var status = StatusWidth;
            var text = Math.Max(Dpi.Scale(60), (inner - state - status) / 3);
            widths = new[] { text, text, text, Math.Max(state, inner - status - 3 * text), status };
            var g = Gutter;
            return new[] { g, g + text, g + 2 * text + status, g + 3 * text + status, g + 2 * text };
        }

        private Laid Lay(GridRow row, int[] widths)
        {
            if (_laid.TryGetValue(row, out var l)) return l;
            if (_laid.Count > 4000) _laid.Clear(); // a bound, not a cache policy
            var p = Pad;
            var tagPad = Dpi.Scale(3);
            l = new Laid
            {
                Source = GridText.Layout(row.Source, Font, TagFont, widths[0] - 2 * p, tagPad),
                InMemoQ = GridText.Layout(row.InMemoQ, Font, TagFont, widths[1] - 2 * p, tagPad),
                Staged = GridText.Layout(row.Staged, Font, TagFont, widths[2] - 2 * p, tagPad),
                Note = string.IsNullOrEmpty(row.StateNote) ? null : GridText.Layout(row.StateNote, Font, TagFont, widths[3] - 2 * p - Dpi.Scale(14), tagPad),
            };
            var state = Font.Height + (l.Note == null ? 0 : l.Note.Height + Dpi.Scale(2));
            var h = Math.Max(Math.Max(l.Source.Height, l.InMemoQ.Height), Math.Max(l.Staged.Height, state)) + 2 * p;
            l.Height = Math.Min(h, Math.Max(Font.Height + 2 * p, ClientSize.Height - HeaderHeight));
            _laid[row] = l;
            return l;
        }

        // ---- drawing -------------------------------------------------------------

        private static readonly Color Grid = Color.FromArgb(0xE3, 0xE6, 0xEB);
        private static readonly Color HeaderBack = Color.FromArgb(0xF3, 0xF5, 0xF8);
        private static readonly Color ActiveBack = Color.FromArgb(0xFF, 0xF6, 0xD8);
        private static readonly Color LockedBack = Color.FromArgb(0xEE, 0xEE, 0xEE);
        private static readonly Color LockColour = Color.FromArgb(0x5F, 0x63, 0x68);
        private static readonly Color SelectedBack = Color.FromArgb(0xDC, 0xEA, 0xFB);
        private static readonly Color TagBack = Color.FromArgb(0xEC, 0xE6, 0xF5);
        private static readonly Color TagText = Color.FromArgb(0x5A, 0x3E, 0x8A);

        internal static Color StateColour(RowState s)
        {
            switch (s)
            {
                case RowState.Waiting: return Color.FromArgb(0x1F, 0x6F, 0xC5);
                case RowState.Landed: return Color.FromArgb(0x2E, 0x7D, 0x32);
                case RowState.ChangedInMemoQ: return Color.FromArgb(0x6A, 0x4C, 0x9C);
                case RowState.TagsNotPlaced: return Color.FromArgb(0x8A, 0x5A, 0x00);
                case RowState.NotDelivered: return Color.FromArgb(0xB0, 0x2A, 0x1E);
                default: return SystemColors.GrayText;
            }
        }

        internal static string StateText(RowState s)
        {
            switch (s)
            {
                case RowState.Waiting: return "Waiting";
                case RowState.Landed: return "In memoQ";
                case RowState.ChangedInMemoQ: return "Changed in memoQ";
                case RowState.TagsNotPlaced: return "Tags not placed";
                case RowState.NotDelivered: return "Not delivered";
                default: return "Nothing staged";
            }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            Columns(out var w);
            if (w[0] != _laidWidth) { _laid.Clear(); _laidWidth = w[0]; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var lefts = Columns(out var widths);
            var right = ClientSize.Width - ScrollWidth;
            var p = Pad;
            _drawn.Clear();

            // Header.
            var head = new Rectangle(0, 0, right, HeaderHeight);
            using (var b = new SolidBrush(HeaderBack)) g.FillRectangle(b, head);
            string[] titles = { "Source", "In memoQ now", "Staged", "State", "memoQ status" };
            for (var c = 0; c < (_numbered ? 5 : 4); c++)
                TextRenderer.DrawText(g, titles[c], HeadFont, new Rectangle(lefts[c] + p, 0, widths[c] - 2 * p, head.Height),
                    SystemColors.ControlText, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            using (var pen = new Pen(Grid)) g.DrawLine(pen, 0, head.Bottom - 1, right, head.Bottom - 1);

            if (_rows.Count == 0)
            {
                FitScroll(true);
                TextRenderer.DrawText(g, _empty, Font, new Rectangle(Dpi.Scale(24), head.Bottom, right - Dpi.Scale(48), ClientSize.Height - head.Bottom),
                    SystemColors.GrayText, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                return;
            }

            var y = head.Bottom;
            var fore = _stale ? SystemColors.GrayText : SystemColors.WindowText;
            for (var i = _scroll.Value; i < _rows.Count && y < ClientSize.Height; i++)
            {
                var row = _rows[i];
                var laid = Lay(row, widths);
                var r = new Rectangle(0, y, right, laid.Height);
                _drawn.Add(new KeyValuePair<int, Rectangle>(i, r));

                var selected = row.Key != null && row.Key == _selected;
                var back = selected ? SelectedBack : row.Active ? ActiveBack : row.Locked ? LockedBack : SystemColors.Window;
                using (var b = new SolidBrush(back)) g.FillRectangle(b, r);

                // The gutter: memoQ's cursor, its row number and a padlock.
                if (row.Active)
                    using (var b = new SolidBrush(Ui.Accent))
                        g.FillRectangle(b, 0, y, Dpi.Scale(4), laid.Height);

                if (row.Number > 0)
                {
                    TextRenderer.DrawText(g, row.Number.ToString(), Font, new Rectangle(0, y + p, lefts[0] - p, Font.Height), SystemColors.GrayText,
                        TextFormatFlags.Right | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                    if (row.Locked) DrawLock(g, Dpi.Scale(8), y + p + (Font.Height - LockSize) / 2, LockSize);
                    TextRenderer.DrawText(g, row.Status, Font, new Rectangle(lefts[4] + p, y + p, widths[4] - 2 * p, Font.Height),
                        _stale ? SystemColors.GrayText : fore, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                }

                DrawText(g, laid.Source, lefts[0] + p, y + p, fore);
                // One cell for all the rows of a paragraph whose text memoQ gives as one.
                // Scrolled to the middle of it, the text is shown on the top row, as far as it fits.
                if (!Continues(i)) DrawText(g, laid.InMemoQ, lefts[1] + p, y + p, fore);
                else if (i == _scroll.Value)
                {
                    var first = i;
                    while (first > 0 && Continues(first)) first--;
                    DrawText(g, Lay(_rows[first], widths).InMemoQ, lefts[1] + p, y + p, fore, r.Bottom);
                }
                DrawText(g, laid.Staged, lefts[2] + p, y + p, row.Staged == null ? SystemColors.GrayText : fore);

                // State: a dot in its colour, its name, and the reason below.
                var dot = Dpi.Scale(8);
                var colour = _stale ? SystemColors.GrayText : StateColour(row.State);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(colour))
                    g.FillEllipse(b, lefts[3] + p, y + p + (Font.Height - dot) / 2, dot, dot);
                g.SmoothingMode = SmoothingMode.Default;
                TextRenderer.DrawText(g, StateText(row.State), Font, new Point(lefts[3] + p + dot + Dpi.Scale(6), y + p), colour,
                    TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                if (laid.Note != null)
                    DrawText(g, laid.Note, lefts[3] + p + dot + Dpi.Scale(6), y + p + Font.Height + Dpi.Scale(2), SystemColors.GrayText);

                using (var pen = new Pen(Grid))
                {
                    if (i + 1 < _rows.Count && Continues(i + 1))
                    {
                        g.DrawLine(pen, 0, r.Bottom - 1, lefts[1], r.Bottom - 1);
                        g.DrawLine(pen, lefts[1] + widths[1], r.Bottom - 1, right, r.Bottom - 1);
                    }
                    else g.DrawLine(pen, 0, r.Bottom - 1, right, r.Bottom - 1);
                    for (var c = _numbered ? 0 : 1; c < 5; c++) g.DrawLine(pen, lefts[c], y, lefts[c], r.Bottom - 1);
                }
                if (selected && Focused) ControlPaint.DrawFocusRectangle(g, new Rectangle(r.X + 1, r.Y, r.Width - 2, r.Height - 1));
                y += laid.Height;
            }

            using (var pen = new Pen(Grid))
                for (var c = _numbered ? 0 : 1; c < 5; c++) g.DrawLine(pen, lefts[c], head.Top, lefts[c], head.Bottom - 1);

            // How many rows fit, for Page Up and Page Down and the scroll bar's page.
            _scroll.LargeChange = Math.Max(1, _drawn.Count - 1);
            _scroll.Maximum = Math.Max(0, _rows.Count - 1 + _scroll.LargeChange - 1);

            // Every row on screen from the first: nothing to scroll, so no scroll bar.
            // Stable: hidden, the columns are wider and the rows no taller.
            FitScroll(_scroll.Value == 0 && _drawn.Count == _rows.Count && y <= ClientSize.Height);
        }

        /// <summary>A small padlock, drawn so it needs no icon font and scales with the text.</summary>
        private static void DrawLock(Graphics g, int x, int y, int size)
        {
            var body = new Rectangle(x, y + size * 4 / 10, size, size - size * 4 / 10);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(LockColour, Math.Max(1f, size / 7f)))
                g.DrawArc(pen, x + size * 0.2f, y + pen.Width / 2, size * 0.6f, size * 0.8f, 180, 180);
            g.SmoothingMode = SmoothingMode.Default;
            using (var b = new SolidBrush(LockColour)) g.FillRectangle(b, body);
        }

        /// <summary>Whether row <paramref name="i"/> has its memoQ text in the cell above: a later row of the same paragraph.</summary>
        internal bool Continues(int i) => _rows[i].InMemoQShared && string.IsNullOrEmpty(_rows[i].InMemoQ);

        private void FitScroll(bool allFit)
        {
            if (_scrollShown != allFit) return;
            _scrollShown = !allFit;
            _scroll.Visible = _scrollShown;
            _laid.Clear();
            Invalidate();
        }

        internal bool ScrollBarShown => _scrollShown;

        private void DrawText(Graphics g, GridText t, int x, int y, Color fore, int bottom = int.MaxValue)
        {
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            foreach (var piece in t.Pieces)
            {
                var b = piece.Bounds;
                b.Offset(x, y);
                if (b.Top > ClientSize.Height || b.Bottom > bottom) break;
                if (!piece.Tag) { TextRenderer.DrawText(g, piece.Text, Font, b.Location, fore, flags); continue; }

                var chip = new Rectangle(b.X, b.Y + Dpi.Scale(2), b.Width, b.Height - Dpi.Scale(4));
                using (var back = new SolidBrush(TagBack)) g.FillRectangle(back, chip);
                TextRenderer.DrawText(g, piece.Text, piece.Text == "\u21B5" ? Font : TagFont, chip, _stale ? SystemColors.GrayText : TagText,
                    flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        // ---- mouse and keys --------------------------------------------------------

        private int RowAt(Point pt)
        {
            foreach (var d in _drawn) if (d.Value.Contains(pt)) return d.Key;
            return -1;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            var i = RowAt(e.Location);
            if (i >= 0) { _selected = _rows[i].Key; Invalidate(); }
            base.OnMouseDown(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            var i = RowAt(e.Location);
            if (i >= 0) GoToRow?.Invoke(_rows[i]);
            base.OnMouseDoubleClick(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var lines = Math.Max(1, SystemInformation.MouseWheelScrollLines);
            ScrollTo(_scroll.Value - Math.Sign(e.Delta) * lines);
            base.OnMouseWheel(e);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Up: case Keys.Down: case Keys.PageUp: case Keys.PageDown: case Keys.Home: case Keys.End: case Keys.Enter: return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (_rows.Count == 0) { base.OnKeyDown(e); return; }
            var i = Math.Max(0, IndexOf(_selected));
            var page = Math.Max(1, _drawn.Count - 1);
            switch (e.KeyCode)
            {
                case Keys.Up: i--; break;
                case Keys.Down: i = _selected == null ? 0 : i + 1; break;
                case Keys.PageUp: i -= page; break;
                case Keys.PageDown: i += page; break;
                case Keys.Home: i = 0; break;
                case Keys.End: i = _rows.Count - 1; break;
                case Keys.Enter:
                    if (SelectedRow != null) GoToRow?.Invoke(SelectedRow);
                    e.Handled = true;
                    return;
                default: base.OnKeyDown(e); return;
            }
            i = Math.Max(0, Math.Min(_rows.Count - 1, i));
            _selected = _rows[i].Key;
            ShowRow(i);
            Invalidate();
            e.Handled = true;
        }

        /// <summary>Scrolls just enough to show row <paramref name="i"/>.</summary>
        private void ShowRow(int i)
        {
            if (i < _scroll.Value) { ScrollTo(i); return; }
            // Below the last whole row drawn: bring it to the bottom, measured upwards.
            Columns(out var widths);
            var room = ClientSize.Height - HeaderHeight;
            var top = i;
            var used = Lay(_rows[i], widths).Height;
            while (top > 0 && used + Lay(_rows[top - 1], widths).Height <= room) { top--; used += Lay(_rows[top], widths).Height; }
            if (top > _scroll.Value) ScrollTo(top);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }
}
