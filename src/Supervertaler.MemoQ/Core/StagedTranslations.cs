using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// Translations staged from outside — by Claude, through the MCP bridge —
    /// waiting for memoQ to ask for them.
    ///
    /// This is the one write channel into memoQ's grid that the SDK leaves open.
    /// A plugin cannot put text into a segment; it can only answer when memoQ
    /// asks. So the collaboration inverts: Claude stages translations here, the
    /// user runs Pre-translate (or lands on a segment), and memoQ receives
    /// Claude's text through the ordinary MT lookup. Every write goes through
    /// the user's hands, which is not a limitation so much as a review step.
    ///
    /// Checked BEFORE the cache and the LLM on the translate path: a staged
    /// translation exists because someone more informed than a fresh LLM call
    /// already decided what this segment should say. Costs nothing when empty —
    /// one lock and a dictionary miss.
    ///
    /// Keyed on normalised source text + language pair, not on segment numbers:
    /// a staged pair is written before memoQ has asked about its row, so text is
    /// the only join there is.
    ///
    /// <para>Two keys per entry. The EXACT one is the text as staged. The LOOSE
    /// one is that text with inline tags removed and XML escapes undone, because
    /// memoQ asks in its own segment XML - tags as elements, "&amp;" for "&" -
    /// while a source taken from the live document link has neither. On one job
    /// 31 of 501 rows had inline tags, never matched what was staged for them, and
    /// quietly went to the model instead. A request is looked up exactly first,
    /// then loosely.</para>
    ///
    /// <para>Several entries may share one loose key. A file repeats the same
    /// words with different tags - a table-of-contents entry and the heading it
    /// links to - and until 2026-12-18 the last one staged took the slot, so one
    /// row's tags were served to the other. Each is now kept, and a request
    /// takes the one whose source is its own, then one whose source has the same
    /// tag pattern, then one staged without tags. What is done when only
    /// another row's translation is there is <see cref="TagShape.PlanFor"/>'s
    /// business.</para>
    ///
    /// <para>Held in memory only, for as long as memoQ runs. Nothing is written
    /// to disk, so there is no stored format to keep readable.</para>
    /// </summary>
    internal static class StagedTranslations
    {
        internal sealed class Entry
        {
            public string Source;      // tagged source text as staged
            public string Target;      // tagged target text
            public string Label;       // who staged it, e.g. "Claude"
            public string LangPair;
            public DateTime StagedUtc;
            public int TimesServed;

            /// <summary>The live row it was staged for, when it was staged by row id: the part id, with "#n" for sentence n of it.</summary>
            public string PartId;

            /// <summary>What was done about its tags the last time memoQ asked for it; null when nothing needed doing.</summary>
            public string TagNote;

            /// <summary>How many staged entries have these words, this one included. Filled in copies.</summary>
            public int Variants;

            internal string ExactKey, LooseKey, Shape;
            internal long Order;
        }

        /// <summary>One pair to stage.</summary>
        internal sealed class Pair
        {
            public string Source, Target, PartId;

            /// <summary>
            /// Staged for a row whose tags are not known yet, by its words: kept
            /// under its row id as well, so a pair for another row with the same
            /// words does not replace it.
            /// </summary>
            public bool ByWordsForRow;
        }

        /// <summary>How a request found its entry.</summary>
        internal enum Match
        {
            None,
            /// <summary>The entry's source is the request, character for character.</summary>
            Exact,
            /// <summary>Same words, same tag pattern.</summary>
            Shape,
            /// <summary>Same words, staged without tags.</summary>
            Words,
            /// <summary>Same words, staged for a row with different tags.</summary>
            OtherRow
        }

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>The same entries by their loose key: every variant of the same words.</summary>
        private static readonly Dictionary<string, List<Entry>> _loose =
            new Dictionary<string, List<Entry>>(StringComparer.Ordinal);

        private static long _order;

        // A tag starts with a letter or "/": memoQ's XML escapes a literal "<" as
        // "&lt;", and the live link's "a < b" must survive as text, not be cut out.
        private static readonly Regex TagMarkup = new Regex("</?[A-Za-z_][^<>]*>", RegexOptions.Compiled);
        private static readonly Regex SpecChar = new Regex(@"<spec_char\s+val=""([^""]*)""\s*/>", RegexOptions.Compiled);

        /// <summary>
        /// <paramref name="text"/> with inline tags removed and XML escapes undone:
        /// what memoQ's segment XML and the live link's text have in common. A
        /// special character memoQ sends as a tag (<c>&lt;spec_char val="&amp;amp;"/&gt;</c>)
        /// is the character itself in the live link, so it becomes its value, not nothing.
        /// </summary>
        internal static string Loose(string text)
        {
            var specials = SpecChar.Replace(text ?? "", m => m.Groups[1].Value);
            return WebUtility.HtmlDecode(TagMarkup.Replace(specials, ""));
        }

        /// <summary>Whether <paramref name="text"/> carries any inline tag markup.</summary>
        internal static bool HasTags(string text)
        {
            return !string.IsNullOrEmpty(text) && TagMarkup.IsMatch(text);
        }

        /// <summary>Far beyond any real document; a bound, not a budget.</summary>
        private const int MaxEntries = 20000;

        private static string KeyOf(string source, string langPair)
        {
            // Whitespace-normalised so a trailing space in the editor does not
            // orphan a staged translation; case preserved because case is text.
            var text = (source ?? "").Trim();
            while (text.Contains("  ")) text = text.Replace("  ", " ");
            return langPair + "\u001F" + text;
        }

        /// <summary>Stage a batch. Returns how many were accepted.</summary>
        public static int Stage(IEnumerable<KeyValuePair<string, string>> pairs, string langPair, string label)
        {
            if (pairs == null) return 0;
            return Stage(pairs.Select(p => new Pair { Source = p.Key, Target = p.Value }), langPair, label, null);
        }

        /// <summary>
        /// Stage a batch. Returns how many were accepted.
        /// <paramref name="sameWordsOtherTags"/>, when given, receives the words
        /// of each pair that now shares them with a staged pair whose target has
        /// different tags, where one of the two was staged WITHOUT tags in its
        /// source: nothing then says which row each is for.
        /// </summary>
        public static int Stage(IEnumerable<Pair> pairs, string langPair, string label, List<string> sameWordsOtherTags)
        {
            return Stage(pairs, langPair, label, sameWordsOtherTags, null);
        }

        /// <summary>
        /// As above. <paramref name="replaced"/>, when given, receives the words
        /// of each pair that took the place of a DIFFERENT translation staged
        /// for the same source under another row id: rows with the same source,
        /// tags included, share one staged translation, and nothing may be
        /// dropped without saying so.
        /// </summary>
        public static int Stage(IEnumerable<Pair> pairs, string langPair, string label,
            List<string> sameWordsOtherTags, List<string> replaced)
        {
            if (pairs == null) return 0;

            var accepted = 0;
            lock (_lock)
            {
                foreach (var pair in pairs)
                {
                    if (pair == null || string.IsNullOrWhiteSpace(pair.Source) || pair.Target == null) continue;

                    var exactKey = KeyOf(pair.Source, langPair)
                        + (pair.ByWordsForRow && !string.IsNullOrEmpty(pair.PartId) ? "\u0002" + pair.PartId : "");
                    _entries.TryGetValue(exactKey, out var old);
                    if (old == null && _entries.Count >= MaxEntries) continue;

                    if (old != null && replaced != null
                        && !string.IsNullOrEmpty(old.PartId) && !string.IsNullOrEmpty(pair.PartId)
                        && !string.Equals(old.PartId, pair.PartId, StringComparison.Ordinal)
                        && !string.Equals(old.Target, pair.Target, StringComparison.Ordinal))
                        replaced.Add(Loose(pair.Source).Trim());

                    var entry = new Entry
                    {
                        Source = pair.Source,
                        Target = pair.Target,
                        Label = string.IsNullOrWhiteSpace(label) ? "staged" : label.Trim(),
                        LangPair = langPair,
                        StagedUtc = DateTime.UtcNow,
                        PartId = pair.PartId,
                        ExactKey = exactKey,
                        LooseKey = KeyOf(Loose(pair.Source), langPair),
                        Shape = TagShape.Of(pair.Source),
                        Order = ++_order
                    };

                    // Staged again: the new one replaces the old in both indexes.
                    if (old != null) Unindex(old);

                    _entries[exactKey] = entry;
                    _changes++;
                    if (!_loose.TryGetValue(entry.LooseKey, out var variants))
                        _loose[entry.LooseKey] = variants = new List<Entry>(1);
                    variants.Add(entry);
                    accepted++;

                    if (sameWordsOtherTags != null && variants.Count > 1)
                    {
                        var mine = TagShape.Of(entry.Target);
                        var clash = variants.Any(v => !ReferenceEquals(v, entry)
                            && (!HasTags(v.Source) || !HasTags(entry.Source))
                            && !string.Equals(TagShape.Of(v.Target), mine, StringComparison.Ordinal));
                        if (clash) sameWordsOtherTags.Add(Loose(entry.Source).Trim());
                    }
                }
            }
            return accepted;
        }

        private static void Unindex(Entry entry)
        {
            if (!_loose.TryGetValue(entry.LooseKey, out var variants)) return;
            variants.Remove(entry);
            if (variants.Count == 0) _loose.Remove(entry.LooseKey);
        }

        /// <summary>The staged translation for this source, or null. Serving marks it delivered but keeps it — memoQ asks repeatedly.</summary>
        public static Entry TryGet(string source, string langPair)
        {
            return TryGet(source, langPair, out _);
        }

        /// <summary>
        /// As <see cref="TryGet(string,string)"/>, saying whether the match was
        /// loose - found only once tags and escapes were set aside.
        /// </summary>
        public static Entry TryGet(string source, string langPair, out bool loose)
        {
            lock (_lock)
            {
                var entry = Find(source, langPair, out var how);
                loose = how != Match.Exact && how != Match.None;
                if (entry != null) entry.TimesServed++;
                return entry;
            }
        }

        /// <summary>Like <see cref="TryGet(string,string)"/> but without counting a delivery — for listings.</summary>
        public static Entry TryGetPeek(string source, string langPair)
        {
            return Find(source, langPair, out _);
        }

        /// <summary>
        /// The entry a request should be answered from, and how it was found.
        /// Counts nothing: the caller says what became of it with
        /// <see cref="NoteServed"/>.
        /// </summary>
        public static Entry Find(string source, string langPair, out Match how)
        {
            how = Match.None;
            lock (_lock)
            {
                if (_entries.TryGetValue(KeyOf(source, langPair), out var exact))
                {
                    how = Match.Exact;
                    return exact;
                }

                if (!_loose.TryGetValue(KeyOf(Loose(source), langPair), out var variants) || variants.Count == 0)
                    return null;

                // The newest of each kind: a pair staged again for the same row
                // under another spelling of its source wins over the old one.
                var shape = TagShape.Of(source);
                Entry sameShape = null, untagged = null, other = null;

                // Among several of a kind, one whose translation carries exactly
                // this request's tags was written for this row: it goes before a
                // newer one that was not. (Pairs staged by row id before memoQ's
                // row order said which row has which tags are all "untagged".)
                var several = variants.Count > 1;
                bool Whole(Entry v)
                {
                    if (!several) return false;
                    var fit = TagShape.Fit(source, v.Target);
                    return fit.Valid && fit.Missing == 0;
                }
                bool Better(Entry v, Entry best)
                {
                    if (best == null) return true;
                    if (!several) return v.Order > best.Order;
                    var mine = Whole(v); var theirs = Whole(best);
                    return mine != theirs ? mine : v.Order > best.Order;
                }

                foreach (var v in variants)
                {
                    if (string.Equals(v.Shape, shape, StringComparison.Ordinal)) { if (Better(v, sameShape)) sameShape = v; }
                    else if (!HasTags(v.Source)) { if (Better(v, untagged)) untagged = v; }
                    else if (other == null || v.Order > other.Order) other = v;
                }

                if (sameShape != null) { how = Match.Shape; return sameShape; }
                if (untagged != null) { how = Match.Words; return untagged; }
                how = Match.OtherRow;
                return other;
            }
        }

        /// <summary>Records what became of a request answered from <paramref name="entry"/>.</summary>
        public static void NoteServed(Entry entry, bool delivered, string tagNote)
        {
            if (entry == null) return;
            lock (_lock)
            {
                if (delivered) entry.TimesServed++;
                entry.TagNote = tagNote;
            }
        }

        private static long _changes;

        /// <summary>Goes up whenever a pair is staged or the staging is cleared: for "has anything changed".</summary>
        public static long Changes
        {
            get { lock (_lock) return _changes; }
        }

        /// <summary>The order number of the newest entry staged: an entry with a higher one was staged after this moment.</summary>
        public static long LatestOrder
        {
            get { lock (_lock) return _order; }
        }

        /// <summary>Every staged entry with the words of <paramref name="source"/>, oldest first. Copies.</summary>
        public static List<Entry> VariantsOf(string source, string langPair)
        {
            lock (_lock)
            {
                return _loose.TryGetValue(KeyOf(Loose(source), langPair), out var variants)
                    ? variants.OrderBy(v => v.Order).Select(v => Copy(v, variants.Count)).ToList()
                    : new List<Entry>();
            }
        }

        /// <summary>
        /// memoQ's own tagged forms of each source it has asked about for this
        /// language pair, by loose key - every distinct one. The same words can
        /// be requested with different tags, and until 2026-12-18 this kept only
        /// the first, which is how one row came to be shown another row's tags.
        /// Built once per call: thousands of captured rows, not a lookup per row.
        /// Only forms that differ from their loose text are kept.
        /// </summary>
        internal static Dictionary<string, List<string>> CapturedTaggedForms(string langPair)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var doc in CaptureStore.Snapshot())
            {
                // Whole pairs compared: memoQ's codes carry hyphens of their own
                // ("eng-GB"), so a joined pair cannot be split back reliably.
                var docPair = (doc.SourceLangCode ?? "?") + "-" + (doc.TargetLangCode ?? "?");
                if (!string.Equals(docPair, langPair, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var tagged in doc.Sources)
                {
                    if (string.IsNullOrEmpty(tagged)) continue;
                    var loose = Loose(tagged);
                    if (string.Equals(loose.Trim(), tagged.Trim(), StringComparison.Ordinal)) continue;
                    var key = KeyOf(loose, "");
                    if (!map.TryGetValue(key, out var forms)) map[key] = forms = new List<string>(1);
                    if (!forms.Contains(tagged)) forms.Add(tagged);
                }
            }
            return map;
        }

        /// <summary>memoQ's tagged forms of <paramref name="source"/> from a <see cref="CapturedTaggedForms"/> map; empty when none.</summary>
        internal static List<string> TaggedFormsOf(Dictionary<string, List<string>> captured, string source)
        {
            if (captured == null || captured.Count == 0 || string.IsNullOrEmpty(source)) return NoForms;
            return captured.TryGetValue(KeyOf(Loose(source), ""), out var forms) ? forms : NoForms;
        }

        private static readonly List<string> NoForms = new List<string>(0);

        public static List<Entry> Snapshot(string langPair)
        {
            lock (_lock)
            {
                return _entries.Values
                    .Where(e => langPair == null || e.LangPair == langPair)
                    .OrderBy(e => e.Order)
                    .Select(e => Copy(e, _loose.TryGetValue(e.LooseKey, out var variants) ? variants.Count : 1))
                    .ToList();
            }
        }

        /// <summary>How many pairs are staged, without copying them.</summary>
        public static int Count
        {
            get { lock (_lock) return _entries.Count; }
        }

        private static Entry Copy(Entry e, int variants)
        {
            return new Entry
            {
                Source = e.Source,
                Target = e.Target,
                Label = e.Label,
                LangPair = e.LangPair,
                StagedUtc = e.StagedUtc,
                TimesServed = e.TimesServed,
                PartId = e.PartId,
                TagNote = e.TagNote,
                Variants = variants,
                ExactKey = e.ExactKey,
                LooseKey = e.LooseKey,
                Shape = e.Shape,
                Order = e.Order
            };
        }

        public static int Clear()
        {
            lock (_lock)
            {
                var n = _entries.Count;
                _entries.Clear();
                _loose.Clear();
                _changes++;
                return n;
            }
        }
    }
}
