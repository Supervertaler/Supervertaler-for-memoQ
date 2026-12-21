using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// One answer to the question a translator actually asks before confirming a
    /// document: did my translations land, and where did they not.
    ///
    /// <para>Before this, answering it meant reading every document's rows,
    /// reading the staged list, and joining the two by hand - once per check, and
    /// a real job needed the check three times. Worse, the staged list was too
    /// large to read at all, so the join could not be done from the tools alone.</para>
    ///
    /// <para>This compares the live grid against what is staged and reports the
    /// four outcomes that matter. It is deliberately a verdict rather than a dump:
    /// the counts are always returned, the rows are capped, and the rows it
    /// returns are the problems rather than the successes.</para>
    ///
    /// <para><b>Paragraphs, judged by their rows.</b> The live view delivers
    /// paragraphs, and memoQ asks for translations per grid row. Once memoQ has
    /// asked about a paragraph's rows (<see cref="LiveRows"/>), each row is
    /// looked up on its own and the paragraph matches when every staged row's
    /// translation is in its target. A paragraph memoQ splits but has not asked
    /// about yet still reads as "not staged"; the note says so.</para>
    ///
    /// <para><b>Words, not tags.</b> The live view's target has none of memoQ's
    /// tags, and a staged target has them, so comparing the two strings called
    /// 119 correct rows of one job "differs". The words are compared; what was
    /// done about a row's tags when it was delivered is reported separately, as
    /// <see cref="Result.TagProblems"/>.</para>
    /// </summary>
    internal static class StagingVerdict
    {
        /// <summary>What happened to one row.</summary>
        public sealed class Row
        {
            public string PartId;
            public string DocumentName;
            public string Source;

            /// <summary>matches, differs, empty, partly_staged, not_staged or not_staged_and_empty.</summary>
            public string Verdict;
        }

        /// <summary>A row whose staged translation was delivered with its tags changed, incomplete, or not at all.</summary>
        public sealed class TagProblem
        {
            public string PartId;
            public int Sentence;
            public string DocumentName;
            public string TaggedSource;
            public string StagedTarget;
            public string Note;
        }

        public sealed class Document
        {
            public string Name;
            public Guid Guid;
            public int Rows, Matches, Differs, Empty, NotStaged;
        }

        public sealed class Result
        {
            public List<Document> Documents = new List<Document>();
            public List<Row> Problems = new List<Row>();
            public int TotalRows, TotalMatches, TotalDiffers, TotalEmpty, TotalNotStaged;
            public bool Truncated;

            public List<TagProblem> TagProblems = new List<TagProblem>();
            public int TotalTagProblems;
        }

        /// <summary>
        /// Compares every live document, or one of them, against what is staged.
        /// <paramref name="maxProblems"/> caps the rows returned, never the counts.
        /// </summary>
        public static Result Build(Guid? onlyDocument, int maxProblems)
        {
            var result = new Result();

            var open = PreviewStore.Documents();
            foreach (var document in open)
            {
                if (onlyDocument.HasValue && document.DocumentGuid != onlyDocument.Value) continue;

                var pair = (document.SourceLangCode ?? "?") + "-" + (document.TargetLangCode ?? "?");
                var summary = new Document { Name = document.DocumentName, Guid = document.DocumentGuid };

                foreach (var paragraph in LiveRows.For(document, open))
                {
                    var row = paragraph.Part;
                    summary.Rows++;

                    var target = LiveRows.Words(row.Target);
                    var verdict = VerdictFor(paragraph, pair, target);

                    for (var n = 0; n < paragraph.Sentences.Count; n++)
                    {
                        var held = paragraph.Sentences[n].Row;
                        if (held?.TagNote == null) continue;

                        result.TotalTagProblems++;
                        if (result.TagProblems.Count < maxProblems)
                            result.TagProblems.Add(new TagProblem
                            {
                                PartId = row.PartId,
                                Sentence = paragraph.Sentences.Count > 1 ? n + 1 : 0,
                                DocumentName = document.DocumentName,
                                TaggedSource = held.Source,
                                StagedTarget = held.StagedTarget,
                                Note = held.TagNote
                            });
                        else result.Truncated = true;
                    }

                    switch (verdict)
                    {
                        case "matches": summary.Matches++; break;
                        case "differs": summary.Differs++; break;
                        case "empty": summary.Empty++; break;
                        default: summary.NotStaged++; break;
                    }

                    // Only the problems are listed. A row that matches needs no
                    // further attention and listing it is what made the old
                    // answer too large to read.
                    if (verdict == "matches") continue;

                    if (result.Problems.Count < maxProblems)
                        result.Problems.Add(new Row
                        {
                            PartId = row.PartId,
                            DocumentName = document.DocumentName,
                            Source = Short(row.Source),
                            Verdict = verdict
                        });
                    else result.Truncated = true;
                }

                result.Documents.Add(summary);
                result.TotalRows += summary.Rows;
                result.TotalMatches += summary.Matches;
                result.TotalDiffers += summary.Differs;
                result.TotalEmpty += summary.Empty;
                result.TotalNotStaged += summary.NotStaged;
            }

            return result;
        }

        /// <summary>
        /// One paragraph against what is staged, by its words.
        /// <paramref name="target"/> is the paragraph's target, as words.
        /// </summary>
        private static string VerdictFor(LiveRows.Paragraph paragraph, string pair, string target)
        {
            // Each row memoQ asked about on its own; a paragraph nothing is
            // known about, by its whole text.
            var sources = paragraph.Sentences.Count > 0
                ? paragraph.Sentences.Select(s => s.LookupSource).ToList()
                : new List<string> { paragraph.Part.Source };

            int staged = 0, landed = 0;
            foreach (var source in sources)
            {
                var variants = StagedTranslations.VariantsOf(source, pair);
                if (variants.Count == 0) continue;
                staged++;

                // Any variant of these words counts: which one a row was given
                // depends on its tags, and the words are what is compared here.
                if (variants.Any(v => Lands(LiveRows.Words(v.Target), target, sources.Count == 1))) landed++;
            }

            if (staged == 0)
            {
                // Staged by the paragraph's whole text, which memoQ then split.
                var whole = paragraph.Sentences.Count > 1
                    ? StagedTranslations.VariantsOf(paragraph.Part.Source, pair) : null;
                if (whole == null || whole.Count == 0) return target.Length == 0 ? "not_staged_and_empty" : "not_staged";
                if (target.Length == 0) return "empty";
                return whole.Any(v => Lands(LiveRows.Words(v.Target), target, true)) ? "matches" : "differs";
            }

            if (target.Length == 0) return "empty";
            if (landed < staged) return "differs";
            return staged < sources.Count ? "partly_staged" : "matches";
        }

        /// <summary>Whether a staged translation is what the target says: the whole of it, or for one row of several, part of it.</summary>
        internal static bool Lands(string staged, string target, bool whole)
        {
            if (staged.Length == 0) return false;

            // A character memoQ's preview channel garbled is no difference.
            target = LiveRows.Mend(target, staged);
            return whole
                ? string.Equals(staged, target, StringComparison.Ordinal)
                : target.IndexOf(staged, StringComparison.Ordinal) >= 0;
        }

        // ---- after a Send to memoQ ------------------------------------------

        /// <summary>A staged row that did not land after a send, and why, when that can be told.</summary>
        public sealed class SendRow
        {
            // No row number: the live view's paragraphs are not memoQ's rows (a
            // line-break tag splits one row into two paragraphs, and rows memoQ
            // never asked about cannot be counted), so any number given here
            // could name the wrong row. The opening words find it.
            public string PartId;
            public int Sentence;
            public string Source;

            /// <summary>not_asked, tags, not_delivered, empty or differs.</summary>
            public string Reason;
            public string Explanation;
        }

        public sealed class SendResult
        {
            public string DocumentName;
            public int Staged, Landed;
            public List<SendRow> NotLanded = new List<SendRow>();
            public bool Truncated;

            /// <summary>When the live link last brought anything for this document.</summary>
            public DateTime LastUpdateUtc;
        }

        /// <summary>A row may run over at most this many paragraph breaks (line-break tags) and still be found.</summary>
        internal const int MostBreaksInARow = 3;

        /// <summary>
        /// One row of a document as the live link shows it: a sentence of a
        /// paragraph, a whole paragraph that was staged whole, or a row memoQ
        /// splits at a line break over two or more paragraphs, joined.
        /// </summary>
        internal sealed class Item
        {
            public string PartId;
            /// <summary>From 1 when the paragraph holds several rows, else 0.</summary>
            public int Sentence;
            /// <summary>Where the row starts in its (first) paragraph's source, and how long it is there: for go to.</summary>
            public int SourceStart, SourceLength;
            /// <summary>The source as the live view has it; a joined row in its parts, one per paragraph.</summary>
            public List<string> SourceParts = new List<string>();
            /// <summary>The live target to show: the paragraph's (several parts for a joined row).</summary>
            public List<string> TargetParts = new List<string>();
            /// <summary>The paragraph holds several rows, and its target is theirs together.</summary>
            public bool TargetShared;
            public bool Joined;
            public CaptureStore.Row Row;
            public List<StagedTranslations.Entry> Variants;
            /// <summary>What a staged translation is compared with: the target's words, without spaces for a joined row.</summary>
            public string CompareTarget;
            public bool CompareWhole, Squeezed;
            /// <summary>Every paragraph the row covers, and where in each (for the active row).</summary>
            public List<KeyValuePair<string, int[]>> Spans = new List<KeyValuePair<string, int[]>>();

            public string Source(string between) => string.Join(between, SourceParts);
            public bool TargetEmpty => CompareTarget.Length == 0;

            public bool Lands() => Variants.Any(v => LandsOne(this, v));
        }

        /// <summary>Whether <paramref name="v"/>'s words are in the row's live target.</summary>
        internal static bool LandsOne(Item item, StagedTranslations.Entry v)
        {
            var words = LiveRows.Words(v.Target);
            return Lands(item.Squeezed ? Squeeze(words) : words, item.CompareTarget, item.CompareWhole);
        }

        /// <summary>
        /// Every row of <paramref name="document"/>, in order, with its staged
        /// translations. A row memoQ split at a line break is joined only once
        /// memoQ has asked about it (it is then a captured row no paragraph
        /// holds); before that its halves are rows of their own. Linear: a
        /// dictionary lookup per row, a bounded few per paragraph break.
        /// </summary>
        internal static List<Item> Items(PreviewStore.Part document, IList<PreviewStore.Part> open, out DateTime lastUpdateUtc)
        {
            var pair = (document.SourceLangCode ?? "?") + "-" + (document.TargetLangCode ?? "?");
            var rows = LiveRows.RowsFor(document, open);
            var paragraphs = LiveRows.Build(PreviewStore.Rows(document.DocumentGuid), rows);
            lastUpdateUtc = DateTime.MinValue;

            // The rows no paragraph holds, by their words without spaces: candidates for a split row.
            var placed = new HashSet<CaptureStore.Row>(paragraphs.SelectMany(p => p.Sentences).Where(s => s.Row != null).Select(s => s.Row));
            var unplaced = new Dictionary<string, CaptureStore.Row>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (placed.Contains(row)) continue;
                var key = Squeeze(LiveRows.Words(row.Source));
                if (key.Length > 0 && !unplaced.ContainsKey(key)) unplaced[key] = row;
            }

            var items = new List<Item>(paragraphs.Count);
            var skipHead = false;
            for (var i = 0; i < paragraphs.Count; i++)
            {
                var paragraph = paragraphs[i];
                var part = paragraph.Part;
                if (part.UpdatedUtc > lastUpdateUtc) lastUpdateUtc = part.UpdatedUtc;
                var count = paragraph.Sentences.Count;
                var target = LiveRows.Words(part.Target);

                var join = unplaced.Count > 0 && !(skipHead && count == 1) ? JoinFrom(paragraphs, i, unplaced, pair) : null;
                var from = skipHead ? 1 : 0;
                var to = join != null ? count - 1 : count;

                var sentences = new List<Item>();
                var anyStaged = false;
                for (var n = from; n < to; n++)
                {
                    var s = paragraph.Sentences[n];
                    var item = new Item
                    {
                        PartId = part.PartId, Sentence = count > 1 ? n + 1 : 0, SourceStart = s.Start, SourceLength = s.Length,
                        Row = s.Row, Variants = StagedTranslations.VariantsOf(s.LookupSource, pair),
                        CompareTarget = target, CompareWhole = count == 1, TargetShared = count > 1
                    };
                    item.SourceParts.Add(s.Source);
                    item.TargetParts.Add(part.Target ?? "");
                    item.Spans.Add(new KeyValuePair<string, int[]>(part.PartId, new[] { s.Start, s.Length }));
                    anyStaged |= item.Variants.Count > 0;
                    sentences.Add(item);
                }

                // Staged as the whole paragraph, which memoQ then split into rows: one row.
                List<StagedTranslations.Entry> whole = null;
                if (!anyStaged && count > 1 && from == 0 && join == null)
                    whole = StagedTranslations.VariantsOf(part.Source, pair);
                if (whole != null && whole.Count > 0)
                {
                    var item = new Item
                    {
                        PartId = part.PartId, SourceStart = 0, SourceLength = 0, Row = paragraph.Sentences[0].Row, Variants = whole,
                        CompareTarget = target, CompareWhole = true
                    };
                    item.SourceParts.Add(part.Source ?? "");
                    item.TargetParts.Add(part.Target ?? "");
                    item.Spans.Add(new KeyValuePair<string, int[]>(part.PartId, new[] { 0, (part.Source ?? "").Length }));
                    items.Add(item);
                }
                else items.AddRange(sentences);

                skipHead = false;
                if (join == null) continue;
                items.Add(join.Item);
                if (paragraphs[join.Last].Sentences.Count == 1) i = join.Last;
                else { i = join.Last - 1; skipHead = true; }
            }
            return items;
        }

        private sealed class Join
        {
            public Item Item;
            public int Last;
        }

        /// <summary>
        /// A captured row that starts in the last, unplaced stretch of paragraph
        /// <paramref name="i"/> and ends at the start of a later one (up to
        /// <see cref="MostBreaksInARow"/> breaks), compared without spaces, since
        /// the line-break tag stands where a space or nothing was. Null if none.
        /// </summary>
        private static Join JoinFrom(List<LiveRows.Paragraph> paragraphs, int i, Dictionary<string, CaptureStore.Row> unplaced, string pair)
        {
            var first = paragraphs[i];
            if (first.Sentences.Count == 0) return null;
            var tail = first.Sentences[first.Sentences.Count - 1];
            if (tail.Known) return null;

            var joined = Squeeze(tail.Words);
            for (var j = i + 1; j < paragraphs.Count && j <= i + MostBreaksInARow; j++)
            {
                var next = paragraphs[j];
                if (next.Sentences.Count == 0 || next.Sentences[0].Known) return null;
                joined += Squeeze(next.Sentences[0].Words);

                if (unplaced.TryGetValue(joined, out var row))
                {
                    unplaced.Remove(joined);
                    var item = new Item
                    {
                        PartId = first.Part.PartId, Sentence = first.Sentences.Count > 1 ? first.Sentences.Count : 0,
                        SourceStart = tail.Start, SourceLength = tail.Length, Row = row, Joined = true, Squeezed = true,
                        Variants = StagedTranslations.VariantsOf(row.Source, pair),
                        CompareWhole = first.Sentences.Count == 1 && next.Sentences.Count == 1,
                        TargetShared = first.Sentences.Count > 1 || next.Sentences.Count > 1
                    };
                    var target = new StringBuilder();
                    for (var k = i; k <= j; k++)
                    {
                        var p = paragraphs[k];
                        var s = k == i ? tail : p.Sentences[0];
                        item.SourceParts.Add(s.Source);
                        item.TargetParts.Add(p.Part.Target ?? "");
                        item.Spans.Add(new KeyValuePair<string, int[]>(p.Part.PartId, new[] { s.Start, s.Length }));
                        target.Append(Squeeze(LiveRows.Words(p.Part.Target)));
                    }
                    item.CompareTarget = target.ToString();
                    return new Join { Item = item, Last = j };
                }
                if (next.Sentences.Count > 1) return null;
            }
            return null;
        }

        /// <summary>
        /// After a send: every row of <paramref name="document"/> that has a
        /// staged translation, compared by its words with the live link, and for
        /// each that did not land the reason, from what the plugin recorded when
        /// memoQ asked about the row. <paramref name="sinceBatch"/> is the last
        /// request before the send: a row whose last request is no later was not
        /// asked about during it. Rows as <see cref="Items"/> finds them.
        /// </summary>
        public static SendResult ForSend(PreviewStore.Part document, long sinceBatch, int maxRows)
        {
            var result = new SendResult { DocumentName = document.DocumentName };
            foreach (var item in Items(document, PreviewStore.Documents(), out result.LastUpdateUtc))
            {
                if (item.Variants.Count == 0) continue;
                result.Staged++;
                if (item.Lands()) { result.Landed++; continue; }
                if (result.NotLanded.Count >= maxRows) { result.Truncated = true; continue; }

                var reason = WhyNot(item.Row, item.TargetEmpty, sinceBatch);
                result.NotLanded.Add(new SendRow
                {
                    PartId = item.PartId,
                    Sentence = item.Sentence,
                    Source = Short(item.Source(" ")),
                    Reason = reason.Key,
                    Explanation = reason.Value
                });
            }
            return result;
        }

        private static string Squeeze(string words) => (words ?? "").Replace(" ", "");

        /// <summary>
        /// Why a staged row's words are not in memoQ, from the plugin's record
        /// of the row. memoQ tells a plugin nothing about a row it does not ask
        /// for, so a locked row and one a filter left out read the same.
        /// </summary>
        internal static KeyValuePair<string, string> WhyNot(CaptureStore.Row row, bool empty, long sinceBatch)
        {
            if (row != null && row.TagNote != null && row.Delivered == null)
                return new KeyValuePair<string, string>("tags",
                    "Not delivered: the staged translation's tags are not this row's own. Stage it again with this row's tags.");
            if (row == null || row.LastAskedBatch <= sinceBatch)
                return new KeyValuePair<string, string>("not_asked",
                    "memoQ did not ask for this row during the send. It may be locked, or left out of Pre-translate.");
            if (row.Delivered == null)
                return new KeyValuePair<string, string>("not_delivered",
                    "memoQ asked for this row, but no staged translation matched it exactly when it did.");
            if (empty)
                return new KeyValuePair<string, string>("empty", "Delivered, but the row is empty in memoQ.");
            return new KeyValuePair<string, string>("differs",
                "Delivered, but memoQ shows other text: changed in memoQ since, or memoQ kept a match of its own.");
        }

        /// <summary>A sentence a person can act on, rather than four numbers.</summary>
        public static string Note(Result r)
        {
            var note = WordsNote(r);
            if (r.TotalTagProblems == 0) return note;

            return note + " Separately, " + r.TotalTagProblems + " row(s) were answered from a staged translation whose tags "
                 + "were not that row's own: see tagProblems, which says for each whether its tags were rebuilt from the row, "
                 + "left out, or the translation was not delivered. Stage those rows again with the tags of their taggedSource.";
        }

        private static string WordsNote(Result r)
        {
            if (r.TotalRows == 0)
                return "No live document. Open the project in memoQ with the Supervertaler preview tool connected.";

            if (r.TotalEmpty > 0)
                return r.TotalEmpty + " row(s) are EMPTY although a translation is staged for them - that is the "
                     + "shape of a Pre-translate that cleared them. Check those first.";

            if (r.TotalNotStaged > 0)
                return r.TotalNotStaged + " row(s) have nothing staged, or not for every sentence (partly_staged). Some of "
                     + "those are real gaps; others are paragraphs memoQ splits into several grid rows that it has not asked "
                     + "about yet, so their sentences cannot be looked up one by one. Run Pre-translate once: get_segments "
                     + "then lists each such paragraph's sentences, and this check judges them row by row.";

            if (r.TotalDiffers > 0)
                return r.TotalDiffers + " row(s) differ in their WORDS from what was staged (tags are not compared here), "
                     + "which usually means somebody edited them in memoQ after the fact. That is normal on a reviewed document.";

            return "Every live row carries the words of its staged translation.";
        }

        private static string Short(string text)
        {
            var one = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return one.Length <= 80 ? one : one.Substring(0, 77) + "…";
        }
    }
}
