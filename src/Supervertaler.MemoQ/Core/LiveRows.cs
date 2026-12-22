using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// The live view's paragraphs cut into the grid rows memoQ has asked about,
    /// each with its own tags.
    ///
    /// <para>Two views of one document that share no id. The live view (Preview
    /// SDK) has paragraphs with targets and no tags; the translation requests
    /// have grid rows with tags and no targets. The words are what they share,
    /// so until 2026-12-18 a paragraph was given "the tags of its words" - the
    /// first row captured with them. A heading was shown the tags of the
    /// table-of-contents entry with the same words, and a paragraph memoQ splits
    /// into several rows was shown none at all, because no row has its text.</para>
    ///
    /// <para>Here each paragraph is laid out as the rows whose words it is made
    /// of, in order, and a row whose words occur more than once in the document
    /// is told from its doubles by its neighbours: the rows of one request are a
    /// contiguous slice of the document, so a row that arrived two places after
    /// one whose words are unique stands two places after it. Where nothing
    /// tells two rows apart, the paragraph says so and lists the candidates. It
    /// never guesses.</para>
    ///
    /// <para>Computed for each call from snapshots of both stores; nothing is
    /// kept. One pass over the document's text and one over the rows: a few
    /// milliseconds for a few thousand rows.</para>
    /// </summary>
    internal static class LiveRows
    {
        /// <summary>One grid row's worth of a paragraph.</summary>
        internal sealed class Sentence
        {
            /// <summary>Where it stands in the paragraph's source as the live view has it, for go_to_segment.</summary>
            public int Start, Length;

            /// <summary>Its text as the live view has it.</summary>
            public string Source;

            /// <summary>The row memoQ asked about, when one was placed here.</summary>
            public CaptureStore.Row Row;

            /// <summary>The row's source as memoQ sends it; null when not known, or when several rows could be this one.</summary>
            public string Tagged;

            /// <summary>The different tagged forms this could be, when nothing tells them apart. Null otherwise.</summary>
            public List<string> Candidates;

            /// <summary>False for text no captured row accounts for.</summary>
            public bool Known;

            internal string Words;
            internal int Ordinal;

            /// <summary>What to look a staged translation up by: memoQ's form when known, else the words.</summary>
            public string LookupSource => Tagged ?? (Source ?? "").Trim();
        }

        internal sealed class Paragraph
        {
            public PreviewStore.Part Part;
            public List<Sentence> Sentences = new List<Sentence>();

            /// <summary>
            /// The paragraph's source: the live view's, with any character
            /// memoQ's preview channel garbled put back from the rows memoQ
            /// asked about (see <see cref="Garble"/>).
            /// </summary>
            public string Source;
        }

        // ── characters the preview channel garbles ────────────────────────

        /// <summary>
        /// U+FFFD, which memoQ's preview channel was seen to hand over in place
        /// of an em dash (2026-12-19, memoQ 12, source and target alike), while
        /// the same row's translation request had the dash. It is already in
        /// what the preview tool receives: the tool, the bridge's reader and
        /// the SDK's pipe client were each checked and pass such text intact.
        ///
        /// <para>It can never be text, so wherever the live view is compared
        /// with what memoQ sent or the plugin delivered, it stands for any one
        /// character - otherwise such a paragraph matches no row, shows no
        /// tags, and a pair staged by its row id never reaches the grid - and
        /// where the real character is known, it is put back.</para>
        /// </summary>
        internal const char Garble = '\uFFFD';

        internal static bool Garbled(string text)
        {
            return text != null && text.IndexOf(Garble) >= 0;
        }

        /// <summary>
        /// How many characters of <paramref name="text"/>, from
        /// <paramref name="at"/>, are <paramref name="words"/> when a garbled
        /// character stands for any one character (one for a surrogate pair);
        /// -1 when they are not.
        /// </summary>
        internal static int MatchLength(string text, int at, string words)
        {
            var j = at;
            for (var i = 0; i < words.Length; i++, j++)
            {
                if (j >= text.Length) return -1;
                if (text[j] == words[i]) continue;
                if (text[j] != Garble) return -1;
                if (char.IsHighSurrogate(words[i]) && i + 1 < words.Length) i++;
            }
            return j - at;
        }

        /// <summary>
        /// <paramref name="text"/> with its garbled characters put back from
        /// <paramref name="words"/>, where those words stand in it. Both as
        /// <see cref="Words"/> gives them. Unchanged when nothing is garbled or
        /// the words are not there.
        /// </summary>
        internal static string Mend(string text, string words)
        {
            if (!Garbled(text) || string.IsNullOrEmpty(words)) return text;
            for (var at = 0; at + 1 <= text.Length; at++)
            {
                if (text[at] != words[0] && text[at] != Garble) continue;
                var n = MatchLength(text, at, words);
                if (n < 0) continue;
                // Only a span that HAS a garbled character needs mending.
                if (text.IndexOf(Garble, at, n) < 0) continue;
                return Mend(text.Substring(0, at) + words + text.Substring(at + n), words);
            }
            return text;
        }

        /// <summary>
        /// As <see cref="Mend"/>, for text as the live view sends it - markup
        /// and whitespace runs left exactly as they are.
        /// </summary>
        internal static string MendRaw(string raw, string words)
        {
            if (!Garbled(raw) || string.IsNullOrEmpty(words)) return raw;

            var text = WordsWithMap(raw, out var map);
            for (var at = 0; at < text.Length; at++)
            {
                if (text[at] != words[0] && text[at] != Garble) continue;
                if (MatchLength(text, at, words) < 0) continue;

                // Walk the two together; note what each garbled place really is.
                var fixes = new List<KeyValuePair<int, string>>();
                var j = at;
                for (var i = 0; i < words.Length; i++, j++)
                {
                    if (text[j] == words[i]) continue;
                    var pair = char.IsHighSurrogate(words[i]) && i + 1 < words.Length;
                    fixes.Add(new KeyValuePair<int, string>(map[j], pair ? words.Substring(i, 2) : words.Substring(i, 1)));
                    if (pair) i++;
                }
                if (fixes.Count == 0) continue;

                var sb = new StringBuilder(raw);
                for (var k = fixes.Count - 1; k >= 0; k--) sb.Remove(fixes[k].Key, 1).Insert(fixes[k].Key, fixes[k].Value);
                return MendRaw(sb.ToString(), words);
            }
            return raw;
        }

        /// <summary>
        /// The rows of the captured documents that are <paramref name="document"/>:
        /// those memoQ sent under its id, or whose text is its text. When none
        /// can be told to be this document, every captured row of its language
        /// pair - the words still decide what is placed where.
        /// </summary>
        public static List<CaptureStore.Row> RowsFor(PreviewStore.Part document, IList<PreviewStore.Part> open)
        {
            var rows = new List<CaptureStore.Row>();
            if (document == null) return rows;

            var captured = CaptureStore.Snapshot()
                .Where(c => c.RowCount > 0 && SamePair(c, document))
                .ToList();
            if (captured.Count == 0) return rows;

            var cache = new Dictionary<Guid, List<string>>();
            var own = captured.Where(c => c.DocumentId == document.DocumentGuid
                || DocumentKeys.LiveCounterpart(c, open, PreviewStore.Rows, cache)?.DocumentGuid == document.DocumentGuid).ToList();

            foreach (var c in own.Count > 0 ? own : captured) rows.AddRange(CaptureStore.RowsOf(c.Key));
            return rows;
        }

        private static bool SamePair(CaptureStore.DocumentCapture c, PreviewStore.Part d)
        {
            return string.Equals(c.SourceLangCode ?? "?", d.SourceLangCode ?? "?", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.TargetLangCode ?? "?", d.TargetLangCode ?? "?", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The paragraphs of an open document, laid out as rows.</summary>
        public static List<Paragraph> For(PreviewStore.Part document, IList<PreviewStore.Part> open)
        {
            return Build(PreviewStore.Rows(document.DocumentGuid), RowsFor(document, open));
        }

        private static readonly Regex Markup = new Regex("</?[A-Za-z_][^<>]*>", RegexOptions.Compiled);

        /// <summary>Text as both views have it: no markup, escapes undone, every run of whitespace one space.</summary>
        internal static string Words(string text)
        {
            var loose = StagedTranslations.Loose(text);
            var sb = new StringBuilder(loose.Length);
            var space = false;
            foreach (var c in loose)
            {
                if (char.IsWhiteSpace(c)) { space = sb.Length > 0; continue; }
                if (space) sb.Append(' ');
                space = false;
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// A paragraph's words, and for each character of them its place in the
        /// paragraph as the live view sent it (markup skipped, whitespace runs
        /// one space).
        /// </summary>
        internal static string WordsWithMap(string raw, out int[] map)
        {
            raw = raw ?? "";
            var sb = new StringBuilder(raw.Length);
            var places = new List<int>(raw.Length);
            var skipTo = -1;
            var next = Markup.Match(raw);
            var space = -1;

            for (var i = 0; i < raw.Length; i++)
            {
                if (next.Success && i == next.Index) { skipTo = next.Index + next.Length; next = next.NextMatch(); }
                if (i < skipTo) continue;

                var c = raw[i];
                if (char.IsWhiteSpace(c)) { if (sb.Length > 0 && space < 0) space = i; continue; }
                if (space >= 0) { sb.Append(' '); places.Add(space); space = -1; }
                sb.Append(c);
                places.Add(i);
            }

            map = places.ToArray();
            return sb.ToString();
        }

        /// <summary>Rows are found in a paragraph by their first characters; this many.</summary>
        private const int Prefix = 6;

        public static List<Paragraph> Build(IList<PreviewStore.Part> parts, IList<CaptureStore.Row> rows)
        {
            parts = parts ?? new PreviewStore.Part[0];
            rows = rows ?? new CaptureStore.Row[0];

            // The rows by their words, and the words by how they begin.
            var byWords = new Dictionary<string, List<CaptureStore.Row>>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var words = Words(row.Source);
                if (words.Length == 0) continue;
                if (!byWords.TryGetValue(words, out var same)) byWords[words] = same = new List<CaptureStore.Row>(1);
                same.Add(row);
            }

            // The rows by how they begin, and within that by their lengths: a place
            // in a paragraph is tried once per length a row there can have, not
            // once per row. Documents where many rows begin alike ("The device
            // according to claim") made the scan quadratic: 0.6 s for 10,000
            // such rows, which the review grid would pay on every refresh.
            var byPrefix = new Dictionary<string, Bucket>(StringComparer.Ordinal);
            var shortOnes = new List<string>();
            foreach (var words in byWords.Keys)
            {
                if (words.Length < Prefix) { shortOnes.Add(words); continue; }
                var key = words.Substring(0, Prefix);
                if (!byPrefix.TryGetValue(key, out var bucket)) byPrefix[key] = bucket = new Bucket();
                bucket.Words.Add(words);
            }
            // Longest first: "Yes. No." before "Yes." where both were asked about.
            foreach (var bucket in byPrefix.Values)
                bucket.Lengths = bucket.Words.Select(w => w.Length).Distinct().OrderByDescending(n => n).ToArray();
            shortOnes.Sort((a, b) => b.Length.CompareTo(a.Length));

            var paragraphs = new List<Paragraph>(parts.Count);
            var all = new List<Sentence>();

            // For a paragraph with a garbled character only: the rows by their
            // first character, longest first, and all of them for a paragraph
            // position that is itself garbled. Built when first needed.
            Dictionary<char, List<string>> byFirst = null;
            List<string> everyRow = null;

            foreach (var part in parts)
            {
                var paragraph = new Paragraph { Part = part, Source = part.Source };
                paragraphs.Add(paragraph);

                var raw = part.Source ?? "";
                var text = WordsWithMap(raw, out var map);
                if (text.Length == 0) continue;

                var garbled = Garbled(text);
                var at = 0;
                var unknownFrom = -1;

                void Add(int from, int to, bool known, string words)
                {
                    var start = map[from];
                    var end = map[to - 1] + 1;
                    var source = raw.Substring(start, end - start);
                    var s = new Sentence
                    {
                        Start = start, Length = end - start,
                        Source = words != null && garbled ? MendRaw(source, words) : source,
                        Known = known, Words = words ?? text.Substring(from, to - from), Ordinal = all.Count
                    };
                    paragraph.Sentences.Add(s);
                    all.Add(s);
                }

                while (at < text.Length)
                {
                    if (text[at] == ' ') { at++; continue; }

                    string found = null;
                    var length = 0;
                    if (text.Length - at >= Prefix && byPrefix.TryGetValue(text.Substring(at, Prefix), out var bucket))
                        found = bucket.Find(text, at);
                    if (found == null) found = shortOnes.FirstOrDefault(w => EndsCleanly(text, at, w));
                    if (found != null) length = found.Length;

                    if (found == null && garbled)
                    {
                        if (byFirst == null)
                        {
                            everyRow = byWords.Keys.OrderByDescending(w => w.Length).ToList();
                            byFirst = new Dictionary<char, List<string>>();
                            foreach (var w in everyRow)
                            {
                                if (!byFirst.TryGetValue(w[0], out var list)) byFirst[w[0]] = list = new List<string>();
                                list.Add(w);
                            }
                        }

                        List<string> among = null;
                        if (text[at] == Garble) among = everyRow; else byFirst.TryGetValue(text[at], out among);
                        if (among != null)
                            foreach (var w in among)
                            {
                                var n = EndsCleanlyGarbled(text, at, w);
                                if (n < 0) continue;
                                found = w; length = n;
                                break;
                            }
                    }

                    if (found != null)
                    {
                        if (unknownFrom >= 0) { Add(unknownFrom, TrimEnd(text, at), false, null); unknownFrom = -1; }
                        Add(at, at + length, true, found);
                        at += length;
                        continue;
                    }

                    // No row starts here: text memoQ has not asked about (filled
                    // from a TM, or not requested yet). On to the next word.
                    if (unknownFrom < 0) unknownFrom = at;
                    var space = text.IndexOf(' ', at);
                    at = space < 0 ? text.Length : space + 1;
                }

                if (unknownFrom >= 0) Add(unknownFrom, TrimEnd(text, text.Length), false, null);

                // The paragraph with what could be mended, mended.
                if (garbled)
                {
                    var whole = new StringBuilder(raw);
                    for (var k = paragraph.Sentences.Count - 1; k >= 0; k--)
                    {
                        var s = paragraph.Sentences[k];
                        if (!s.Known || s.Source.Length == 0) continue;
                        whole.Remove(s.Start, s.Length).Insert(s.Start, s.Source);
                    }
                    paragraph.Source = whole.ToString();
                }
            }

            Place(all, byWords);
            return paragraphs;
        }

        /// <summary>The rows that begin alike, and the lengths they come in, longest first.</summary>
        private sealed class Bucket
        {
            public readonly HashSet<string> Words = new HashSet<string>(StringComparer.Ordinal);
            public int[] Lengths;

            /// <summary>The longest of these rows standing at <paramref name="at"/> and ending cleanly, or null.</summary>
            public string Find(string text, int at)
            {
                foreach (var n in Lengths)
                {
                    if (n > text.Length - at) continue;
                    var w = text.Substring(at, n);
                    if (Words.Contains(w) && EndsCleanly(text, at, w)) return w;
                }
                return null;
            }
        }

        /// <summary>
        /// Whether <paramref name="words"/> stands at <paramref name="at"/> and
        /// ends where a row can end: at a space, at the paragraph's end, after
        /// punctuation, or in a script written without spaces. "Note" is not
        /// the start of "Notes are kept".
        /// </summary>
        private static bool EndsCleanly(string text, int at, string words)
        {
            if (at + words.Length > text.Length) return false;
            if (string.CompareOrdinal(text, at, words, 0, words.Length) != 0) return false;
            var end = at + words.Length;
            if (end == text.Length || text[end] == ' ') return true;
            var last = words[words.Length - 1];
            return char.IsPunctuation(last) || last >= 0x2E80 || text[end] >= 0x2E80;
        }

        /// <summary>As <see cref="EndsCleanly"/> for a paragraph with a garbled character: the length matched, or -1.</summary>
        private static int EndsCleanlyGarbled(string text, int at, string words)
        {
            var n = MatchLength(text, at, words);
            if (n < 0) return -1;
            var end = at + n;
            if (end == text.Length || text[end] == ' ') return n;
            var last = words[words.Length - 1];
            return char.IsPunctuation(last) || last >= 0x2E80 || text[end] >= 0x2E80 ? n : -1;
        }

        private static int TrimEnd(string text, int end)
        {
            while (end > 0 && text[end - 1] == ' ') end--;
            return end;
        }

        /// <summary>Gives each known sentence its row, or says why it has none.</summary>
        private static void Place(List<Sentence> all, Dictionary<string, List<CaptureStore.Row>> byWords)
        {
            var slotsByWords = new Dictionary<string, List<Sentence>>(StringComparer.Ordinal);
            foreach (var s in all)
            {
                if (!s.Known) continue;
                if (!slotsByWords.TryGetValue(s.Words, out var list)) slotsByWords[s.Words] = list = new List<Sentence>(1);
                list.Add(s);
            }

            // Words that occur once, asked about once: no question whose they are.
            foreach (var pair in slotsByWords)
                if (pair.Value.Count == 1 && byWords[pair.Key].Count == 1) Give(pair.Value[0], byWords[pair.Key][0]);

            // The rest by their neighbours: each request's rows, in their order.
            var requests = byWords.Values.SelectMany(r => r)
                .Where(r => r.BatchSize > 1)
                .GroupBy(r => r.Batch)
                .ToDictionary(g => g.Key, g => g.OrderBy(r => r.IndexInBatch).ToList());

            var wordsOf = new Dictionary<CaptureStore.Row, string>();
            foreach (var pair in byWords) foreach (var r in pair.Value) wordsOf[r] = pair.Key;

            var placed = new Dictionary<CaptureStore.Row, Sentence>();
            foreach (var s in all) if (s.Row != null) placed[s.Row] = s;

            foreach (var pair in slotsByWords)
            {
                var slots = pair.Value;
                var rows = byWords[pair.Key];
                if (slots.Count == 1 && rows.Count == 1) continue;

                var contested = new HashSet<Sentence>();
                foreach (var row in rows)
                {
                    if (!requests.TryGetValue(row.Batch, out var mates)) continue;

                    // The nearest row of the same request whose place is known.
                    CaptureStore.Row anchor = null;
                    foreach (var mate in mates)
                    {
                        if (ReferenceEquals(mate, row) || !placed.ContainsKey(mate)) continue;
                        if (!wordsOf.TryGetValue(mate, out var w) || slotsByWords[w].Count != 1 || byWords[w].Count != 1) continue;
                        if (anchor == null || Math.Abs(mate.IndexInBatch - row.IndexInBatch) < Math.Abs(anchor.IndexInBatch - row.IndexInBatch))
                            anchor = mate;
                    }
                    if (anchor == null) continue;

                    var from = placed[anchor].Ordinal;
                    var wanted = from + (row.IndexInBatch - anchor.IndexInBatch);
                    var after = row.IndexInBatch > anchor.IndexInBatch;

                    // Exactly that many places on when every row between is
                    // accounted for; else the nearest on the right side.
                    var slot = slots.FirstOrDefault(s => s.Ordinal == wanted)
                        ?? (after ? slots.Where(s => s.Ordinal > from).OrderBy(s => s.Ordinal).FirstOrDefault()
                                  : slots.Where(s => s.Ordinal < from).OrderByDescending(s => s.Ordinal).FirstOrDefault());
                    if (slot == null) continue;

                    if (slot.Row == null && !contested.Contains(slot)) { Give(slot, row); placed[row] = slot; }
                    else if (slot.Row != null && !string.Equals(slot.Row.Source, row.Source, StringComparison.Ordinal))
                    {
                        // Two rows with different tags claim one place: neither gets it.
                        placed.Remove(slot.Row);
                        slot.Row = null; slot.Tagged = null;
                        contested.Add(slot);
                    }
                }

                var freeSlots = slots.Where(s => s.Row == null).ToList();
                var freeRows = rows.Where(r => !placed.ContainsKey(r)).ToList();

                // One place left and one row left: it is that one.
                if (freeSlots.Count == 1 && freeRows.Count == 1 && contested.Count == 0)
                {
                    Give(freeSlots[0], freeRows[0]);
                    continue;
                }

                var forms = rows.Select(r => r.Source).Distinct(StringComparer.Ordinal).ToList();
                foreach (var s in freeSlots)
                {
                    // Every row with these words has the same tags: the tags are known, the row is not.
                    if (forms.Count == 1) s.Tagged = forms[0];
                    else s.Candidates = forms;
                }
            }
        }

        private static void Give(Sentence s, CaptureStore.Row row)
        {
            s.Row = row;
            s.Tagged = row.Source;
            s.Candidates = null;
        }
    }
}
