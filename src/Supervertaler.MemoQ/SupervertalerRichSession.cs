using System;
using Supervertaler.Core;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MemoQ.Addins.Common.DataStructures;
using MemoQ.MTInterfaces;
using Supervertaler.MemoQ.Core;
using Supervertaler.MemoQ.Settings;

namespace Supervertaler.MemoQ
{
    /// <summary>
    /// The batch path, and the one that makes this plugin worth building.
    ///
    /// Each <see cref="TranslationBundle"/> arrives with its own context lists —
    /// termbase hits, forbidden terms, project metadata, neighbouring segments —
    /// so every request can be given the surroundings that a good patent or
    /// technical translation depends on, without the plugin ever touching the
    /// project.
    ///
    /// One LLM call per segment, run concurrently. Batching several segments into
    /// one call is cheaper and gives the model more to work with, but it also
    /// makes a single malformed response spoil a whole group and forces
    /// index-alignment logic that is easy to get subtly wrong. That is the next
    /// slice, once the round trip is proven; <c>BatchSize</c> is already in the
    /// settings waiting for it.
    /// </summary>
    internal sealed class SupervertalerRichSession : IRichSession, IRichSession2, IDisposable
    {
        private readonly EngineContext _context;

        public SupervertalerRichSession(EngineContext context)
        {
            _context = context;
        }

        public Task<IReadOnlyList<TranslationResult>> TranslateBundlesAsync(
            IReadOnlyList<TranslationBundle> bundles,
            CancellationToken cancellationToken)
        {
            return TranslateBundlesAsync(bundles, null, cancellationToken);
        }

