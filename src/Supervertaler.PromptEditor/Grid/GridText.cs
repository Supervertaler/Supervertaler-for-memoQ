using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Supervertaler.PromptEditor.Grid
{
    /// <summary>
    /// A cell's text laid out for drawing: words and tag markers, wrapped to a
    /// width. Tags are memoQ's inline tags (and the live view's formatting
    /// markup); each becomes a small marker - &lt;1&gt;, &lt;/1&gt;, &lt;1/&gt;,
    /// or the tag's name when it has no number - and a line break inside a row
    /// that memoQ split into two live paragraphs becomes ↵.
    /// </summary>
    internal sealed class GridText
    {
        internal struct Piece
        {
            public string Text;
            public bool Tag;
            public Rectangle Bounds;
        }

        public readonly List<Piece> Pieces = new List<Piece>();
        public int Height;

        /// <summary>A tag: "&lt;" then an optional "/", a letter, anything but angle brackets, "&gt;". A bare "&lt;" is text.</summary>
        private static readonly Regex Tag = new Regex(@"</?[A-Za-z_][^<>]*>", RegexOptions.Compiled);
        private static readonly Regex Id = new Regex(@"\bid=""([^""]*)""", RegexOptions.Compiled);
        private static readonly Regex Name = new Regex(@"^</?([A-Za-z_][\w:.-]*)", RegexOptions.Compiled);

        /// <summary>What a row split at a line break shows where the break is.</summary>
        internal const string BreakMarker = "<sv-break/>";

        internal static IEnumerable<KeyValuePair<string, bool>> Tokens(string text)
        {
            text = text ?? "";
            var at = 0;
            // memoQ's closing tag carries no number: it closes the last one opened.
            var open = new Stack<string>();
            foreach (Match m in Tag.Matches(text))
            {
                if (m.Index > at) foreach (var w in Words(text.Substring(at, m.Index - at))) yield return new KeyValuePair<string, bool>(w, false);
                var label = Label(m.Value);
                if (label.StartsWith("</", StringComparison.Ordinal))
                {
                    if (open.Count > 0 && !Id.IsMatch(m.Value)) label = "</" + open.Pop() + ">";
                    else if (open.Count > 0) open.Pop();
                }
                else if (!label.EndsWith("/>", StringComparison.Ordinal) && label != "\u21B5")
                    open.Push(label.Substring(1, label.Length - 2));
                yield return new KeyValuePair<string, bool>(label, true);
                at = m.Index + m.Length;
            }
            if (at < text.Length) foreach (var w in Words(text.Substring(at))) yield return new KeyValuePair<string, bool>(w, false);
        }

        /// <summary>The text cut after each run of spaces, so a line can break there; the spaces stay with the word before.</summary>
        private static IEnumerable<string> Words(string text)
        {
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != ' ' || (i + 1 < text.Length && text[i + 1] == ' ')) continue;
                yield return text.Substring(start, i + 1 - start);
                start = i + 1;
            }
            if (start < text.Length) yield return text.Substring(start);
        }

        internal static string Label(string tag)
        {
            if (tag == BreakMarker) return "\u21B5";
            var closing = tag.StartsWith("</", StringComparison.Ordinal);
            var single = tag.EndsWith("/>", StringComparison.Ordinal);
            var id = Id.Match(tag);
            string name;
            if (id.Success && id.Groups[1].Value.Length > 0)
            {
                // memoQ numbers tags from 0; its own grid shows them from 1.
                name = int.TryParse(id.Groups[1].Value, out var n) ? (n + 1).ToString() : id.Groups[1].Value;
            }
            else
            {
                var m = Name.Match(tag);
                name = m.Success ? m.Groups[1].Value : "?";
            }
            return closing ? "</" + name + ">" : single ? "<" + name + "/>" : "<" + name + ">";
        }

        /// <summary>Lays <paramref name="text"/> out in lines no wider than <paramref name="width"/>, from 0,0.</summary>
        // Measured against a screen device context: without one, TextRenderer
        // overstates each word, and words laid out one by one drift apart.
        private static readonly Graphics Measure = Graphics.FromImage(new Bitmap(1, 1));

        private static Size MeasureText(string text, Font font, TextFormatFlags flags)
        {
            lock (Measure) return TextRenderer.MeasureText(Measure, text, font, new Size(int.MaxValue, int.MaxValue), flags);
        }

        internal static GridText Layout(string text, Font font, Font tagFont, int width, int tagPad)
        {
            var t = new GridText();
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            var line = font.Height;
            int x = 0, y = 0;
            width = Math.Max(1, width);

            foreach (var token in Tokens(text))
            {
                var size = token.Value
                    ? MeasureText(token.Key, token.Key == "\u21B5" ? font : tagFont, flags) + new Size(tagPad * 2, 0)
                    : MeasureText(token.Key, font, flags);
                if (x > 0 && x + size.Width > width) { x = 0; y += line; }

                // A word wider than the whole cell is cut over as many lines as it needs.
                if (!token.Value && size.Width > width)
                {
                    var rest = token.Key;
                    while (rest.Length > 0)
                    {
                        var n = Fit(rest, font, width - x, flags);
                        var part = rest.Substring(0, n);
                        var w = MeasureText(part, font, flags).Width;
                        t.Pieces.Add(new Piece { Text = part, Bounds = new Rectangle(x, y, w, line) });
                        rest = rest.Substring(n);
                        if (rest.Length > 0) { x = 0; y += line; } else x += w;
                    }
                    continue;
                }

                t.Pieces.Add(new Piece { Text = token.Key, Tag = token.Value, Bounds = new Rectangle(x, y, size.Width, line) });
                x += size.Width + (token.Value ? 1 : 0);
            }
            t.Height = t.Pieces.Count == 0 ? line : y + line;
            return t;
        }

        private static int Fit(string text, Font font, int width, TextFormatFlags flags)
        {
            int lo = 1, hi = text.Length;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (MeasureText(text.Substring(0, mid), font, flags).Width <= width) lo = mid; else hi = mid - 1;
            }
            return lo;
        }
    }
}
