using System;
using System.Collections.Generic;
using System.Linq;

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
        private static bool Lands(string staged, string target, bool whole)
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
            /// <summary>The row's place in the document, from 1, counting each grid row memoQ asked about and each stretch it did not.</summary>
            public int Number;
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

        /// <summary>
        /// After a send: every row of <paramref name="document"/> that has a
        /// staged translation, compared by its words with the live link, as
        /// <see cref="Build"/> compares them, and for each that did not land the
        /// reason, from what the plugin recorded when memoQ asked about the row.
        /// <paramref name="sinceBatch"/> is the last request before the send: a
        /// row whose last request is no later was not asked about during it.
        /// Linear in the document: one dictionary lookup per row.
        /// </summary>
        public static SendResult ForSend(PreviewStore.Part document, long sinceBatch, int maxRows)
        {
            var result = new SendResult { DocumentName = document.DocumentName };
            var open = PreviewStore.Documents();
            var pair = (document.SourceLangCode ?? "?") + "-" + (document.TargetLangCode ?? "?");

            foreach (var paragraph in LiveRows.For(document, open))
            {
                var part = paragraph.Part;
                if (part.UpdatedUtc > result.LastUpdateUtc) result.LastUpdateUtc = part.UpdatedUtc;
                var target = LiveRows.Words(part.Target);
                var count = paragraph.Sentences.Count;

                var anyStaged = false;
                for (var n = 0; n < count; n++)
                {
                    var s = paragraph.Sentences[n];
                    var variants = StagedTranslations.VariantsOf(s.LookupSource, pair);
                    if (variants.Count == 0) continue;
                    anyStaged = true;
                    Judge(result, part, s, n, count, variants, target, sinceBatch, maxRows);
                }

                // Staged as the whole paragraph, which memoQ then split into rows.
                if (!anyStaged && count > 1)
                {
                    var whole = StagedTranslations.VariantsOf(part.Source, pair);
                    if (whole.Count > 0) Judge(result, part, paragraph.Sentences[0], 0, 1, whole, target, sinceBatch, maxRows);
                }
            }
            return result;
        }

        private static void Judge(SendResult result, PreviewStore.Part part, LiveRows.Sentence s, int n, int count,
            List<StagedTranslations.Entry> variants, string target, long sinceBatch, int maxRows)
        {
            result.Staged++;
            if (target.Length > 0 && variants.Any(v => Lands(LiveRows.Words(v.Target), target, count == 1)))
            {
                result.Landed++;
                return;
            }
            if (result.NotLanded.Count >= maxRows) { result.Truncated = true; return; }

            var reason = WhyNot(s.Row, target.Length == 0, sinceBatch);
            result.NotLanded.Add(new SendRow
            {
                Number = s.Ordinal + 1,
                PartId = part.PartId,
                Sentence = count > 1 ? n + 1 : 0,
                Source = Short(s.Source),
                Reason = reason.Key,
                Explanation = reason.Value
            });
        }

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
