using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Supervertaler.MemoQ.Core;

namespace Supervertaler.MemoQ.Settings
{
    /// <summary>
    /// The settings dialogues' layout: a caption column and a field column, laid
    /// out by WinForms from the font, with nothing placed in pixels.
    ///
    /// <para>Both settings dialogues used to place every control at a pixel
    /// offset written for 100% and rely on <c>AutoScaleMode.Dpi</c> to scale the
    /// offsets. It never did: measured 2026-12-19 in a DPI-aware process at 250%,
    /// the text came out at 250% and every position, height and row step at
    /// 100%, so captions overlapped the row below, buttons were cut in half and
    /// tick boxes sat on top of each other. memoQ is DPI-aware
    /// (<c>SetProcessDPIAware</c>), and so is the Supervertaler for memoQ window
    /// (its manifest), so Windows does not stretch either.</para>
    ///
    /// <para>So nothing here is scaled by WinForms (<c>AutoScaleMode.None</c>):
    /// every size comes from the font, which is already at the screen's scale,
    /// and the few fixed numbers (widths, gaps) go through <see cref="Dpi.Scale"/>,
    /// which asks the screen itself - WinForms' own <c>DeviceDpi</c> answers 96
    /// in both processes. The dialogue is sized from its content and kept inside
    /// the screen's working area; content taller than that scrolls.</para>
    /// </summary>
    internal sealed class DialogLayout
    {
        /// <summary>Marks a label that wraps at the width its cell gives it.</summary>
        private const string WrapTag = "wrap";

        private readonly Form _form;
        private readonly int _minFieldWidth;
        private readonly TableLayoutPanel _root;
        private readonly Panel _scroller;
        private readonly List<KeyValuePair<Label, string[]>> _reserved = new List<KeyValuePair<Label, string[]>>();

        /// <summary>The caption and field columns.</summary>
        public TableLayoutPanel Grid { get; }

        /// <summary>The button row under the scrolling part.</summary>
        public TableLayoutPanel Buttons { get; }

        /// <param name="minFieldWidth">The field column's width at 100%; wider when a tick box needs it.</param>
        public DialogLayout(Form form, int minFieldWidth)
        {
            _form = form;
            _minFieldWidth = minFieldWidth;

            form.AutoScaleMode = AutoScaleMode.None;
            form.SuspendLayout();

            Grid = new TableLayoutPanel
            {
                ColumnCount = 2,
                RowCount = 0,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Location = Point.Empty,
                Margin = Padding.Empty
            };
            Grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Dpi.Scale(minFieldWidth)));

            _scroller = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            _scroller.Controls.Add(Grid);

