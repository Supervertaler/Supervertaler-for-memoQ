using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Supervertaler.Core;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// What the chat sends about the open memoQ project, as the translator ticks it
    /// under the conversation (step 4 of docs/design/memoq-chat-window.md).
    /// Remembered in shared.txt as one comma-separated value.
    /// </summary>
    internal sealed class ChatContextOptions
    {
        public bool Segment = true;
        public bool Terms = true;
        public bool SuperMemory = true;
        public bool Document;

        public bool Any => Segment || Terms || SuperMemory || Document;

        public string ToSetting() =>
            string.Join(",", new[] { Segment ? "segment" : null, Terms ? "terms" : null, SuperMemory ? "supermemory" : null, Document ? "document" : null }
                .Where(x => x != null).DefaultIfEmpty("none"));

        public static ChatContextOptions Parse(string setting)
        {
            if (string.IsNullOrWhiteSpace(setting)) return new ChatContextOptions();
            var parts = new HashSet<string>(setting.Split(',').Select(p => p.Trim().ToLowerInvariant()));
            return new ChatContextOptions
            {
                Segment = parts.Contains("segment"),
                Terms = parts.Contains("terms"),
                SuperMemory = parts.Contains("supermemory"),
                Document = parts.Contains("document")
            };
        }
    }

    /// <summary>
    /// The open memoQ project as the chat sees it for one question, read from the
    /// plugin's bridge (the same local connection the MCP server uses). Read fresh
    /// for each question and then thrown away: nothing here is kept between turns.
    ///
    /// <para>Every request has a short timeout, so a memoQ that is busy or gone costs
    /// a question a few seconds at most, never a hung chat; anything that cannot be
    /// read is left out and <see cref="Problem"/> says why, in one line.</para>
    ///
    /// <para>Scale: at most <see cref="MaxDocumentRows"/> rows of the document (the
    /// first 400 and the last 100 of a longer one, as the Trados chat does), 11
    /// nearby rows, 60 terms and a SuperMemory budget of 6,000 tokens, whatever the
    /// size of the project.</para>
    /// </summary>
    internal sealed class MemoQChatContext
    {
        internal const int MaxDocumentRows = 500;
        private const int Neighbours = 5;
        private const int MaxTerms = 60;
        private const int SuperMemoryTokens = 6000;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

        public bool Connected;
        public string Problem;
        public string DocumentName;
        public string SourceLang;
        public string TargetLang;

        /// <summary>The active row, 1-based, and how many rows the document has; 0 when unknown.</summary>
        public int Index;
        public int Total;
        public string ActiveSource;
        public string ActiveTarget;
        public List<Row> Nearby = new List<Row>();
        public List<Row> Document = new List<Row>();
        public List<Term> Terms = new List<Term>();
        public string SuperMemory;
        public string Bank;

        public sealed class Row { public int Index; public string Source; public string Target; }
        public sealed class Term { public string Source; public string Target; public bool Forbidden; }

        /// <summary>"segment 12 of 54", the wording the chat tags a question with; null when no segment is known.</summary>
        public string Position => Index > 0 && Total > 0 ? "segment " + Index + " of " + Total : null;

        /// <summary>One line for under the box: what the chat knows, or why not.</summary>
        public string StatusLine(ChatContextOptions options)
        {
            if (!options.Any) return "memoQ context is switched off.";
            if (!Connected) return "Not connected to memoQ: answers won't know your project. " + Problem;
            var parts = new List<string>();
            if (Position != null) parts.Add(char.ToUpper(Position[0]) + Position.Substring(1) + (DocumentName != null ? " in " + DocumentName : ""));
            if (Terms.Count > 0) parts.Add(Terms.Count + (Terms.Count == 1 ? " term" : " terms"));
            if (SuperMemory != null) parts.Add("SuperMemory" + (Bank != null ? " (" + Bank + ")" : ""));
            if (Document.Count > 0) parts.Add("the document (" + Document.Count + " rows)");
            var line = parts.Count > 0 ? "memoQ: " + string.Join(" · ", parts) + "." : "memoQ is connected.";
            return Problem != null ? line + " " + Problem : line;
        }

        /// <summary>
        /// Reads what <paramref name="options"/> asks for. Runs off the window's
        /// thread; never throws (a failure is a Problem line).
        /// </summary>
        public static MemoQChatContext Fetch(ChatContextOptions options, CancellationToken token)
        {
            var ctx = new MemoQChatContext();
            if (!options.Any) return ctx;
            if (!MemoQBridgeClient.TryReadHandshake(out var baseUrl, out var bearer, out var reason))
            {
                ctx.Problem = reason;
                return ctx;
            }

            using (var http = new HttpClient { Timeout = RequestTimeout })
            {
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                var problems = new List<string>();

                T Get<T>(string path) where T : class
                {
                    token.ThrowIfCancellationRequested();
                    using (var response = http.GetAsync(baseUrl + path, token).GetAwaiter().GetResult())
                    {
                        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if ((int)response.StatusCode == 409) throw new ContextUnavailable(ErrorText(body));
                        if (!response.IsSuccessStatusCode) throw new ContextUnavailable("memoQ answered " + (int)response.StatusCode + ".");
                        return Deserialize<T>(body);
                    }
                }

                try
                {
                    // The active segment: the anchor for neighbours, terms and SuperMemory.
                    if (options.Segment || options.Terms || options.Document || options.SuperMemory)
                    {
                        try
                        {
                            var active = Get<ActiveBody>("/v1/active");
                            ctx.Connected = true;
                            if (active?.Part != null)
                            {
                                ctx.Index = active.Index;
                                ctx.DocumentName = active.Part.DocumentName;
                                ctx.SourceLang = active.Part.SourceLangCode;
                                ctx.TargetLang = active.Part.TargetLangCode;
                                ctx.ActiveSource = active.ActiveSource ?? active.Part.Source;
                                ctx.ActiveTarget = active.ActiveSource != null ? active.ActiveTarget : active.Part.Target;
                                ReadRows(ctx, options, active.Part.DocumentGuid, Get<SegmentsBody>);
                            }
                            else if (options.Segment)
                            {
                                problems.Add("No segment is selected in memoQ yet.");
                            }
                        }
                        catch (ContextUnavailable ex)
                        {
                            ctx.Connected = true;
                            problems.Add(ex.Message.StartsWith("The Supervertaler preview tool", StringComparison.Ordinal)
                                ? "The segment is unknown: the Supervertaler preview tool is not connected in memoQ."
                                : ex.Message);
                        }
                    }

                    var text = ctx.ActiveSource;
                    if (options.Terms && !string.IsNullOrWhiteSpace(text))
                    {
                        var terms = Get<TermsBody>("/v1/terms?text=" + Uri.EscapeDataString(Cut(text, 2000)));
                        foreach (var t in (terms?.Terms ?? new TermBody[0]).Take(MaxTerms))
                            ctx.Terms.Add(new Term { Source = t.Source, Target = t.Target, Forbidden = t.Forbidden });
                    }

                    if (options.SuperMemory)
                    {
                        var q = string.IsNullOrWhiteSpace(text) ? "" : "&q=" + Uri.EscapeDataString(Cut(text, 500));
                        var sm = Get<SuperMemoryBody>("/v1/supermemory-context?tokenBudget=" + SuperMemoryTokens + q);
                        if (sm != null && sm.Available && !string.IsNullOrWhiteSpace(sm.Context))
                        {
                            ctx.SuperMemory = sm.Context;
                            ctx.Bank = sm.Bank;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is ContextUnavailable
                                           || ex is SerializationException || ex is IOException)
                {
                    // A busy or closing memoQ: keep what was read, say what was not.
                    problems.Add(ex is TaskCanceledException ? "memoQ did not answer in time." : "memoQ could not be read: " + ex.Message);
                    if (!ctx.Connected) ctx.Problem = string.Join(" ", problems);
                }

                if (problems.Count > 0) ctx.Problem = string.Join(" ", problems.Distinct());
            }
            return ctx;
        }

        private static void ReadRows(MemoQChatContext ctx, ChatContextOptions options, string documentGuid,
            Func<string, SegmentsBody> get)
        {
            if (string.IsNullOrEmpty(documentGuid)) return;
            var doc = "/v1/segments?document=" + Uri.EscapeDataString(documentGuid);

            if (options.Segment && ctx.Index > 0)
            {
                // Five rows each side: near the top of a document there are fewer
                // before it, and the window must not slide down to make up for them.
                var from = Math.Max(0, ctx.Index - 1 - Neighbours);
                var upTo = ctx.Index + Neighbours;          // 1-based, inclusive
                var near = get(doc + "&offset=" + from + "&limit=" + (upTo - from));
                ctx.Total = near?.Total ?? 0;
                foreach (var s in near?.Segments ?? new SegmentBody[0])
                    if (s.Index != ctx.Index) ctx.Nearby.Add(new Row { Index = s.Index, Source = s.Source, Target = s.Target });
            }

            if (options.Document)
            {
                var first = get(doc + "&offset=0&limit=" + MaxDocumentRows);
                ctx.Total = first?.Total ?? ctx.Total;
                var rows = (first?.Segments ?? new SegmentBody[0]).ToList();
                if (ctx.Total > rows.Count)
                {
                    // A long document: its beginning and its end, as the Trados chat sends.
                    rows = rows.Take(MaxDocumentRows * 4 / 5).ToList();
                    var tailFrom = Math.Max(rows.Count, ctx.Total - MaxDocumentRows / 5);
                    var tail = get(doc + "&offset=" + tailFrom + "&limit=" + (MaxDocumentRows / 5));
                    rows.AddRange(tail?.Segments ?? new SegmentBody[0]);
                }
                foreach (var s in rows) ctx.Document.Add(new Row { Index = s.Index, Source = s.Source, Target = s.Target });
            }
            else if (ctx.Total == 0)
            {
                var one = get(doc + "&offset=0&limit=1");
                ctx.Total = one?.Total ?? 0;
            }
        }

        private static string Cut(string s, int max) => s.Length <= max ? s : s.Substring(0, max);

        private static string ErrorText(string body)
        {
            try { return Deserialize<ErrorBody>(body)?.Error ?? body; }
            catch (SerializationException) { return body; }
        }

        private static T Deserialize<T>(string json) where T : class
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json ?? "")))
                return serializer.ReadObject(ms) as T;
        }

        private sealed class ContextUnavailable : Exception
        {
            public ContextUnavailable(string message) : base(message) { }
        }

        // The bridge's own shapes (MemoQBridge.cs), only the fields read here.
        [DataContract] private sealed class ErrorBody { [DataMember(Name = "error")] public string Error { get; set; } }
        [DataContract] private sealed class ActiveBody
        {
            [DataMember(Name = "index")] public int Index { get; set; }
            [DataMember(Name = "part")] public PartBody Part { get; set; }
            [DataMember(Name = "activeSource")] public string ActiveSource { get; set; }
            [DataMember(Name = "activeTarget")] public string ActiveTarget { get; set; }
        }
        [DataContract] private sealed class PartBody
        {
            [DataMember(Name = "documentGuid")] public string DocumentGuid { get; set; }
            [DataMember(Name = "documentName")] public string DocumentName { get; set; }
            [DataMember(Name = "sourceLangCode")] public string SourceLangCode { get; set; }
            [DataMember(Name = "targetLangCode")] public string TargetLangCode { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
        }
        [DataContract] private sealed class SegmentsBody
        {
            [DataMember(Name = "total")] public int Total { get; set; }
            [DataMember(Name = "segments")] public SegmentBody[] Segments { get; set; }
        }
        [DataContract] private sealed class SegmentBody
        {
            [DataMember(Name = "index")] public int Index { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
        }
        [DataContract] private sealed class TermsBody { [DataMember(Name = "terms")] public TermBody[] Terms { get; set; } }
        [DataContract] private sealed class TermBody
        {
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
            [DataMember(Name = "forbidden")] public bool Forbidden { get; set; }
        }
        [DataContract] private sealed class SuperMemoryBody
        {
            [DataMember(Name = "available")] public bool Available { get; set; }
            [DataMember(Name = "bank")] public string Bank { get; set; }
            [DataMember(Name = "context")] public string Context { get; set; }
        }
    }

    /// <summary>
    /// The chat's system prompt with the memoQ context in it. Built in two parts for
    /// prompt caching, as the Trados chat's is: first what stays the same while the
    /// translator works in one document (the instructions, the project, SuperMemory,
    /// the document), then what follows the active segment (where it is, its
    /// neighbours, its terms). Moving to another segment changes only the second part.
    /// </summary>
    internal static class ChatContextPrompt
    {
        public static string Build(string persona, MemoQChatContext ctx, ChatContextOptions options, out int stableLength)
        {
            var sb = new StringBuilder(persona);

            if (ctx != null && ctx.Connected)
            {
                sb.Append("\n\n# MEMOQ PROJECT\n");
                if (ctx.SourceLang != null || ctx.TargetLang != null)
                    sb.Append("Languages: ").Append(ctx.SourceLang ?? "?").Append(" → ").Append(ctx.TargetLang ?? "?").Append('\n');
                if (ctx.DocumentName != null) sb.Append("Document: ").Append(ctx.DocumentName).Append('\n');
                sb.Append("Terminology comes from the translator's Supervertaler termbases. memoQ's own translation memories "
                        + "and termbases cannot be read from here.\n");

                if (ctx.SuperMemory != null)
                {
                    sb.Append("\n# SUPERMEMORY").Append(ctx.Bank != null ? " (memory bank \"" + ctx.Bank + "\")" : "")
                      .Append("\nThe translator's own notes for this client and subject: follow them.\n\n")
                      .Append(ctx.SuperMemory.Trim()).Append('\n');
                }

                if (ctx.Document.Count > 0)
                {
                    sb.Append("\n# DOCUMENT (source text, numbered as rows in memoQ's preview")
                      .Append(ctx.Total > ctx.Document.Count ? "; " + ctx.Document.Count + " of " + ctx.Total + " rows, the middle left out" : "")
                      .Append(")\n");
                    foreach (var r in ctx.Document) sb.Append(r.Index).Append(". ").Append(OneLine(r.Source)).Append('\n');
                }
            }

            sb.Append("\n# WHICH SEGMENT A MESSAGE IS ABOUT\n")
              .Append("A question may start with [Asked while segment N of M was active]. \"This segment\" in that question means segment N, ")
              .Append("even if another segment is active now.\n");

            stableLength = sb.Length;

            sb.Append("\n# ACTIVE SEGMENT\n");
            if (ctx == null || !ctx.Connected)
            {
                sb.Append("memoQ is not connected, so you do not know which project or segment the translator is working on. ")
                  .Append("If they ask about \"this segment\", ask them to paste it.\n");
            }
            else if (ctx.Position == null || !options.Segment && ctx.ActiveSource == null)
            {
                sb.Append("Not known (no segment selected, the preview tool not connected, or segment context switched off).\n");
            }
            else
            {
                sb.Append(char.ToUpper(ctx.Position[0])).Append(ctx.Position.Substring(1)).Append('\n');
                if (options.Segment)
                {
                    sb.Append("Source: ").Append(ctx.ActiveSource ?? "").Append('\n');
                    sb.Append("Target: ").Append(string.IsNullOrEmpty(ctx.ActiveTarget) ? "(not translated yet)" : ctx.ActiveTarget).Append('\n');
                    if (ctx.Nearby.Count > 0)
                    {
                        sb.Append("\nNearby rows (source → target):\n");
                        foreach (var r in ctx.Nearby)
                            sb.Append(r.Index).Append(". ").Append(OneLine(r.Source)).Append(" → ")
                              .Append(string.IsNullOrEmpty(r.Target) ? "(empty)" : OneLine(r.Target)).Append('\n');
                    }
                }
            }

            if (ctx != null && ctx.Terms.Count > 0)
            {
                sb.Append("\n# TERMS FOUND IN THE ACTIVE SEGMENT (Supervertaler termbases)\n");
                foreach (var t in ctx.Terms)
                    sb.Append("- ").Append(t.Source).Append(" → ").Append(t.Target).Append(t.Forbidden ? "  (FORBIDDEN: do not use)" : "").Append('\n');
            }
            return sb.ToString();
        }

        private static string OneLine(string s) => (s ?? "").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
    }
}