        public async Task<IReadOnlyList<TranslationResult>> TranslateBundlesAsync(
            IReadOnlyList<TranslationBundle> bundles,
            IReadOnlyDictionary<string, string> parameters,
            CancellationToken cancellationToken)
        {
            if (bundles == null || bundles.Count == 0)
                return new List<TranslationResult>();

            PluginLog.Write($"TranslateBundlesAsync: {bundles.Count} bundle(s), "
                + $"{_context.SourceLangCode} -> {_context.TargetLangCode}"
                + (parameters != null && parameters.Count > 0
                    ? ", params: " + string.Join(", ", parameters.Select(p => p.Key + "=" + p.Value))
                    : string.Empty));

            LogContextShape(bundles[0]);

            // memoQ already limits how many sessions run at once via
            // IParallelEngine.MaxDegreeOfParallelism, but it can still hand a
            // single session a large list — so gate inside the session too.
            var gate = new SemaphoreSlim(Math.Max(1, _context.General.MaxParallelRequests));

            var tasks = bundles.Select(async bundle =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await SessionRunner
                        .TranslateAsync(bundle, _context, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Attach the failure to the individual result instead of
                    // throwing. memoQ shows it against that segment and carries on
                    // with the rest, which is what a translator wants from a
                    // 2,000-segment pre-translate run.
                    PluginLog.Write("Bundle translation failed", ex);
                    return new TranslationResult { Exception = ex };
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            return results;
        }

        /// <summary>
        /// One-off diagnostic: records which context kinds memoQ actually populates
        /// and in which of the two lists. The SDK documents the kinds but not the
        /// placement, and this is how we find out for real.
        /// </summary>
        private static void LogContextShape(TranslationBundle bundle)
        {
            if (bundle == null) return;

            var plain = bundle.PlainTextContext == null
                ? "(none)"
                : string.Join(", ", bundle.PlainTextContext.Where(i => i != null)
                    .GroupBy(i => i.Kind).Select(g => g.Key + " x" + g.Count()));

            var segs = bundle.SegmentContext == null
                ? "(none)"
                : string.Join(", ", bundle.SegmentContext.Where(i => i != null)
                    .GroupBy(i => i.Kind).Select(g => g.Key + " x" + g.Count()));

            PluginLog.Write($"  context: plainText[{plain}]  segment[{segs}]");
        }

        public void Dispose() { }
    }

    /// <summary>
    /// The single place a bundle becomes a translated segment. Shared by the
    /// interactive and batch sessions so both paths build prompts, call the model
    /// and re-tag the result identically.
    /// </summary>
    internal static class SessionRunner
    {
        /// <summary>
        /// How many confirmed pairs to show the model. Enough to establish a
        /// register and the recurring terms of a document; small enough that a
        /// 2,000-segment pre-translate does not turn every request into an essay.
        /// </summary>
        internal const int MaxRecalledPairs = 5;

        public static async Task<TranslationResult> TranslateAsync(
            TranslationBundle bundle,
            EngineContext context,
            CancellationToken cancellationToken,
            Guid rowId = default(Guid),
            int? rowStatus = null)
        {
            if (NothingToTranslate.Applies(bundle?.Source))
                return NothingToTranslate.Copy(bundle.Source);

            if (bundle?.Source == null || bundle.Source.IsEmptyText)
                return new TranslationResult { Translation = Segment.Empty, Confidence = 0 };

            var general = context.General;
            PluginLog.ModelInUse(general.Provider, general.Model);

            // Same plan as a batch takes (#7); one segment is one lookup in it.
            var structure = StructureMarkers.PlanFor(context);
            StructureMarkers.LogOnce(structure);

            var taggedSource = TagBridge.ToTaggedText(bundle.Source);

            // Write down what memoQ showed us — the only full-document view a
            // memoQ plugin can ever have. The MCP bridge and AutoPrompt read it.
            CaptureStore.Record(context, taggedSource);

            // And under memoQ's own id for the row, when it sent one.
            var documentKey = context.MemoryKey;
            if (rowId != Guid.Empty)
                CaptureStore.RecordRows(documentKey, context.SourceLangCode, context.TargetLangCode,
                    new[] { new CaptureStore.RowSeen { Id = rowId, Source = taggedSource, Status = rowStatus } });

            // A translation staged over the MCP bridge wins over cache and LLM
            // both: someone who could see the whole document already decided
            // what this segment should say.
            var staged = StagedServing.TryServe(
                bundle.Source, taggedSource,
                (context.SourceLangCode ?? "?") + "-" + (context.TargetLangCode ?? "?"), documentKey, rowId);
            if (staged != null)
            {
                PluginLog.Write(staged.Exception == null
                    ? "translate: served staged translation"
                    : "translate: staged translation not delivered - written for a row with other tags");
                return staged;
            }

            // Deliberately NOT gated on BridgeMode. That setting scopes to
            // Pre-translate (the batch path in BatchTranslator): it makes the
            // capture pass free. This single-segment path is what memoQ calls
            // when the translator lands on a row, and a live suggestion there is
            // wanted even in a chat-driven job — Claude's staged translation was
            // already served above if there was one; this is the fallback for
            // rows Claude has not covered.

            // What the translator has already confirmed in this document, most
            // similar first. This is the substitute for the terminology and
            // neighbouring-segment context that IRichSession2 would have carried:
            // fewer signals, but every one of them human-approved.
            var recalled = general.UseDocumentContext
                ? DocumentMemory.GetRelevant(context.MemoryKey, bundle.Source, MaxRecalledPairs)
                : null;

            // Our own glossary, via the TB plugin's index. memoQ will not hand an
            // MT plugin its terminology, so we are the terminology source.
            TermIndex.UseLanguages(context.SourceLangCode, context.TargetLangCode);
            var ownTerms = context.GlossaryForModel(
                TermIndex.FindForModel(TermbaseSelection.CurrentProject, TagBridge.ToTermText(bundle.Source)));
            context.WarnIfPromptFacesTheWrongWay();

            // A selected library prompt wins over the typed instructions; the
            // typed ones are the fallback when nothing is selected or the prompt
            // has gone missing.
            var instructions = PromptResolver.Resolve(
                general.PromptPath, general.SystemPrompt,
                PromptBuilder.DescribeLanguage(context.SourceLangCode),
                PromptBuilder.DescribeLanguage(context.TargetLangCode));

            // The same block as Pre-translate's, so a lookup and a batch share one
            // cached system half.
            var document = context.DocumentContextBlock();
            var prompt = PromptBuilder.Build(
                bundle, general, context.SourceLangCode, context.TargetLangCode,
                context.LastMetadata, recalled, ownTerms, instructions,
                context.KbContextBlock(),
                structure.Mode, structure.MarkerFor(bundle.Source.PlainText), document);

            // Its place in the queue for a server of the translator's own:
            // someone is looking at it, and it is not sent if the translator
            // confirms the segment while it waits (LocalQueue). Made before the
            // cache is asked, because for such a server it is also the key.
            var turn = TurnFor(context, bundle.Source.PlainText, taggedSource);

            // memoQ asks for the same segment more than once — twice within two
            // seconds merely for landing on it — so an identical prompt is served
            // from memory rather than paid for again. Keyed on the whole prompt,
            // so a segment whose terminology or recalled context has changed still
            // gets a fresh answer. A server of the translator's own is keyed on
            // the segment instead (LocalQueue.Identity): its prompt changes each
            // time a confirmed row becomes one of its examples, and on a computer
            // without a graphics card a second answer to the same segment costs
            // minutes, not cents.
            var cacheKey = LlmProviders.TakesEndpoint(general.Provider)
                ? LocalQueue.Identity(general, prompt.User, prompt.System, turn)
                : TranslationCache.Key(general.Provider, general.Model, general.Endpoint, prompt.System, prompt.User);

            if (TranslationCache.TryGet(cacheKey, out var cached))
            {
                PluginLog.Write($"translate: {bundle.Source.PlainText?.Length ?? 0} src chars – "
                    + $"served from cache (hits {TranslationCache.Hits}, misses {TranslationCache.Misses})");

                return new TranslationResult
                {
                    Translation = TagBridge.FromTaggedText(cached, bundle.Source),
                    Info = await LocalServer.ProviderLabelAsync(general).ConfigureAwait(false) + " / " + general.Model + Core.UpdateCheck.InfoSuffix()
                };
            }

            // Supervertaler.Core's client, shared with the Trados plugin: the same
            // provider handling, model catalogue, pricing and usage accounting,
            // rather than the ~250-line stub this replaces. The key is asked for
            // only now - a staged or cached translation needs none - and a missing
            // or unreadable one is said under the grid instead of being sent blank.
            var apiKey = context.ApiKeyFor(general.Provider);
            using (var client = LlmProviders.CreateClient(general.Provider, general.Model, apiKey, general.Endpoint))
            {
                var reply = await AskAsync(general, client, prompt.User, prompt.System, structure, cancellationToken, turn)
                    .ConfigureAwait(false);

                // Checked before anything else happens to it (see ReplyCheck). A
                // reply that carries commentary gets one more chance with the
                // contract restated; a second one is not served at all. An empty
                // row costs the translator one segment; a note in the target can
                // reach a client.
                var problem = ReplyCheck.Problem(taggedSource, reply);
                if (problem != null)
                {
                    PluginLog.Write($"reply: retried - {problem} ({reply?.Length ?? 0} chars back "
                        + $"for {taggedSource.Length})");

                    var again = await AskAsync(general, client,
                            OutputContract.Reminder + Environment.NewLine + Environment.NewLine + prompt.User,
                            prompt.System, structure, cancellationToken, turn)
                        .ConfigureAwait(false);

                    var second = ReplyCheck.Problem(taggedSource, again);
                    if (second != null)
                    {
                        // The reason and the sizes only: this log gets pasted into
                        // issues. What the model actually wrote goes in the message
                        // memoQ shows under the row, which stays on this machine.
                        PluginLog.Write($"reply: refused - {second}, twice; the row is left for the translator");
                        return new TranslationResult
                        {
                            Exception = BatchTranslator.AsMemoQError(
                                new InvalidOperationException(Refusal(second, again)))
                        };
                    }

                    reply = again;
                    PluginLog.Write("reply: the second answer was a clean translation and was used");
                }

                // Reported, not refused: a dropped formatting tag is often right.
                var tags = ReplyCheck.TagDifference(taggedSource, reply);
                if (tags != null)
                    PluginLog.Write($"reply: tags differ from the source ({tags}) - served; worth a look");

                TranslationCache.Set(cacheKey, reply);

                var translation = TagBridge.FromTaggedText(reply, bundle.Source);

                // Sizes and counts only, never the text: this log gets pasted into
                // issues and the source is confidential client material.
                //
                // "used N of M" is the line that matters when judging output. The
                // metadata line reports how many confirmed pairs are HELD for the
                // document; this reports how many the overlap filter actually put
                // in front of the model, which can be zero even when several are
                // held.
                PluginLog.Write(
                    $"translate: {bundle.Source.PlainText?.Length ?? 0} src chars, "
                    + $"{bundle.Source.NumberOfInlineTags} tag(s) -> "
                    + $"{translation?.PlainText?.Length ?? 0} target chars, "
                    + $"{translation?.NumberOfInlineTags ?? 0} tag(s) | "
                    + $"recall: used {recalled?.Count ?? 0} of "
                    + $"{DocumentMemory.CountFor(context.MemoryKey)} held | "
                    + $"terms: {ownTerms?.Count ?? 0}"
                    + Core.BatchTranslator.DescribeDocument(document)
                    + DescribeForwardedMatch(bundle)
                    + DescribeRowState(bundle));

                return new TranslationResult
                {
                    Translation = translation,

                    // Confidence and ConfidenceProviderName are memoQ's AIQE
                    // (AI Quality Estimation) fields, NOT a generic match rate.
                    // Setting them makes memoQ display "AIQE: <name>  Score: (n%)"
                    // against every segment and treats us as a quality-estimation
                    // provider alongside the real ones it offers (COMET et al.,
                    // configured on the AIQE tab of the MT settings dialog).
                    //
                    // An earlier version set 0.75 / "Supervertaler" and every
                    // segment came back labelled "AIQE: Supervertaler (75%)" — a
                    // hardcoded constant presented as a per-segment quality
                    // judgement. We do not estimate quality, so we claim nothing;
                    // memoQ then shows the hit as plain MT. Only ever set these if
                    // Supervertaler actually scores its own output.

                    // Info is free text shown under the hit in Translation results,
                    // and is the right place to say where the translation came from.
                    Info = await LocalServer.ProviderLabelAsync(general).ConfigureAwait(false) + " / " + general.Model + Core.UpdateCheck.InfoSuffix()
                };
            }
        }
        /// <summary>
        /// A segment's place in the queue for a server of the translator's own.
        /// Someone is looking at it - memoQ asks as the translator lands on a row
        /// - and it no longer needs sending once the translator has confirmed it.
        /// That is known only when Supervertaler is memoQ's self-learning MT
        /// (DocumentMemory); otherwise the check never fires. A segment confirmed
        /// before it was asked for is not "overtaken": the translator came back
        /// to it and wants a suggestion.
        /// </summary>
        private static LocalQueue.Turn TurnFor(EngineContext context, string plainSource, string taggedSource)
        {
            var key = context.MemoryKey;
            var before = DocumentMemory.TargetFor(key, plainSource);
            return new LocalQueue.Turn
            {
                Interactive = true,
                Segment = key + "\n" + taggedSource,
                Label = LocalProgress.SegmentLabel(plainSource),
                Overtaken = () =>
                {
                    var now = DocumentMemory.TargetFor(key, plainSource);
                    return now != null && !string.Equals(now, before, StringComparison.Ordinal);
                }
            };
        }

        /// <summary>
        /// One request, with the list marker stripped when markers were sent.
        /// Stripped before the reply is checked or cached, so a served-from-cache
        /// answer is as clean as a fresh one.
        /// </summary>
        private static async Task<string> AskAsync(
            SupervertalerGeneralSettings general,
            global::Supervertaler.Core.LlmClient client,
            string user,
            string system,
            StructureMarkers.Plan structure,
            CancellationToken cancellationToken,
            LocalQueue.Turn turn)
        {
            // Cached, like the batch path. This was the one request that did not
            // ask, and it is the one memoQ makes most: every row the translator
            // lands on. The system half - prompt, memory bank, contract - is the
            // same text for the whole job and everything per segment is in the
            // user half, so each lookup after the first reads the cache at a tenth
            // of the price. Without it a job with a 26,000-token memory bank paid
            // for about 41,000 input tokens on every row, and one morning of
            // ordinary work in memoQ cost several dollars on Opus.
            var raw = await LocalServer.AskAsync(general, client,
                    ct => client.SendPromptAsync(user, system, cancellationToken: ct,
                        enablePromptCaching: true),
                    user, system, cancellationToken, turn)
                .ConfigureAwait(false);

            // Said on every request, as the batch path already does: the cache
            // is invisible unless something reports it, and "cached" never
            // appearing is how the leak above would have shown the same day.
            var usage = client.LastUsage;
            if (usage != null)
                PluginLog.Write($"tokens: in {usage.RegularInputTokens:N0}"
                    + (usage.CacheReadTokens > 0 ? $" (cached {usage.CacheReadTokens:N0})" : "")
                    + (usage.CacheWriteTokens > 0 ? $" (cache write {usage.CacheWriteTokens:N0})" : "")
                    + $" out {usage.OutputTokens:N0}");

            var reply = BatchTranslator.WithoutEmptyComment(raw?.Trim());

            if (structure.Mode == StructureContextMode.Markers)
            {
                reply = StructureContext.Strip(reply, out var echoed);
                if (echoed)
                    PluginLog.Write("structure: the model echoed a list marker at the start of this segment; "
                        + "removed before it reached the document");
            }

            return reply;
        }

        /// <summary>
        /// What memoQ shows under a row whose reply was refused twice. It says
        /// why, and quotes what came back, so the translator can see it was the
        /// model and not the plugin - and can use the translation part if it was
        /// sound. Long replies are cut: this is a message line, not a document.
        /// </summary>
        internal static string Refusal(string problem, string reply)
        {
            var shown = (reply ?? "").Trim();
            if (shown.Length > 600) shown = shown.Substring(0, 600) + " …";

            return "Supervertaler left this segment for you: the model's reply contained " + problem
                + ", and did again when asked a second time, so it was not written into the document. "
                + "The model sent: " + shown;
        }

        /// <summary>
        /// Whether memoQ forwarded a fuzzy TM match for this segment, and how big
        /// it was. Sizes only: the match is a customer's own translation.
        ///
        /// Added because the feature was otherwise unverifiable. Fuzzy forwarding
        /// changes nothing visible except the wording that comes back, so without
        /// this line the only way to tell it had worked was to read the output and
        /// guess.
        /// </summary>
        private static string DescribeForwardedMatch(TranslationBundle bundle)
        {
            var match = bundle?.SegmentContext?.FirstOrDefault(
                i => i != null && string.Equals(i.Kind, PromptBuilder.FuzzyMatchKind, StringComparison.OrdinalIgnoreCase));

            if (match?.SourceSegment == null || match.TargetSegment == null) return " | fuzzy: none";

            return $" | fuzzy: {match.SourceSegment.PlainText?.Length ?? 0} src chars -> "
                + $"{match.TargetSegment.PlainText?.Length ?? 0} target chars";
        }

        /// <summary>memoQ's state for the row, when it sent one.</summary>
        private static string DescribeRowState(TranslationBundle bundle)
        {
            var state = bundle?.SegmentContext?.FirstOrDefault(
                i => i != null && string.Equals(i.Kind, PromptBuilder.RowStatusKind, StringComparison.OrdinalIgnoreCase));

            return state == null ? string.Empty : $" | row: {RowStatus.Describe((int)state.NumericValue)}";
        }

    }
}