            Buttons = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                RowCount = 1,
                ColumnCount = 0,
                Margin = new Padding(0, Dpi.Scale(8), 0, 0)
            };
            Buttons.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(Dpi.Scale(10))
            };
            _root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            _root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _root.Controls.Add(_scroller, 0, 0);
            _root.Controls.Add(Buttons, 0, 1);
            form.Controls.Add(_root);
        }

        // ── building ──────────────────────────────────────────────────────

        /// <summary>A row: a caption (or none) and the control beside it.</summary>
        public T Row<T>(string caption, T field) where T : Control
        {
            var row = Grid.RowCount++;
            Grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (caption != null)
            {
                Grid.Controls.Add(new Label
                {
                    Text = caption,
                    AutoSize = true,
                    Anchor = AnchorStyles.Left | AnchorStyles.Top,
                    // Down to where the text of a box beside it starts.
                    Margin = new Padding(0, Dpi.Scale(6), Dpi.Scale(12), 0)
                }, 0, row);
            }

            // A box stretches across the column; a tick box or button keeps its size.
            if (field is TextBoxBase || field is ComboBox || field is TableLayoutPanel || field is Label)
                field.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            else
                field.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            Grid.Controls.Add(field, 1, row);
            return field;
        }

        /// <summary>A row of its own for a control indented under the one above.</summary>
        public T Indented<T>(T field) where T : Control
        {
            Row(null, field);
            field.Margin = new Padding(field.Margin.Left + Dpi.Scale(18), field.Margin.Top, field.Margin.Right, field.Margin.Bottom);
            return field;
        }

        /// <summary>A grey note that wraps at the width it is given.</summary>
        public static Label Hint(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Tag = WrapTag,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(Dpi.Scale(3), 0, Dpi.Scale(3), Dpi.Scale(6))
            };
        }

        /// <summary>Makes a label of the caller's own wrap like a <see cref="Hint"/>.</summary>
        public static void Wrap(Label label)
        {
            label.AutoSize = true;
            label.Tag = WrapTag;
        }

        /// <summary>
        /// One line, cut with an ellipsis. For notes rewritten at runtime with
        /// whatever a provider says, which must not reflow the dialogue.
        /// </summary>
        public static Label Line(Color colour)
        {
            return new Label
            {
                AutoSize = false,
                AutoEllipsis = true,
                ForeColor = colour,
                Margin = new Padding(Dpi.Scale(3), 0, Dpi.Scale(3), Dpi.Scale(4))
            };
        }

        /// <summary>
        /// Two controls side by side in one cell: <paramref name="left"/> at its
        /// own size, <paramref name="right"/> taking the rest (a box) or its own
        /// size and wrapping (a note).
        /// </summary>
        public static TableLayoutPanel Pair(Control left, Control right, bool rightKeepsItsSize = false)
        {
            var pair = new TableLayoutPanel
            {
                ColumnCount = 2,
                RowCount = 1,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = Padding.Empty
            };
            pair.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pair.ColumnStyles.Add(rightKeepsItsSize ? new ColumnStyle(SizeType.AutoSize) : new ColumnStyle(SizeType.Percent, 100));
            pair.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            left.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            right.Anchor = rightKeepsItsSize
                ? AnchorStyles.Left | AnchorStyles.Top
                : AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            pair.Controls.Add(left, 0, 0);
            pair.Controls.Add(right, 1, 0);
            return pair;
        }

        /// <summary>A button sized to its text, never narrower than the usual 85 (at 100%).</summary>
        public static Button Button(string text, int minWidth = 85)
        {
            return new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(Dpi.Scale(minWidth), 0),
                Padding = new Padding(Dpi.Scale(4), 0, Dpi.Scale(4), 0)
            };
        }

        /// <summary>
        /// A control in the button row: <paramref name="fill"/> takes the spare
        /// width (one control at most), the others their own.
        /// </summary>
        public T Bottom<T>(T control, bool fill = false) where T : Control
        {
            var column = Buttons.ColumnCount++;
            Buttons.ColumnStyles.Add(fill ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
            control.Anchor = fill ? AnchorStyles.Left | AnchorStyles.Right : AnchorStyles.Left;
            Buttons.Controls.Add(control, column, 0);
            return control;
        }

        /// <summary>
        /// Keeps room under a note for the longest of these texts, so a message
        /// that appears later (a key that cannot be read, a failed test) is read
        /// in full without changing the dialogue's size.
        /// </summary>
        public void Reserve(Label label, params string[] texts)
        {
            if (texts == null || texts.Length == 0) return;
            _reserved.Add(new KeyValuePair<Label, string[]>(label, texts));
        }

        // ── fitting ───────────────────────────────────────────────────────

        private static bool IsWrapping(Control c) => c is Label && Equals(c.Tag, WrapTag);

        /// <summary>
        /// Sizes the field column, the notes and the dialogue from the font now
        /// in force. From the form's <c>OnLoad</c>: by then the font is final.
        /// </summary>
        public void Fit()
        {
            // One-line notes are one line of their font high.
            foreach (var line in All(Grid).OfType<Label>().Where(l => !l.AutoSize))
                line.Height = line.Font.Height + Dpi.Scale(2);

            // Wide enough for the widest tick box, which cannot wrap.
            var field = Dpi.Scale(_minFieldWidth);
            foreach (Control c in Grid.Controls)
            {
                if (Grid.GetColumn(c) != 1 || !(c is CheckBox)) continue;
                field = Math.Max(field, c.GetPreferredSize(Size.Empty).Width + c.Margin.Horizontal);
            }
            Grid.ColumnStyles[1].Width = field;

            // Every note wraps at the width its place leaves it. Laid out once
            // unwrapped to learn where each one starts in its column.
            foreach (var label in All(Grid).OfType<Label>().Where(IsWrapping)) label.MaximumSize = Size.Empty;
            _form.ResumeLayout(true);
            _form.PerformLayout();
            var columnLeft = Grid.GetColumnWidths()[0];
            foreach (var label in All(Grid).OfType<Label>().Where(IsWrapping))
            {
                var left = OffsetIn(Grid, label).X - columnLeft;
                var width = Math.Max(Dpi.Scale(80), field - left - label.Margin.Right);
                label.MaximumSize = new Size(width, 0);
            }
            Grid.PerformLayout();

            foreach (var pair in _reserved)
            {
                var label = pair.Key;
                var keep = label.Text;
                var tallest = 0;
                foreach (var text in pair.Value.Concat(new[] { keep }))
                {
                    label.Text = text ?? string.Empty;
                    tallest = Math.Max(tallest, label.GetPreferredSize(new Size(label.MaximumSize.Width, 0)).Height);
                }
                label.Text = keep;
                label.MinimumSize = new Size(0, tallest);
            }
            Grid.PerformLayout();
            Buttons.PerformLayout();

            // The dialogue around its content, inside the screen.
            var grid = Grid.GetPreferredSize(Size.Empty);
            var buttons = Buttons.GetPreferredSize(Size.Empty);
            var pad = _root.Padding;
            var wanted = new Size(
                Math.Max(grid.Width, buttons.Width) + pad.Horizontal,
                grid.Height + buttons.Height + Buttons.Margin.Vertical + pad.Vertical);

            var frame = _form.Size - _form.ClientSize;
            var area = Screen.FromControl(_form.Owner ?? (Control)_form).WorkingArea;
            var most = new Size(area.Width - frame.Width, area.Height - frame.Height);
            if (wanted.Height > most.Height) wanted.Width += SystemInformation.VerticalScrollBarWidth;
            _form.ClientSize = new Size(Math.Min(wanted.Width, most.Width), Math.Min(wanted.Height, most.Height));
        }

        private static IEnumerable<Control> All(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                yield return c;
                foreach (var d in All(c)) yield return d;
            }
        }

        private static Point OffsetIn(Control ancestor, Control c)
        {
            var x = 0; var y = 0;
            for (var at = c; at != null && at != ancestor; at = at.Parent) { x += at.Left; y += at.Top; }
            return new Point(x, y);
        }
    }
}
