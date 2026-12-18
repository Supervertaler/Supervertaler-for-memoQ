using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// The tags of a row in memoQ's segment XML, read as text: which tags a
    /// source has, whether a translation's tags are that row's own, and how to
    /// give a translation written for one row the tags of another.
    ///
    /// <para>Why this exists. A file can repeat the same words with different
    /// tags - a table-of-contents entry that is a hyperlink source, and the
    /// heading it points at, which is a hyperlink destination. Staging matched
    /// by words alone, so one row's translation was served to the other. memoQ's
    /// converter does not check that: it takes a tag's KIND from the row's tag
    /// list by number, so a foreign number either throws (and the plain-text
    /// fallback then dropped every tag) or silently places a different tag.
    /// Nothing but a comparison made here, before the converter sees the text,
    /// can tell.</para>
    ///
    /// <para>memoQ numbers a row's tags by place, closings included: a pair is
    /// <c>&lt;inline_tag id="0"&gt;B&lt;/inline_tag&gt;</c> (the closing is
    /// tag 1), a single tag <c>&lt;inline_tag id="2"/&gt;</c>, a tag whose
    /// partner is in another row a bare opening or closing. A character XML
    /// reserves is <c>&lt;spec_char val="&amp;amp;"/&gt;</c>, which is text, not
    /// a tag: memoQ accepts it, or the character itself, in any row.</para>
    ///
    /// <para>Pure functions over strings; nothing is kept.</para>
    /// </summary>
    internal static class TagShape
    {
        internal enum Kind { Text, Open, Close, Single, Char, Other }

        internal struct Token
        {
            public Kind Kind;
            /// <summary>The number of an opening or single tag; -1 otherwise.</summary>
            public int Id;
            public string Raw;

            public bool IsInline => Kind == Kind.Open || Kind == Kind.Close || Kind == Kind.Single;
        }

        // A tag starts with a letter or "/": the live link's "a < b" is text.
        private static readonly Regex Markup = new Regex(
            "<inline_tag\\s+id=\"(?<id>\\d+)\"\\s*(?<single>/)?>|(?<close></inline_tag\\s*>)"
            + "|<spec_char\\s+val=\"(?<char>[^\"]*)\"\\s*/>|</?[A-Za-z_][^<>]*>",
            RegexOptions.Compiled);

        /// <summary>The text and markup of <paramref name="tagged"/>, in order.</summary>
        internal static List<Token> Tokens(string tagged)
        {
            var text = tagged ?? "";
            var tokens = new List<Token>();
            var at = 0;

            foreach (Match m in Markup.Matches(text))
            {
                if (m.Index > at) tokens.Add(new Token { Kind = Kind.Text, Id = -1, Raw = text.Substring(at, m.Index - at) });
                at = m.Index + m.Length;

                if (m.Groups["id"].Success)
                    tokens.Add(new Token
                    {
                        Kind = m.Groups["single"].Success ? Kind.Single : Kind.Open,
                        Id = int.Parse(m.Groups["id"].Value, CultureInfo.InvariantCulture),
                        Raw = m.Value
                    });
                else if (m.Groups["close"].Success) tokens.Add(new Token { Kind = Kind.Close, Id = -1, Raw = m.Value });
                else if (m.Groups["char"].Success) tokens.Add(new Token { Kind = Kind.Char, Id = -1, Raw = m.Value });
                else tokens.Add(new Token { Kind = Kind.Other, Id = -1, Raw = m.Value });
            }

            if (at < text.Length) tokens.Add(new Token { Kind = Kind.Text, Id = -1, Raw = text.Substring(at) });
            return tokens;
        }

        /// <summary>Whether <paramref name="tagged"/> has any of memoQ's inline tags (a spec_char is not one).</summary>
        internal static bool HasInline(string tagged)
        {
            return !string.IsNullOrEmpty(tagged) && Tokens(tagged).Any(t => t.IsInline);
        }

        /// <summary>
        /// The tag pattern of a row: its markup in order, numbers and
        /// spec_char values included, with each run of text reduced to one
        /// marker. Two rows with the same words and the same shape take the same
        /// translation, tags and all; "tag, text" and "text, tag" do not.
        /// </summary>
        internal static string Of(string tagged)
        {
            var sb = new StringBuilder();
            var lastWasText = false;

            foreach (var t in Tokens(tagged))
            {
                if (t.Kind == Kind.Text)
                {
                    if (string.IsNullOrWhiteSpace(t.Raw) || lastWasText) continue;
                    sb.Append('\u0001');
                    lastWasText = true;
                    continue;
                }

                lastWasText = false;
                switch (t.Kind)
                {
                    case Kind.Open: sb.Append("<o").Append(t.Id).Append('>'); break;
                    case Kind.Single: sb.Append("<s").Append(t.Id).Append("/>"); break;
                    case Kind.Close: sb.Append("</>"); break;
                    default: sb.Append(Regex.Replace(t.Raw, "\\s+", " ")); break;
                }
            }

            return sb.ToString();
        }

        /// <summary>The same, in words a reader can follow: "2 inline tags, 1 special character".</summary>
        internal static string Describe(string tagged)
        {
            var tokens = Tokens(tagged);
            var inline = tokens.Count(t => t.IsInline);
            var chars = tokens.Count(t => t.Kind == Kind.Char);
            if (inline == 0 && chars == 0) return "no tags";

            var parts = new List<string>();
            if (inline > 0) parts.Add(inline + (inline == 1 ? " inline tag" : " inline tags"));
            if (chars > 0) parts.Add(chars + (chars == 1 ? " special character" : " special characters"));
            return string.Join(", ", parts);
        }

        // ── does a translation's set of tags belong to this row ───────────

        internal struct FitResult
        {
            /// <summary>Every tag of the translation is one of the row's own, of the same kind, used once.</summary>
            public bool Valid;
            /// <summary>How many of the row's tags the translation leaves out.</summary>
            public int Missing;
            /// <summary>The row's inline tags, counted.</summary>
            public int SourceTags;
        }

        /// <summary>One of a row's tags: its kind and, for half of a pair, the number of the other half.</summary>
        private struct Slot
        {
            public Kind Kind;
            public int Partner;
        }

        private static Dictionary<int, Slot> SlotsOf(List<Token> source)
        {
            var slots = new Dictionary<int, Slot>();
            var open = new Stack<int>();
            var next = 0;

            foreach (var t in source)
            {
                if (!t.IsInline) continue;

                // A closing carries no number: it is the tag after the last one passed.
                var id = t.Kind == Kind.Close ? next : t.Id;
                next = id + 1;

                if (t.Kind == Kind.Open)
                {
                    slots[id] = new Slot { Kind = Kind.Open, Partner = -1 };
                    open.Push(id);
                }
                else if (t.Kind == Kind.Single)
                {
                    slots[id] = new Slot { Kind = Kind.Single, Partner = -1 };
                }
                else if (open.Count > 0)
                {
                    var partner = open.Pop();
                    slots[id] = new Slot { Kind = Kind.Close, Partner = partner };
                    slots[partner] = new Slot { Kind = Kind.Open, Partner = id };
                }
                else
                {
                    slots[id] = new Slot { Kind = Kind.Close, Partner = -1 };
                }
            }

            return slots;
        }

        /// <summary>
        /// Whether <paramref name="target"/>'s inline tags are
        /// <paramref name="source"/>'s own, and how many of them it leaves out.
        /// By number, kind and pairing: an opening must be one of the source's
        /// openings, closed where the source's is closed; a single tag one of
        /// its single tags; nothing used twice. Where a tag stands is not
        /// judged - a translation may move its tags.
        /// </summary>
        internal static FitResult Fit(string source, string target)
        {
            var slots = SlotsOf(Tokens(source));
            var used = new HashSet<int>();
            var open = new Stack<int>();
            var valid = true;

            foreach (var t in Tokens(target))
            {
                if (!t.IsInline) continue;

                if (t.Kind == Kind.Open || t.Kind == Kind.Single)
                {
                    if (!slots.TryGetValue(t.Id, out var slot) || slot.Kind != t.Kind || !used.Add(t.Id)) { valid = false; break; }
                    if (t.Kind == Kind.Open) open.Push(t.Id);
                    continue;
                }

                if (open.Count > 0)
                {
                    // Closes the opening before it: the source's must be a pair too.
                    var partner = slots[open.Pop()].Partner;
                    if (partner < 0 || !used.Add(partner)) { valid = false; break; }
                    continue;
                }

                // A closing on its own: one of the source's own lone closings.
                var lone = slots.Where(s => s.Value.Kind == Kind.Close && s.Value.Partner < 0 && !used.Contains(s.Key))
                                .Select(s => (int?)s.Key).OrderBy(k => k).FirstOrDefault();
                if (lone == null) { valid = false; break; }
                used.Add(lone.Value);
            }

            // An opening left open must be one the source leaves open as well.
            if (valid && open.Any(id => slots[id].Partner >= 0)) valid = false;

            return new FitResult
            {
                Valid = valid,
                Missing = valid ? slots.Count - used.Count : slots.Count,
                SourceTags = slots.Count
            };
        }

        // ── a translation written for another row, in this row's tags ─────

        private static bool IsContent(Token t)
        {
            return t.Kind == Kind.Char || t.Kind == Kind.Other
                || (t.Kind == Kind.Text && !string.IsNullOrWhiteSpace(t.Raw));
        }

        /// <summary>
        /// <paramref name="target"/>'s words with <paramref name="request"/>'s
        /// own tags, or null when that cannot be done whole.
        ///
        /// <para>The tags before the row's first word go before the
        /// translation's first word, the tags after its last word after the
        /// last, in the row's own order. Tags inside the text are placed only
        /// when the translation has the same number of them, of the same kinds
        /// in the same order: each is then replaced by the row's own. Special
        /// characters and formatting markers stay where the translation has
        /// them. Every tag of the row is used exactly once, or the answer is
        /// null - half a set of tags is what memoQ rejects.</para>
        /// </summary>
        internal static string Rebuild(string request, string target)
        {
            var source = Tokens(request);
            var own = Tokens(target);

            var firstS = source.FindIndex(IsContent);
            var lastS = source.FindLastIndex(IsContent);
            var firstT = own.FindIndex(IsContent);
            var lastT = own.FindLastIndex(IsContent);
            if (firstS < 0 || firstT < 0) return null;

            var lead = source.Take(firstS).Where(t => t.IsInline).ToList();
            var trail = source.Skip(lastS + 1).Where(t => t.IsInline).ToList();
            var inside = source.Skip(firstS).Take(lastS - firstS + 1).Where(t => t.IsInline).ToList();

            var body = own.Skip(firstT).Take(lastT - firstT + 1).ToList();
            var insideOwn = body.Where(t => t.IsInline).ToList();

            if (inside.Count > 0
                && (inside.Count != insideOwn.Count || !inside.Select(t => t.Kind).SequenceEqual(insideOwn.Select(t => t.Kind))))
                return null;

            var sb = new StringBuilder();
            foreach (var t in lead) sb.Append(t.Raw);

            var nth = 0;
            var dropped = false;
            foreach (var t in body)
            {
                if (t.IsInline)
                {
                    if (inside.Count > 0) sb.Append(inside[nth++].Raw);
                    else dropped = true;
                    continue;
                }

                var raw = t.Raw;

                // A tag taken out from between two spaces leaves one, not two.
                if (dropped && t.Kind == Kind.Text && raw.Length > 0 && char.IsWhiteSpace(raw[0])
                    && sb.Length > 0 && char.IsWhiteSpace(sb[sb.Length - 1]))
                    raw = raw.Substring(1);

                dropped = false;
                sb.Append(raw);
            }

            foreach (var t in trail) sb.Append(t.Raw);
            return sb.ToString();
        }

        /// <summary>What to hand memoQ for a staged translation, and what to say about it.</summary>
        internal sealed class Plan
        {
            /// <summary>The translation as it goes to memoQ; null when nothing is sent.</summary>
            public string Text;

            /// <summary>What was done about the tags, for the Info line and the record; null when nothing needed doing.</summary>
            public string Note;

            public bool Withheld => Text == null;
        }

        internal const string NoteAdded = "this row's own tags added";
        internal const string NoteRebuilt = "tags rebuilt from this row's own";
        internal const string NoteWithheld = "not delivered: its tags belong to another row and could not be fitted to this one";

        internal static string NoteNotPlaced(int missing)
        {
            return "inline tags not placed (" + missing + " missing)";
        }

        /// <summary>
        /// How to deliver <paramref name="target"/>, staged for these words, to
        /// the row memoQ asked about.
        ///
        /// <para>A translation whose tags are this row's own goes as it is;
        /// when it has none at all and the row's tags all stand at its ends,
        /// they are added. One written for a row with other tags
        /// (<paramref name="forOtherRow"/>, or tags this row does not have) is
        /// rebuilt in this row's tags, and when that cannot be done whole,
        /// nothing is sent: the row stays as it was, visibly, instead of
        /// arriving without its tags.</para>
        /// </summary>
        internal static Plan PlanFor(string request, string target, bool forOtherRow)
        {
            target = NormaliseTrailing(target, request);
            var fit = Fit(request, target);

            if (fit.Valid && !forOtherRow)
            {
                if (fit.Missing == 0) return new Plan { Text = target };

                if (!HasInline(target))
                {
                    var completed = Rebuild(request, target);
                    if (completed != null) return new Plan { Text = completed, Note = NoteAdded };
                }

                return new Plan { Text = target, Note = NoteNotPlaced(fit.Missing) };
            }

            var rebuilt = Rebuild(request, target);
            if (rebuilt != null)
                return new Plan { Text = rebuilt, Note = string.Equals(rebuilt, target, StringComparison.Ordinal) ? null : NoteRebuilt };

            // Written for another row, but with exactly this row's set of tags.
            if (fit.Valid && fit.Missing == 0) return new Plan { Text = target };

            return new Plan { Text = null, Note = NoteWithheld };
        }

        // ── trailing whitespace ───────────────────────────────────────────

        private static readonly Regex TrailingRun = new Regex(
            "^(?<text>.*?\\S)(?<space>\\s+)(?<tags>(?:</?[A-Za-z_][^<>]*>)+)$",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex OnlyClosings = new Regex("^(?:</[A-Za-z_][^<>]*>)+$", RegexOptions.Compiled);

        /// <summary>
        /// <paramref name="target"/> without trailing whitespace, including
        /// whitespace that stands just before the tags it ends with.
        ///
        /// <para>memoQ hands a provider the source without its trailing
        /// whitespace and puts that whitespace back on what the provider
        /// returns, so a target must carry none (see
        /// <see cref="StagedPairCheck.TrimTrailingWhitespace"/>). A target
        /// ending "…doelen &lt;/b&gt;" has its space inside the closing tag,
        /// where trimming the end of the string does not reach, and it arrived
        /// with two.</para>
        ///
        /// <para>Before closing tags the space always goes. Before other tags
        /// at the end it goes only when <paramref name="source"/> is known and
        /// has none there: a row can end "text &lt;tag/&gt;" and mean it.</para>
        /// </summary>
        internal static string NormaliseTrailing(string target, string source)
        {
            if (target == null) return null;

            var trimmed = target.TrimEnd();

            // An all-whitespace target is not a translation; leave it untouched.
            if (trimmed.Length == 0) return target;

            var m = TrailingRun.Match(trimmed);
            if (!m.Success) return trimmed;

            var closingsOnly = OnlyClosings.IsMatch(m.Groups["tags"].Value);
            var sourceKnown = !string.IsNullOrEmpty(source) && StagedTranslations.HasTags(source);
            var sourceHasIt = sourceKnown && TrailingRun.IsMatch(source.TrimEnd());

            if (sourceHasIt) return trimmed;
            if (!closingsOnly && !sourceKnown) return trimmed;

            return m.Groups["text"].Value + m.Groups["tags"].Value;
        }

        // ── special characters ────────────────────────────────────────────

        /// <summary>
        /// The special characters <paramref name="source"/> carries as
        /// spec_char tags that <paramref name="target"/> has fewer of, as tag
        /// or as the character itself. Empty when none.
        /// </summary>
        internal static List<string> MissingSpecialChars(string source, string target)
        {
            var missing = new List<string>();
            var chars = Tokens(source).Where(t => t.Kind == Kind.Char)
                .Select(t => StagedTranslations.Loose(t.Raw))
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (chars.Count == 0) return missing;

            var plainSource = StagedTranslations.Loose(source);
            var plainTarget = StagedTranslations.Loose(target);

            foreach (var c in chars)
                if (Count(plainTarget, c) < Count(plainSource, c)) missing.Add(c);

            return missing;
        }

        private static int Count(string text, string value)
        {
            var n = 0;
            for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)) n++;
            return n;
        }
    }
}
