using System;
using MemoQ.Addins.Common.DataStructures;
using MemoQ.MTInterfaces;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// Answers a request from what is staged: the one place a staged translation
    /// becomes a segment, for Pre-translate and for the row the translator lands
    /// on alike.
    ///
    /// <para>What memoQ is handed is decided against the row it asked about,
    /// not against the words alone (<see cref="TagShape.PlanFor"/>): a
    /// translation staged for another row with the same words is given this
    /// row's tags, and when that cannot be done whole, nothing is sent and the
    /// row keeps what it had, with the reason under the grid. Before
    /// 2026-12-18 such a translation went to memoQ's converter as it was; the
    /// converter threw on the foreign tag numbers and the fallback delivered
    /// plain text, without the row's tags and without its special characters.</para>
    ///
    /// <para>What was done is recorded with the row
    /// (<see cref="CaptureStore.NoteTagOutcome"/>) and with the staged entry, so
    /// compare_staged_to_grid and get_staged can list the rows to look at.</para>
    /// </summary>
    internal static class StagedServing
    {
        internal const string WithheldMessage =
            "Supervertaler: a translation is staged for these words, but for a row with different tags, and it could not "
            + "be given this row's tags. Nothing was written. Stage this row again with its own tags (get_segments shows "
            + "them as taggedSource).";

        /// <summary>
        /// The result for <paramref name="source"/> from staging, or null when
        /// nothing is staged for it. <paramref name="tagged"/> is the source as
        /// memoQ's segment XML; <paramref name="documentKey"/> and
        /// <paramref name="rowId"/> say where to record the outcome and may be
        /// empty.
        /// </summary>
        public static TranslationResult TryServe(
            Segment source, string tagged, string langPair, string documentKey, Guid rowId)
        {
            var entry = StagedTranslations.Find(tagged, langPair, out var how);
            if (entry == null) return null;

            var plan = TagShape.PlanFor(tagged, entry.Target, how == StagedTranslations.Match.OtherRow);
            Segment translation = null;

            if (!plan.Withheld)
            {
                translation = Parse(plan.Text, source);

                // memoQ's converter refused text this side judged sound. Once
                // more with the row's own tags; then nothing rather than plain text.
                if (translation == null && plan.Note != TagShape.NoteRebuilt && plan.Note != TagShape.NoteAdded)
                {
                    var rebuilt = TagShape.Rebuild(tagged, plan.Text);
                    translation = rebuilt == null ? null : Parse(rebuilt, source);
                    plan = new TagShape.Plan
                    {
                        Text = translation == null ? null : rebuilt,
                        Note = translation == null ? TagShape.NoteWithheld : TagShape.NoteRebuilt
                    };
                }
                else if (translation == null)
                {
                    plan = new TagShape.Plan { Text = null, Note = TagShape.NoteWithheld };
                }
            }

            StagedTranslations.NoteServed(entry, !plan.Withheld, plan.Note);
            try { CaptureStore.NoteTagOutcome(documentKey, rowId, plan.Note, entry.Target, plan.Withheld); }
            catch (Exception ex) { PluginLog.Write("staged: the tag outcome could not be recorded", ex); }

            if (plan.Note != null)
                PluginLog.Write("staged: " + (how == StagedTranslations.Match.Exact ? "exact" : how.ToString().ToLowerInvariant())
                    + " match, " + plan.Note);

            if (plan.Withheld)
                return new TranslationResult { Exception = new MTException(WithheldMessage, WithheldMessage) };

            return new TranslationResult
            {
                Translation = translation,
                Info = entry.Label + " (staged via Supervertaler MCP" + (plan.Note == null ? "" : "; " + plan.Note) + ")"
            };
        }

        private static Segment Parse(string text, Segment source)
        {
            try { return TagBridge.FromTaggedTextStrict(text, source); }
            catch (Exception ex)
            {
                PluginLog.Write("staged: memoQ's converter refused the staged text (" + ex.GetType().Name + ")");
                return null;
            }
        }
    }
}
