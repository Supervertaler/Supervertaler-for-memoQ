using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// Localhost HTTP bridge for the Supervertaler MCP server — the same
    /// protocol the Trados plugin speaks, so the same
    /// <c>Supervertaler.McpServer</c> exe drives both: handshake file with port
    /// and bearer token, <c>GET /v1/tools</c> registry, and one endpoint per
    /// tool. The MCP exe is a blind forwarder; everything memoQ-specific lives
    /// in the registry JSON and in these handlers.
    ///
    /// The tool set is the honest subset. memoQ has no project API, no editor
    /// API and no cursor, so there is no go_to_segment and no update_segments —
    /// Claude reads what the plugin has seen (<see cref="CaptureStore"/>,
    /// <see cref="DocumentMemory"/>, the glossary, the prompt library) and
    /// writes through exactly one channel: <see cref="StagedTranslations"/>,
    /// which reaches the grid only when the user runs Pre-translate or lands on
    /// a segment. Claude proposes; the translator's own action disposes.
    ///
    /// Discovery: the handshake goes to &lt;shared root&gt;\memoq\runtime\bridge.json.
    /// The MCP exe is pointed at it with SUPERVERTALER_BRIDGE_FILE, so a
    /// Claude Desktop config can run one server entry for Trados and one for
    /// memoQ side by side without either knowing about the other.
    /// </summary>
    internal sealed class MemoQBridge : IDisposable
    {
        private static MemoQBridge _instance;
        private static readonly object _instanceLock = new object();

        private HttpListener _listener;
        private Thread _thread;
        private string _token;
        private int _port;
        private volatile bool _stopping;

        /// <summary>The engine context most recently created. Latest wins: it is the project the user is working in.</summary>
        private static volatile EngineContext _context;

        public static string HandshakePath => Path.Combine(
            global::Supervertaler.Core.SupervertalerPaths.Root, "memoq", "runtime", "bridge.json");

        /// <summary>
        /// Starts the bridge once per process and points it at the newest engine.
        /// Called from every engine construction: cheap after the first call, and
        /// re-aiming at the latest engine is exactly right — memoQ rebuilds the
        /// engine when settings or project change.
        /// </summary>
        /// <summary>
        /// Points the bridge at the context that is actually doing work. Called
        /// when a session is created: memoQ only asks for a session when it has
        /// real traffic, so a discarded engine can never claim the bridge.
        /// </summary>
        public static void Aim(EngineContext context)
        {
            if (context == null) return;
            _context = context;

            lock (_instanceLock)
            {
                // Self-heal the handshake while we are here. It can go missing or
                // stale under us: a test harness that started its own bridge
                // writes over it with a PID that then exits, leaving memoQ
                // listening on a port nothing can find.
                _instance?.WriteHandshakeIfOurs();
            }
        }

        /// <summary>
        /// Starts the listener without aiming it, for the director's Initialize.
        ///
        /// <para>memoQ calls Initialize on every module it loads, when it starts,
        /// whatever any project's settings say. Everything else here used to hang
        /// off <see cref="SupervertalerMTEngine"/>'s constructor, and memoQ builds
        /// an engine only for a project that actually uses the MT plugin - so on a
        /// project checked out from a server with "MT plugins are currently
        /// disabled", no engine was ever built, no bridge ever listened, and the
        /// editor, the live document link and the MCP server all had nothing to
        /// talk to. The preview tool still ran and still posted; there was simply
        /// no one at the other end.</para>
        ///
        /// <para>The context is deliberately not set here. Aiming stays in
        /// <see cref="Aim"/>, from a session, because memoQ builds throwaway
        /// engines - see the note there.</para>
        /// </summary>
        public static void EnsureStarted() => EnsureStarted(null);

        public static void EnsureStarted(EngineContext context)
        {
            // Only as a fallback. Aiming happens in Aim, from the session, because
            // memoQ builds throwaway engines: saving the MT settings dialog calls
            // CreateEngine("eng","ger") purely to read MaxDegreeOfParallelism off
            // it. Aiming from the constructor pointed the bridge at that phantom
            // pair every time the dialog was saved, which is what produced staged
            // translations under eng-ger for a Dutch project.
            if (_context == null) _context = context;

            lock (_instanceLock)
            {
                if (_instance != null)
                {
                    // Self-heal. The handshake can go missing or stale under us —
                    // a test harness that started its own bridge wrote over it
                    // with a PID that then exited, and memoQ was left listening
                    // on a port nothing could find. Each engine creation is a
                    // cheap moment to put it right.
                    _instance.WriteHandshakeIfOurs();
                    return;
                }

                try
                {
                    var bridge = new MemoQBridge();
                    bridge.Start();
                    if (bridge._listener != null) _instance = bridge;
                }
                catch (Exception ex)
                {
                    // The bridge is a bonus feature; translation must never
                    // depend on it starting.
                    PluginLog.Write("MCP bridge failed to start", ex);
                }
            }
        }

        private void Start()
        {
            _token = Guid.NewGuid().ToString("N");

            // HttpListener has no "port 0, OS picks": try random high ports.
            var rng = new Random();
            for (var attempt = 0; attempt < 16 && _listener == null; attempt++)
            {
                var candidate = rng.Next(49152, 65535);
                try
                {
                    var listener = new HttpListener();
                    listener.Prefixes.Add("http://127.0.0.1:" + candidate + "/");
                    listener.Start();
                    _listener = listener;
                    _port = candidate;
                }
                catch (Exception)
                {
                    // Port taken; try another.
                }
            }

            if (_listener == null)
            {
                PluginLog.Write("MCP bridge: no free port after 16 attempts – bridge disabled this session");
                return;
            }

            _thread = new Thread(ListenLoop) { IsBackground = true, Name = "SupervertalerMemoQBridge" };
            _thread.Start();

            WriteHandshakeIfOurs();
            PluginLog.Write($"MCP bridge listening on 127.0.0.1:{_port}, handshake at {HandshakePath}");
        }

        /// <summary>
        /// Rewrites the handshake unless a different, still-running process owns
        /// it. One handshake path, many possible writers — a second memoQ, a
        /// test harness loading the DLL — and the first version let the last
        /// writer win, which meant a harness exiting left the live memoQ
        /// unreachable. The live owner keeps the file; everyone else logs and
        /// stands down.
        /// </summary>
        private void WriteHandshakeIfOurs()
        {
            try
            {
                var owner = HandshakeOwnerPid();
                var me = Process.GetCurrentProcess().Id;

                if (owner.HasValue && owner.Value != me && IsAlive(owner.Value))
                {
                    PluginLog.Write($"MCP bridge: handshake owned by live process {owner.Value}; not overwriting");
                    return;
                }

                WriteHandshake();
            }
            catch (Exception ex)
            {
                PluginLog.Write("MCP bridge: handshake check failed", ex);
            }
        }

        private static int? HandshakeOwnerPid()
        {
            if (!File.Exists(HandshakePath)) return null;
            var text = File.ReadAllText(HandshakePath);
            var m = System.Text.RegularExpressions.Regex.Match(text, "\"pid\"\\s*:\\s*(\\d+)");
            return m.Success && int.TryParse(m.Groups[1].Value, out var pid) ? pid : (int?)null;
        }

        private static bool IsAlive(int pid)
        {
            try { return !Process.GetProcessById(pid).HasExited; }
            catch (Exception) { return false; }
        }

        private void WriteHandshake()
        {
            var dir = Path.GetDirectoryName(HandshakePath);
            Directory.CreateDirectory(dir);

            // Same field names as the Trados handshake, because the same
            // BridgeClient reads it: version/port/token/pid/startedAt, plus
            // processName for the PID-reuse liveness check.
            var payload = "{"
                + "\"version\":1,"
                + $"\"port\":{_port},"
                + $"\"token\":\"{_token}\","
                + $"\"pid\":{Process.GetCurrentProcess().Id},"
                + $"\"startedAt\":\"{DateTime.UtcNow:o}\","
                + $"\"processName\":\"{Process.GetCurrentProcess().ProcessName}\","
                + "\"studioVersion\":\"memoQ\""
                + "}";

            File.WriteAllText(HandshakePath, payload, new UTF8Encoding(false));
        }

        private void ListenLoop()
        {
            while (!_stopping)
            {
                HttpListenerContext context;
                try
                {
                    context = _listener.GetContext();
                }
                catch (Exception)
                {
                    // Stop() closed the listener, or it died — either way the
                    // loop is over.
                    return;
                }

                ThreadPool.QueueUserWorkItem(state =>
                {
                    var ctx = (HttpListenerContext)state;
                    try
                    {
                        Handle(ctx);
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Write("MCP bridge request failed", ex);
                        TryWrite(ctx, 500, Json(new ErrorBody { Error = ex.Message }));
                    }
                }, context);
            }
        }

        // ── dispatch ─────────────────────────────────────────────────────

        private void Handle(HttpListenerContext ctx)
        {
            var request = ctx.Request;

            var auth = request.Headers["Authorization"] ?? "";
            if (!auth.StartsWith("Bearer ", StringComparison.Ordinal)
                || !string.Equals(auth.Substring(7).Trim(), _token, StringComparison.Ordinal))
            {
                TryWrite(ctx, 401, Json(new ErrorBody { Error = "invalid token" }));
                return;
            }

            var path = request.Url.AbsolutePath.TrimEnd('/');
            var method = request.HttpMethod.ToUpperInvariant();

            // After authentication, before anything does work. A 403 with the
            // reason in it, so the assistant can tell the translator what
            // happened and what to do, rather than reporting a broken tool.
            if (ClosedWhenLapsed(path) && !Licence.AiAllowed)
            {
                TryWrite(ctx, 403, Json(new ErrorBody { Error = Licence.PausedMessage }));
                return;
            }

            switch (method + " " + path)
            {
                case "GET /v1/tools": HandleTools(ctx); return;
                case "GET /v1/help": HandleHelp(ctx); return;
                case "GET /v1/project": HandleProject(ctx); return;
                case "POST /v1/project/sync": HandleProjectSync(ctx); return;
                case "GET /v1/segments": HandleSegments(ctx); return;
                case "GET /v1/confirmed": HandleConfirmed(ctx); return;
                case "GET /v1/terms": HandleTermLookup(ctx); return;
                case "POST /v1/terms": HandleTermAdd(ctx); return;
                case "POST /v1/stage": HandleStage(ctx); return;
                case "GET /v1/staged": HandleStagedList(ctx); return;
                case "GET /v1/staged/verify": HandleStagedVerify(ctx); return;
                case "POST /v1/staged/clear": HandleStagedClear(ctx); return;
                case "POST /v1/send/begin": HandleSendBegin(ctx); return;
                case "POST /v1/send/end": HandleSendEnd(ctx); return;
                case "GET /v1/send/verify": HandleSendVerify(ctx); return;
                case "GET /v1/grid": HandleGrid(ctx); return;
                case "GET /v1/prompts": HandlePromptList(ctx); return;
                case "GET /v1/prompt": HandlePromptGet(ctx); return;
                case "POST /v1/prompt": HandlePromptSave(ctx); return;
                case "POST /v1/autoprompt/classify": HandleClassify(ctx); return;
                case "POST /v1/autoprompt/preview": HandleAutoPromptPreview(ctx); return;
                case "POST /v1/autoprompt": HandleAutoPrompt(ctx); return;

                // From the preview tool (memoQ → tool → here).
                case "POST /v1/preview/content": HandlePreviewContent(ctx); return;
                case "POST /v1/preview/ids": HandlePreviewIds(ctx); return;
                case "POST /v1/preview/highlight": HandlePreviewHighlight(ctx); return;
                case "POST /v1/preview/status": HandlePreviewStatus(ctx); return;
                case "GET /v1/preview/commands": HandlePreviewCommands(ctx); return;

                // From the MCP client, answered from the preview view.
                case "GET /v1/active": HandleActiveSegment(ctx); return;
                case "POST /v1/goto": HandleGoTo(ctx); return;
                case "GET /v1/qa-check": HandleQaCheck(ctx); return;
                case "GET /v1/supermemory-banks": HandleSuperMemoryBanks(ctx); return;
                case "GET /v1/supermemory-context": HandleSuperMemoryContext(ctx); return;
                case "GET /v1/supermemory-search": HandleSuperMemorySearch(ctx); return;
                case "GET /v1/inconsistencies": HandleInconsistencies(ctx); return;
                default:
                    TryWrite(ctx, 404, Json(new ErrorBody { Error = "unknown endpoint " + method + " " + path }));
                    return;
            }
        }

        // ── licence ──────────────────────────────────────────────────────

        /// <summary>
        /// Every route an assistant calls, read from the same manifest the
        /// assistants are served. A tool added to it later is gated without
        /// anybody having to remember this list exists.
        /// </summary>
        private static readonly Lazy<HashSet<string>> AssistantPaths = new Lazy<HashSet<string>>(() =>
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var stream = typeof(MemoQBridge).Assembly
                       .GetManifestResourceStream("Supervertaler.MemoQ.Resources.mcp-tools.json"))
            {
                if (stream == null) return paths;
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    // Our own file, one fixed shape: a pattern is enough and
                    // takes no JSON dependency into memoQ's process.
                    foreach (Match m in Regex.Matches(reader.ReadToEnd(), "\"path\"\\s*:\\s*\"([^\"]+)\""))
                        paths.Add(m.Groups[1].Value.TrimEnd('/'));
                }
            }
            return paths;
        });

        /// <summary>
        /// Whether a lapsed licence closes <paramref name="path"/>: everything an
        /// assistant calls, and AutoPrompt, which asks the model to write a
        /// prompt.
        ///
        /// <para>Two things stay open. Reading which project is open, because the
        /// editor's own panel uses the same route and must keep working - an
        /// editor that goes blank looks like memoQ has closed. And the tool list,
        /// without which the server cannot start and so cannot say why the tools
        /// are paused.</para>
        /// </summary>
        internal static bool ClosedWhenLapsed(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            path = path.TrimEnd('/');
            if (string.Equals(path, "/v1/project", StringComparison.OrdinalIgnoreCase)) return false;
            if (path.StartsWith("/v1/autoprompt", StringComparison.OrdinalIgnoreCase)) return true;
            return AssistantPaths.Value.Contains(path);
        }

        // ── endpoints ────────────────────────────────────────────────────

        private void HandleTools(HttpListenerContext ctx)
        {
            using (var stream = typeof(MemoQBridge).Assembly
                       .GetManifestResourceStream("Supervertaler.MemoQ.Resources.mcp-tools.json"))
            {
                if (stream == null)
                {
                    TryWrite(ctx, 500, Json(new ErrorBody { Error = "tool registry resource missing" }));
                    return;
                }

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    TryWrite(ctx, 200, reader.ReadToEnd());
            }
        }

        private void HandleHelp(HttpListenerContext ctx)
        {
            TryWrite(ctx, 200, Json(new HelpBody { Markdown = HelpCard }));
        }

        /// <summary>
        /// Where memoQ imported the document from, as the preview tool reports
        /// it. Real on a local project; the project manager's path on a server
        /// one, which the editor's Images panel treats as a hint, not a file.
        /// </summary>
        private static string ImportPathOf(Guid documentId)
        {
            if (documentId == Guid.Empty) return null;
            try { return PreviewStore.Rows(documentId).Select(r => r.ImportPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)); }
            catch { return null; }
        }

        private void HandleProject(HttpListenerContext ctx)
        {
            var docs = CaptureStore.Snapshot();

            // Languages of the document actually being worked on (the most
            // recently active bucket), falling back to the latest engine only
            // when nothing has been seen yet. See HandleStage for why the
            // latest engine is not a safe answer on its own.
            var active = docs.FirstOrDefault();
            var srcCode = active?.SourceLangCode ?? _context?.SourceLangCode;
            var trgCode = active?.TargetLangCode ?? _context?.TargetLangCode;

            var body = new ProjectBody
            {
                SourceLanguage = srcCode == null ? null : PromptBuilder.DescribeLanguage(srcCode),
                TargetLanguage = trgCode == null ? null : PromptBuilder.DescribeLanguage(trgCode),
                LangPair = srcCode == null ? null : srcCode + "-" + (trgCode ?? "?"),
                Documents = docs.Select(d => new ProjectDocumentBody
                {
                    Key = d.Key,
                    DocumentGuid = d.DocumentId == Guid.Empty ? null : d.DocumentId.ToString("D"),
                    ImportPath = ImportPathOf(d.DocumentId),
                    ProjectName = DocumentNames.Resolve(d.DocumentId)?.Project,
                    DocumentName = DocumentNames.Resolve(d.DocumentId)?.Document,
                    Origin = d.ViaTerminology
                        ? "rows the cursor has visited (via terminology lookups; document identity unknown, so this is one bucket per language pair)"
                        : "translation requests (Pre-translate or MT lookup with Supervertaler as provider)",
                    Client = d.Client,
                    Domain = d.Domain,
                    Subject = d.Subject,
                    CapturedSegments = d.Sources.Count,
                    ConfirmedPairs = DocumentMemory.CountFor(d.Key),
                    LastSeenUtc = d.LastSeenUtc.ToString("o")
                }).ToArray(),
                StagedTranslations = StagedTranslations.Count,
                PreviewToolConnected = PreviewStore.ToolAlive,
                // The termbases ticked Read for this project: what the pane,
                // the prompts and the QA checks work from.
                ActiveTermbases = ActiveTermbaseNames(),
                LiveDocuments = PreviewStore.ToolAlive
                    ? PreviewStore.Documents().Select(d => new LiveDocumentBody
                    {
                        DocumentGuid = d.DocumentGuid.ToString("D"),
                        DocumentName = d.DocumentName,
                        LangPair = (d.SourceLangCode ?? "?") + "-" + (d.TargetLangCode ?? "?"),
                        Rows = PreviewStore.Count(d.DocumentGuid),
                        ImportPath = d.ImportPath,
                        IsActive = d.DocumentGuid == PreviewStore.ActiveDocument()
                    }).ToArray()
                    : null,
                // Where this process takes memory banks and prompts from, so the
                // editor can tell when it and memoQ have decided differently, and
                // the sentence about the team folder for an assistant to relay.
                ContentRoot = global::Supervertaler.Core.SupervertalerPaths.ContentRoot,
                TeamFolder = TeamFolderStatus.Line(),
                Note = docs.Count == 0
                    ? "No segments captured yet. The plugin only sees what memoQ sends it: "
                      + "ask the user to run Pre-translate once (any model) or visit some segments, "
                      + "then this project view fills in."
                    : null
            };

            TryWrite(ctx, 200, Json(body));
        }

        private void HandleSegments(HttpListenerContext ctx)
        {
            var key = Query(ctx)["document"];
            var offset = ParseInt(Query(ctx)["offset"], 0);
            var limit = Math.Min(500, ParseInt(Query(ctx)["limit"], 200));

            // view=requests asks for what memoQ sent in translation requests
            // even while the live view has the document. Both views answer to
            // the same key, and the live one wins, so until 2026-12-18 the
            // requests could not be reached at all while the preview tool ran.
            var view = (Query(ctx)["view"] ?? "").Trim().ToLowerInvariant();
            if (view.Length > 0 && view != "live" && view != "requests")
            {
                TryWrite(ctx, 400, Json(new ErrorBody { Error = "unknown view '" + view + "' - use live or requests, or leave it out" }));
                return;
            }

            // The preview view wins when it exists: it has target text, real
            // row order and the document's name, none of which the MT capture
            // has. The capture store remains the answer when the preview tool
            // is not running.
            var open = OpenDocuments();
            if (open.Count > 0 && view != "requests")
            {
                var previewDoc = DocumentKeys.Live(key, open, null, null, out _);

                if (previewDoc != null)
                {
                    // Each paragraph as the grid rows memoQ has asked about,
                    // every row with its own tags (LiveRows).
                    var rows = LiveRows.For(previewDoc, open);
                    var livePair = (previewDoc.SourceLangCode ?? "?") + "-" + (previewDoc.TargetLangCode ?? "?");
                    var active = PreviewStore.GetActive()?.PartId;

                    TryWrite(ctx, 200, Json(new SegmentsBody
                    {
                        DocumentKey = previewDoc.DocumentGuid.ToString("D"),
                        DocumentName = previewDoc.DocumentName,
                        Total = rows.Count,
                        Source = "live view from memoQ (preview tool). Units are PARAGRAPHS as memoQ's Preview SDK delivers them: "
                               + "a paragraph of three sentences that memoQ shows as three grid rows is ONE item here, with the whole "
                               + "paragraph's source and target. Once memoQ has asked about its rows, such a paragraph lists them as "
                               + "sentences, each with its own taggedSource and the sourceStart/sourceLength go_to_segment takes; "
                               + "stage each with the paragraph's partId and the sentence's number.",
                        Segments = rows.Skip(offset).Take(limit).Select((p, i) =>
                        {
                            var r = p.Part;

                            // One grid row: its tags, when memoQ has asked about it,
                            // go on the paragraph itself. Several: one entry each.
                            var one = p.Sentences.Count == 1 ? p.Sentences[0] : null;
                            var tagged = one?.Tagged;
                            return new SegmentBody
                            {
                                Index = offset + i + 1,
                                PartId = r.PartId,
                                // Mended: memoQ's preview channel can garble a character
                                // (LiveRows.Garble); the rows memoQ asked about have it.
                                Source = p.Source,
                                TaggedSource = WorthShowing(tagged),
                                TaggedSourceCandidates = one?.Candidates?.ToArray(),
                                Target = string.IsNullOrEmpty(r.Target) ? null : MendedTarget(p, livePair),
                                // Looked up as memoQ will ask for it. By the live text, a pair
                                // staged earlier without tags matched exactly and was shown in
                                // place of the tagged one memoQ actually receives.
                                Staged = StagedTranslations.TryGetPeek(tagged ?? r.Source, livePair)?.Target,
                                Delivered = one?.Row?.Delivered,
                                TagNote = one?.Row?.TagNote,
                                IsActive = r.PartId == active ? true : (bool?)null,
                                Sentences = p.Sentences.Count < 2 ? null : p.Sentences.Select((s, n) => new SentenceBody
                                {
                                    Sentence = n + 1,
                                    Source = s.Source,
                                    SourceStart = s.Start,
                                    SourceLength = s.Length,
                                    TaggedSource = WorthShowing(s.Tagged),
                                    TaggedSourceCandidates = s.Candidates?.ToArray(),
                                    Requested = s.Known ? (bool?)null : false,
                                    Staged = StagedTranslations.TryGetPeek(s.LookupSource, livePair)?.Target,
                                    Delivered = s.Row?.Delivered,
                                    TagNote = s.Row?.TagNote,
                                    Status = s.Row?.Status == null ? null : RowStatus.Describe(s.Row.Status.Value)
                                }).ToArray()
                            };
                        }).ToArray()
                    }));
                    return;
                }
            }

            var doc = DocumentKeys.Captured(key, CaptureStore.Snapshot(), open, PreviewStore.Rows, out var problem);
            if (doc == null && problem != null)
            {
                // A key that names nothing is an error, never an empty document:
                // "0 segments" reads as "nothing to translate".
                TryWrite(ctx, 404, Json(new ErrorBody { Error = problem }));
                return;
            }

            if (doc == null)
            {
                TryWrite(ctx, 200, Json(new SegmentsBody
                {
                    Segments = new SegmentBody[0],
                    Total = 0,
                    Note = "Nothing captured yet – run Pre-translate once, or visit segments in the editor."
                }));
                return;
            }

            var pair = doc.SourceLangCode + "-" + doc.TargetLangCode;

            // Row by row where memoQ sent row ids: two rows with the same words
            // are then two items, each with what was delivered for it. The list
            // by text below is what is left for requests without ids.
            var byId = CaptureStore.RowsOf(doc.Key);
            if (byId.Count > 0)
            {
                TryWrite(ctx, 200, Json(new SegmentsBody
                {
                    DocumentKey = doc.Key,
                    Total = byId.Count,
                    Source = "translation requests: one item per grid row memoQ has asked about, in the order it first asked, "
                           + "with the source exactly as memoQ sent it. No target text - 'delivered' is what the plugin last "
                           + "handed memoQ for the row, which the translator may have changed since.",
                    Segments = byId.Skip(offset).Take(limit).Select((row, i) => new SegmentBody
                    {
                        Index = offset + i + 1,
                        Source = row.Source,
                        Staged = StagedTranslations.TryGetPeek(row.Source, pair)?.Target,
                        Delivered = row.Delivered,
                        TagNote = row.TagNote,
                        Status = row.Status == null ? null : RowStatus.Describe(row.Status.Value)
                    }).ToArray()
                }));
                return;
            }

            var slice = doc.Sources.Skip(offset).Take(limit).Select((source, i) =>
            {
                var staged = StagedTranslations.TryGetPeek(source, pair);

                // memoQ's own state for the row, when it told us. This is the
                // only way to tell a row that arrived pre-filled from one nobody
                // has touched, which is what a client asking "were the matches
                // checked" actually wants to know.
                int state;
                var status = doc.StatusBySource.TryGetValue(source, out state)
                    ? RowStatus.Describe(state)
                    : null;

                return new SegmentBody
                {
                    Index = offset + i + 1,
                    Source = source,
                    Staged = staged?.Target,
                    Status = status,
                };
            }).ToArray();

            TryWrite(ctx, 200, Json(new SegmentsBody
            {
                DocumentKey = doc.Key,
                Total = doc.Sources.Count,
                Segments = slice
            }));
        }

        /// <summary>
        /// A paragraph's target with the characters memoQ's preview channel
        /// garbled put back, from what the plugin delivered for its rows or has
        /// staged for them. What nothing known accounts for stays as it came.
        /// </summary>
        private static string MendedTarget(LiveRows.Paragraph p, string pair)
        {
            var target = p.Part.Target;
            if (!LiveRows.Garbled(target)) return target;

            foreach (var s in p.Sentences)
            {
                if (s.Row?.Delivered != null) target = LiveRows.MendRaw(target, LiveRows.Words(s.Row.Delivered));
                if (!LiveRows.Garbled(target)) break;
                var staged = StagedTranslations.TryGetPeek(s.LookupSource, pair)?.Target;
                if (staged != null) target = LiveRows.MendRaw(target, LiveRows.Words(staged));
                if (!LiveRows.Garbled(target)) break;
            }
            return target;
        }

        /// <summary>A row's source as memoQ sends it, when that says more than its text does: tags or escapes.</summary>
        private static string WorthShowing(string tagged)
        {
            if (string.IsNullOrEmpty(tagged)) return null;
            return string.Equals(StagedTranslations.Loose(tagged).Trim(), tagged.Trim(), StringComparison.Ordinal) ? null : tagged;
        }

        private void HandleConfirmed(HttpListenerContext ctx)
        {
            var key = Query(ctx)["document"];
            var limit = Math.Min(500, ParseInt(Query(ctx)["limit"], 100));

            var doc = DocumentKeys.Captured(key, CaptureStore.Snapshot(), OpenDocuments(), PreviewStore.Rows, out var problem);
            if (doc == null && problem != null)
            {
                // Until this said so, a GUID in the other spelling answered "no
                // confirmed pairs", which is a statement about the translator's work.
                TryWrite(ctx, 404, Json(new ErrorBody { Error = problem }));
                return;
            }

            var pairs = doc == null
                ? new List<DocumentMemory.Pair>()
                : DocumentMemory.GetAll(doc.Key, limit);

            TryWrite(ctx, 200, Json(new ConfirmedBody
            {
                DocumentKey = doc?.Key,
                Pairs = pairs.Select(p => new PairBody { Source = p.Source, Target = p.Target }).ToArray()
            }));
        }

        /// <summary>Names of the termbases ticked Read for the current project, for get_project.</summary>
        private static string[] ActiveTermbaseNames()
        {
            try
            {
                var flags = TermbaseSelection.All();
                return TermbaseSelection.ReadFor(TermbaseSelection.CurrentProject)
                    .Select(id => flags.ContainsKey(id) && !string.IsNullOrEmpty(flags[id].Name) ? flags[id].Name : "#" + id)
                    .ToArray();
            }
            catch (Exception ex)
            {
                PluginLog.Write("active termbases could not be listed", ex);
                return new string[0];
            }
        }

        /// <summary>The termbase ticked both Read and Project for this project, or null.</summary>
        private static TermbaseSelection.Flags ProjectTermbase(Guid project) =>
            TermbaseSelection.ProjectTermbaseFor(project);

        /// <summary>The request's query, read as UTF-8. See <see cref="BridgeQuery"/>.</summary>
        private static System.Collections.Specialized.NameValueCollection Query(HttpListenerContext ctx) =>
            BridgeQuery.Parse(ctx.Request.RawUrl);

        /// <summary>
        /// The live view's documents while the preview tool is connected, else
        /// none: without the tool nothing says what is open.
        /// </summary>
        private static List<PreviewStore.Part> OpenDocuments() =>
            PreviewStore.ToolAlive ? PreviewStore.Documents() : new List<PreviewStore.Part>();

        private void HandleTermLookup(HttpListenerContext ctx)
        {
            var text = Query(ctx)["text"] ?? "";
            var matches = TermIndex.Find(TermbaseSelection.CurrentProject, text);

            TryWrite(ctx, 200, Json(new TermsBody
            {
                Terms = (matches ?? (IReadOnlyList<TermIndex.Match>)new TermIndex.Match[0])
                    .Select(m => new TermBody
                    {
                        Source = m.Entry.Source,
                        Target = m.Entry.Target,
                        Forbidden = m.Entry.Forbidden
                    }).ToArray()
            }));
        }

        private void HandleTermAdd(HttpListenerContext ctx)
        {
            var req = Read<AddTermRequest>(ctx);
            if (req == null || string.IsNullOrWhiteSpace(req.Source) || string.IsNullOrWhiteSpace(req.Target))
            {
                TryWrite(ctx, 400, Json(new ErrorBody { Error = "source and target are required" }));
                return;
            }

            // Into the project termbase - the one ticked Project and Read for
            // this project - and nowhere else. A background termbase is the
            // translator's standing reference; a term decided for this job goes
            // into this job's termbase, which is the rule Trados's add_term
            // applies with scope 'project'.
            var project = TermbaseSelection.CurrentProject;
            var target = ProjectTermbase(project);
            if (target == null)
            {
                TryWrite(ctx, 400, Json(new ErrorBody
                {
                    Error = "No project termbase: nothing is ticked both Read and Project for this memoQ project. "
                          + "The user chooses one in the prompt editor under memoQ > Termbases…"
                }));
                return;
            }

            try
            {
                TermbaseWriter.AddTerm(target.Id, req.Source, req.Target, req.Forbidden ?? false, null);
            }
            catch (Exception ex)
            {
                TryWrite(ctx, 409, Json(new ErrorBody { Error = ex.Message }));
                return;
            }

            TryWrite(ctx, 200, Json(new OkBody
            {
                Ok = true,
                Message = "Term added to \u201c" + target.Name + "\u201d. memoQ's terminology pane and the prompts "
                        + "pick it up within a few seconds; Supervertaler for Trados and Workbench see it at once."
            }));
        }

        private void HandleStage(HttpListenerContext ctx)
        {
            var req = Read<StageRequest>(ctx);
            if (req?.Pairs == null || req.Pairs.Length == 0)
            {
                TryWrite(ctx, 400, Json(new ErrorBody { Error = "pairs is required and must be non-empty" }));
                return;
            }

            // The pair comes from the document being worked on, not from the
            // most recently created engine. memoQ builds one engine per target
            // language in the project, in an order of its own choosing, so the
            // "latest" engine can be the German one while every lookup is Dutch
            // — and translations staged under the wrong pair never match.
            // The most recently active capture bucket is the document the user
            // actually has in front of them.
            var active = CaptureStore.Get(null);
            var pair = active != null
                ? (active.SourceLangCode ?? "?") + "-" + (active.TargetLangCode ?? "?")
                : LangPair(_context);

            if (pair == null)
            {
                TryWrite(ctx, 409, Json(new ErrorBody
                {
                    Error = "No segments have been seen yet – the language pair is unknown. "
                          + "Ask the user to open their project and touch one segment (or run Pre-translate) first."
                }));
                return;
            }

            // A part id, where one was given, decides the source text: the
            // plugin has the row and can quote it exactly, so the caller is not
            // asked to retype it. Unknown ids are reported rather than silently
            // falling back, because a wrong id and a right one look identical in
            // the reply otherwise.
            var resolved = 0;
            var unknownParts = new List<string>();
            var unknownSentences = new List<string>();
            var taggedFromMemoQ = 0;
            var ambiguous = 0;
            var byItsTags = 0;
            var garbled = 0;
            var splitParagraphs = 0;
            var byWordsForRow = new HashSet<StagePairBody>();

            // Each row id's document laid out as the grid rows memoQ has asked
            // about, once per document for the whole call: the row itself says
            // what its tags are. Until 2026-12-18 the tags were looked up by the
            // row's WORDS, and a heading staged by its id was given the tags of
            // the table-of-contents entry that has the same words.
            var open = PreviewStore.Documents();
            var layouts = new Dictionary<Guid, Dictionary<string, LiveRows.Paragraph>>();
            var stagedFor = new Dictionary<StagePairBody, string>();

            foreach (var p in req.Pairs)
            {
                if (string.IsNullOrEmpty(p.PartId)) continue;

                var part = PreviewStore.GetPart(p.PartId);
                if (part == null || string.IsNullOrEmpty(part.Source))
                {
                    unknownParts.Add(p.PartId);
                    continue;
                }

                if (!layouts.TryGetValue(part.DocumentGuid, out var layout))
                {
                    layout = new Dictionary<string, LiveRows.Paragraph>(StringComparer.Ordinal);
                    foreach (var laid in LiveRows.For(part, open)) layout[laid.Part.PartId] = laid;
                    layouts[part.DocumentGuid] = layout;
                }
                layout.TryGetValue(p.PartId, out var paragraph);
                var count = paragraph?.Sentences.Count ?? 0;

                LiveRows.Sentence sentence = null;
                if (p.Sentence.HasValue)
                {
                    // A sentence number that names nothing is said, not guessed
                    // around: the pair keeps the source text it came with.
                    if (p.Sentence.Value < 1 || p.Sentence.Value > count)
                    {
                        unknownSentences.Add(p.PartId + "#" + p.Sentence.Value);
                        continue;
                    }
                    sentence = paragraph.Sentences[p.Sentence.Value - 1];
                }
                else if (count == 1) sentence = paragraph.Sentences[0];
                else if (count > 1) splitParagraphs++;

                // The live link's text can carry trailing whitespace that memoQ's grid
                // and translation request do not (an sdlxliff keeps the space between
                // sentences at the end of the segment). The source is matched with
                // that trimmed anyway; trimmed here too, so get_staged shows the
                // source as the grid does.
                p.Source = p.Sentence.HasValue ? sentence.Source.Trim() : part.Source.TrimEnd();
                if (sentence?.Tagged != null)
                {
                    // memoQ's own form of THIS row: staged as memoQ will ask for it.
                    p.Source = sentence.Tagged;
                    if (WorthShowing(sentence.Tagged) != null) taggedFromMemoQ++;
                }
                else if (sentence?.Candidates != null)
                {
                    // Several rows have these words, with different tags, and
                    // nothing says yet which row is which. The translation's own
                    // tags can: it was written for the one form it fits whole.
                    var fitting = sentence.Candidates.Where(c =>
                    {
                        var fit = TagShape.Fit(c, p.Target ?? "");
                        return fit.Valid && fit.Missing == 0;
                    }).ToList();

                    if (fitting.Count == 1) { p.Source = fitting[0]; byItsTags++; }
                    else { ambiguous++; byWordsForRow.Add(p); }
                }

                // A character memoQ's preview channel garbled, and no row to
                // put it back from: this source can match nothing memoQ asks.
                if (LiveRows.Garbled(p.Source)) garbled++;

                stagedFor[p] = p.PartId + (p.Sentence.HasValue ? "#" + p.Sentence.Value : "");
                resolved++;
            }

            // Trailing whitespace is removed from every target BEFORE staging,
            // at its end and before the tags it ends with. memoQ puts the
            // source's own trailing whitespace back on whatever a provider
            // returns, so a target must carry none (see TagShape.NormaliseTrailing).
            var respaced = 0;
            var staging = new List<StagedTranslations.Pair>(req.Pairs.Length);
            foreach (var p in req.Pairs)
            {
                var target = TagShape.NormaliseTrailing(p.Target, p.Source);
                if (!string.Equals(target, p.Target, StringComparison.Ordinal)) respaced++;
                stagedFor.TryGetValue(p, out var partId);
                staging.Add(new StagedTranslations.Pair
                {
                    Source = p.Source, Target = target, PartId = partId, ByWordsForRow = byWordsForRow.Contains(p)
                });
            }

            // A source staged without tags that memoQ asks for WITH tags inside
            // its text, and a target that has none: delivered, but without them,
            // and memoQ flags the row. Said now, while the assistant can still
            // add them. Tags at the ends of a row are added on delivery and need
            // no warning. (A source staged in tagged form is the tag check's
            // business below, so no row is warned about twice.)
            var captured = StagedTranslations.CapturedTaggedForms(pair);
            var untaggedTargets = staging.Count(p =>
                !string.IsNullOrEmpty(p.Source) && p.Target != null
                && !StagedTranslations.HasTags(p.Source) && !TagShape.HasInline(p.Target)
                && StagedTranslations.TaggedFormsOf(captured, p.Source).Any(form =>
                    TagShape.HasInline(form) && TagShape.Rebuild(form, p.Target) == null));

            // Tags compared before anything is stored. The QA checks already do
            // this, but only over a document Pre-translate has already written -
            // by then a dropped placeholder is in the translator's file.
            var tagProblems = StagedPairCheck.Describe(StagedPairCheck.Problems(
                staging.Select(p => new KeyValuePair<string, string>(p.Source, p.Target))));

            var sameWords = new List<string>();
            var replaced = new List<string>();
            var accepted = StagedTranslations.Stage(staging, pair, req.Label ?? "Claude", sameWords, replaced);

            // Pairs staged by their words for look-alike rows, whose
            // translations differ: every one is kept, but which row gets which
            // cannot be decided until the rows can be told apart.
            var undecided = staging.Where(s => s.ByWordsForRow)
                .GroupBy(s => StagedTranslations.Loose(s.Source).Trim(), StringComparer.Ordinal)
                .Where(g => g.Select(s => s.Target).Distinct(StringComparer.Ordinal).Count() > 1)
                .Select(g => g.Key).ToList();

            // Which of these can never match anything. Cheap, and it turns the
            // one failure staging cannot otherwise report into a sentence: a
            // source re-emitted with a single character wrong is accepted
            // silently and simply never fires.
            var missing = StagedSourceCheck.Describe(
                StagedSourceCheck.Unmatched(req.Pairs.Select(p => p.Source)));

            if (missing != null) PluginLog.Write("stage: " + missing);

            TryWrite(ctx, 200, Json(new OkBody
            {
                Ok = true,
                Message = accepted + " translation(s) staged. They reach the grid when the user runs "
                        + "Pre-translate or lands on the matching segments - matched by source text. "
                        + "Nothing is written into memoQ until then."
                        + (resolved == 0 ? "" : " " + resolved + " of them took their source text from the row id given, "
                            + "so no transcription was needed"
                            + (taggedFromMemoQ == 0 ? "." : ", " + taggedFromMemoQ + " in memoQ's own tagged form."))
                        + (unknownParts.Count == 0 ? "" : " WARNING: " + unknownParts.Count
                            + " pair(s) named a row id this plugin does not know (" + string.Join(", ", unknownParts.Take(3))
                            + "); their source text was used as given, so check it.")
                        + (unknownSentences.Count == 0 ? "" : " WARNING: " + unknownSentences.Count
                            + " pair(s) named a sentence its paragraph does not have (" + string.Join(", ", unknownSentences.Take(3))
                            + "); their source text was used as given, so check it against the sentences get_segments lists.")
                        + (splitParagraphs == 0 ? "" : " WARNING: " + splitParagraphs + " pair(s) named a paragraph memoQ splits "
                            + "into several grid rows, without saying which sentence. A whole paragraph matches none of its rows: "
                            + "stage each sentence with partId and sentence (get_segments lists them).")
                        + (byItsTags == 0 ? "" : " " + byItsTags + " pair(s) are for rows that share their words with rows that have "
                            + "other tags; each was stored under the tagged source its own target's tags fit.")
                        + (ambiguous == 0 ? "" : " NOTE: for " + ambiguous + " pair(s) the same words occur in several rows with "
                            + "different tags, nothing yet tells which row is which (taggedSourceCandidates in get_segments) and "
                            + "the target's tags do not settle it, so they were staged by their words, each kept under its row "
                            + "id. On delivery a row gets the one whose tags are its own, and a translation only ever in its own tags.")
                        + (undecided.Count == 0 ? "" : " WARNING: " + undecided.Count + " set(s) of such rows have DIFFERENT "
                            + "translations whose tags do not tell them apart (" + string.Join(", ", undecided.Take(3).Select(w => "\u201c" + Truncate(w, 40) + "\u201d"))
                            + "). All are kept, but each of those rows will get the one staged LAST. Put each row's own tags in "
                            + "its target (from taggedSourceCandidates), or have the user run Pre-translate once so the rows can "
                            + "be told apart, then stage them again.")
                        + (replaced.Count == 0 ? "" : " WARNING: " + replaced.Count + " pair(s) REPLACED a different translation "
                            + "staged for the same source under another row id (" + string.Join(", ", replaced.Distinct().Take(3).Select(w => "\u201c" + Truncate(w, 40) + "\u201d"))
                            + "). Rows with the same source and the same tags share one staged translation, and only the last is kept.")
                        + (garbled == 0 ? "" : " WARNING: " + garbled + " pair(s) have a source in which memoQ's live view garbled a "
                            + "character (shown as \uFFFD) and memoQ has not asked about the row yet, so the real character is not "
                            + "known and the pair cannot match. Have the user run Pre-translate once, read get_segments again and "
                            + "stage these again.")
                        + (respaced == 0 ? "" : " " + respaced + " target(s) had trailing whitespace removed, at the end or just "
                            + "before the tags they end with: memoQ adds the source's own when it writes the row, so it is never "
                            + "needed in a staged target.")
                        + (untaggedTargets == 0 ? "" : " WARNING: " + untaggedTargets + " pair(s) are for rows whose source has "
                            + "inline tags inside its text in memoQ, but the target has none. They will be delivered without those "
                            + "tags and memoQ will flag them. get_segments shows such a row's tagged source as taggedSource: copy "
                            + "its tags into the target and stage it again.")
                        + (sameWords.Count == 0 ? "" : " WARNING: " + sameWords.Count + " pair(s) have the same words as another "
                            + "staged pair whose target has different tags, and at least one of the two was staged without tags in "
                            + "its source (" + string.Join(", ", sameWords.Distinct().Take(3).Select(w => "\u201c" + Truncate(w, 40) + "\u201d"))
                            + "). The same words occur in rows with different tags; stage each by partId so each row gets its own. "
                            + "get_staged shows them with variants above 1.")
                        + (tagProblems == null ? "" : " WARNING: " + tagProblems
                            + " get_segments shows a row's tags as memoQ sends them, as taggedSource.")
                        + (missing == null ? "" : " WARNING: " + missing)
            }));
        }

        /// <summary>
        /// The staged pairs, paged and filtered.
        ///
        /// <para>This returned every pair with both texts, on one line. On a real
        /// job of 713 pairs that was 116,000 characters and overflowed the caller's
        /// output limit, so the one question it exists to answer - which of my
        /// translations did not land - could not be asked of it at all.</para>
        ///
        /// <para><c>neverServed=true</c> alone answers that, and with
        /// <c>compact=true</c> it answers in a few hundred bytes, because a pair
        /// that never fired does not need its target quoting back.</para>
        /// </summary>
        /// <summary>
        /// Did the staged translations land, and where did they not. One call, in
        /// place of reading every document, reading the staged list and joining
        /// the two by hand - which a real job needed three times.
        /// </summary>
        private void HandleStagedVerify(HttpListenerContext ctx)
        {
            // One document when one is named. A key that names none is refused:
            // it used to be ignored, and the answer then covered every document
            // while reading as the answer for the one asked about.
            Guid? only = null;
            var key = Query(ctx)["document"];
            if (!string.IsNullOrWhiteSpace(key))
            {
                var doc = DocumentKeys.Live(key, PreviewStore.Documents(), CaptureStore.Snapshot(), PreviewStore.Rows, out var problem);
                if (doc == null) { TryWrite(ctx, 404, Json(new ErrorBody { Error = problem })); return; }
                only = doc.DocumentGuid;
            }

            var max = Math.Min(500, Math.Max(1, ParseInt(Query(ctx)["limit"], 100)));
            var r = StagingVerdict.Build(only, max);

            TryWrite(ctx, 200, Json(new StagedVerifyBody
            {
                Rows = r.TotalRows,
                Matches = r.TotalMatches,
                Differs = r.TotalDiffers,
                Empty = r.TotalEmpty,
                NotStaged = r.TotalNotStaged,
                Truncated = r.Truncated,
                Note = StagingVerdict.Note(r),
                Documents = r.Documents.Select(d => new StagedVerifyDocumentBody
                {
                    Name = d.Name,
                    DocumentKey = d.Guid.ToString("D"),
                    Rows = d.Rows, Matches = d.Matches, Differs = d.Differs,
                    Empty = d.Empty, NotStaged = d.NotStaged
                }).ToArray(),
                Problems = r.Problems.Select(p => new StagedVerifyRowBody
                {
                    PartId = p.PartId, DocumentName = p.DocumentName,
                    Source = p.Source, Verdict = p.Verdict
                }).ToArray(),
                TagIssues = r.TotalTagProblems,
                TagProblems = r.TagProblems.Select(p => new StagedTagProblemBody
                {
                    PartId = p.PartId, Sentence = p.Sentence == 0 ? (int?)null : p.Sentence, DocumentName = p.DocumentName,
                    TaggedSource = p.TaggedSource, StagedTarget = p.StagedTarget, Note = p.Note
                }).ToArray()
            }));
        }

        private void HandleStagedList(HttpListenerContext ctx)
        {
            var offset = Math.Max(0, ParseInt(Query(ctx)["offset"], 0));
            var limit = Math.Min(1000, Math.Max(1, ParseInt(Query(ctx)["limit"], 200)));
            var compact = Query(ctx)["compact"] == "1" || Query(ctx)["compact"] == "true";
            var neverServed = Query(ctx)["neverServed"] == "1" || Query(ctx)["neverServed"] == "true";
            var contains = Query(ctx)["sourceContains"];
            var tagIssues = Query(ctx)["tagIssues"] == "1" || Query(ctx)["tagIssues"] == "true";

            var all = StagedTranslations.Snapshot(null);
            var total = all.Count;

            var filtered = all.AsEnumerable();
            if (neverServed) filtered = filtered.Where(e => e.TimesServed == 0);
            if (tagIssues) filtered = filtered.Where(e => e.TagNote != null);
            if (!string.IsNullOrEmpty(contains))
                filtered = filtered.Where(e => (e.Source ?? "").IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0);

            var matched = filtered.ToList();
            var page = matched.Skip(offset).Take(limit).ToList();

            TryWrite(ctx, 200, Json(new StagedListBody
            {
                Total = total,
                Matched = matched.Count,
                Offset = offset,
                Returned = page.Count,
                Staged = page.Select(e => new StagedEntryBody
                {
                    Source = e.Source,
                    // Compact drops the target, which is the bulk of the payload
                    // and the half the caller already knows: it wrote it.
                    Target = compact ? null : e.Target,
                    Label = compact ? null : e.Label,
                    TimesServed = e.TimesServed,
                    StagedUtc = compact ? null : e.StagedUtc.ToString("o"),
                    PartId = e.PartId,
                    // The same words staged more than once, with different tags:
                    // each is its own entry, and this says how many there are.
                    Variants = e.Variants > 1 ? e.Variants : (int?)null,
                    TagNote = e.TagNote
                }).ToArray()
            }));
        }

        private void HandleStagedClear(HttpListenerContext ctx)
        {
            var n = StagedTranslations.Clear();
            TryWrite(ctx, 200, Json(new OkBody { Ok = true, Message = n + " staged translation(s) cleared." }));
        }

        /// <summary>
        /// Opens a Send to memoQ's window (<see cref="SendInProgress"/>), for
        /// <c>?seconds=</c> (default 600, at most 1800). The companion window
        /// calls this before it resets the document and Pre-translates it, and
        /// <c>/v1/send/end</c> with the token afterwards, on every path,
        /// failures included. Not an assistant tool.
        /// </summary>
        private void HandleSendBegin(HttpListenerContext ctx)
        {
            var seconds = ParseInt(Query(ctx)["seconds"], 600);
            var token = SendInProgress.Begin(TimeSpan.FromSeconds(seconds));
            TryWrite(ctx, 200, Json(new SendBody { Ok = true, Token = token }));
        }

        /// <summary>
        /// Closes the window <c>?token=</c> opened. <c>ended</c> is false when
        /// it had already lapsed or a newer send replaced it.
        /// </summary>
        private void HandleSendEnd(HttpListenerContext ctx)
        {
            var ended = SendInProgress.End(Query(ctx)["token"]);
            TryWrite(ctx, 200, Json(new SendBody { Ok = true, Ended = ended }));
        }

        /// <summary>
        /// After a Send to memoQ: which of the document's staged translations are
        /// in memoQ now, by the live link, and why each other one is not (see
        /// <see cref="StagingVerdict.ForSend"/>). <c>?token=</c> is the send's;
        /// <c>quietMs</c> says how long the live link has brought nothing for the
        /// document, so the companion window can wait for memoQ's last writes.
        /// Not an assistant tool.
        /// </summary>
        /// <summary>
        /// The review grid: every row of the document the cursor is in (else
        /// the one updated last), with its staged translation and state.
        /// <c>since</c> is the version the caller has: when nothing has changed
        /// the answer is that alone, so a grid can ask every second for nothing.
        /// </summary>
        private void HandleGrid(HttpListenerContext ctx)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var body = new GridBody { Connected = PreviewStore.ToolAlive };

            // memoQ's own rows, when they can be read; else the live view's paragraphs.
            var first = PreviewStore.Documents().FirstOrDefault();
            MemoQRows.Snapshot memoQ = null;
            var got = first == null ? MemoQRows.Outcome.Unavailable : MemoQRows.Read(first.DocumentGuid, out memoQ);
            if (got == MemoQRows.Outcome.Busy)
            {
                // A dialogue or a send: whatever is on screen stays until memoQ is free.
                body.Busy = true;
                body.Rows = new GridRowBody[0];
                TryWrite(ctx, 200, Json(body));
                return;
            }
            body.Version = GridVersion(body.Connected);
            if (string.Equals(Query(ctx)["since"], body.Version, StringComparison.Ordinal))
            {
                body.Unchanged = true;
                TryWrite(ctx, 200, Json(body));
                return;
            }

            // A document switch while the rows are built: build again for the new
            // one, so an answer never carries the rows of a document memoQ left.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var open = PreviewStore.Documents();
                var document = open.FirstOrDefault();
                if (document == null) { body.Rows = new GridRowBody[0]; break; }

                var exact = memoQ != null && memoQ.Document == document.DocumentGuid;
                var r = exact ? GridRows.BuildExact(memoQ, document, open, SendInProgress.Last())
                    : GridRows.Build(document, open, SendInProgress.Last(), PreviewStore.GetActive());
                var now = PreviewStore.Documents().FirstOrDefault();
                if (now != null && now.DocumentGuid != document.DocumentGuid) continue;

                body.Exact = exact;
                body.Document = r.DocumentName;
                body.DocumentGuid = r.DocumentGuid.ToString();
                body.ActiveKey = r.ActiveKey;
                body.LastUpdate = r.LastUpdateUtc == DateTime.MinValue ? null : r.LastUpdateUtc.ToString("o");
                body.Rows = r.Rows.Select(x => new GridRowBody
                {
                    Key = x.Key, PartId = x.PartId, SourceStart = x.SourceStart, SourceLength = x.SourceLength,
                    Source = x.Source, InMemoQ = x.InMemoQ, Shared = x.InMemoQShared, Staged = x.Staged,
                    State = x.State, Note = x.Note, Joined = x.Joined,
                    Number = x.Number, Status = x.Status, MatchRate = x.MatchRate, Locked = x.Locked
                }).ToArray();
                break;
            }
            if (body.Rows == null) { body.Busy = true; body.Rows = new GridRowBody[0]; }
            body.Ms = sw.ElapsedMilliseconds;
            TryWrite(ctx, 200, Json(body));
        }

        /// <summary>Changes whenever anything the grid shows could have changed.</summary>
        private static string GridVersion(bool connected)
        {
            var send = SendInProgress.Last();
            return string.Join(".", MemoQRows.Changes, PreviewStore.Changes, CaptureStore.Changes, StagedTranslations.Changes,
                send == null ? "-" : send.Token + (send.EndBatch == long.MaxValue ? "r" : "e"), connected ? "c" : "d");
        }

        private void HandleSendVerify(HttpListenerContext ctx)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!SendInProgress.TryGetLast(Query(ctx)["token"], out var since, out var documentGuid))
            {
                TryWrite(ctx, 404, Json(new ErrorBody { Error = "That is not the latest Send to memoQ." }));
                return;
            }
            var body = new SendVerifyBody { Connected = PreviewStore.ToolAlive };
            var guid = documentGuid ?? PreviewStore.ActiveDocument();
            var document = guid.HasValue ? PreviewStore.Documents().FirstOrDefault(d => d.DocumentGuid == guid.Value) : null;
            if (document == null)
            {
                body.Problem = body.Connected
                    ? "the live link has no rows for the document that was sent"
                    : "the Supervertaler preview tool is not connected to memoQ, so memoQ's rows cannot be read";
                TryWrite(ctx, 200, Json(body));
                return;
            }

            var max = Math.Min(5000, Math.Max(1, ParseInt(Query(ctx)["limit"], 200)));
            var r = StagingVerdict.ForSend(document, since, max);
            body.Document = r.DocumentName;
            body.Staged = r.Staged;
            body.Landed = r.Landed;
            body.Truncated = r.Truncated;
            body.QuietMs = r.LastUpdateUtc == DateTime.MinValue ? -1 : (long)(DateTime.UtcNow - r.LastUpdateUtc).TotalMilliseconds;
            body.Rows = r.NotLanded.Select(x => new SendVerifyRowBody
            {
                PartId = x.PartId, Sentence = x.Sentence == 0 ? (int?)null : x.Sentence,
                Source = x.Source, Reason = x.Reason, Explanation = x.Explanation
            }).ToArray();
            body.Ms = sw.ElapsedMilliseconds;
            TryWrite(ctx, 200, Json(body));
        }

        private void HandlePromptList(HttpListenerContext ctx)
        {
            var library = new global::Supervertaler.Core.PromptLibrary();
            var prompts = library.GetAllPrompts()
                .Where(p => p != null && !p.IsQuickLauncher)
                .Select(p => new PromptInfoBody
                {
                    Name = p.Name,
                    RelativePath = p.RelativePath,
                    Category = p.Category,
                    Description = p.Description,
                    App = p.App
                }).ToArray();

            TryWrite(ctx, 200, Json(new PromptListBody { Prompts = prompts }));
        }

        private void HandlePromptGet(HttpListenerContext ctx)
        {
            var rel = Query(ctx)["path"] ?? "";
            var library = new global::Supervertaler.Core.PromptLibrary();
            var prompt = library.GetPromptByRelativePath(rel);

            if (prompt == null)
            {
                TryWrite(ctx, 404, Json(new ErrorBody { Error = "no prompt at " + rel }));
                return;
            }

            TryWrite(ctx, 200, Json(new PromptBody
            {
                Name = prompt.Name,
                RelativePath = prompt.RelativePath,
                Category = prompt.Category,
                Description = prompt.Description,
                Content = prompt.Content
            }));
        }

        /// <summary>
        /// The product to mark a chat-saved prompt for.
        ///
        /// <para>memoQ unless the caller says otherwise, because a prompt drafted
        /// over this bridge was written by a model looking at a memoQ project,
        /// against memoQ's own way of delivering segments. Marking it "both"
        /// would offer Trados a prompt describing a runtime it does not
        /// have.</para>
        ///
        /// <para>An unrecognised value is treated as no answer rather than
        /// rejected: the prompt is worth saving either way, and the wrong
        /// consequence of guessing here is a prompt that shows up in one list
        /// too many, not a lost one.</para>
        /// </summary>
        private static string AppFor(string requested)
        {
            switch ((requested ?? "").Trim().ToLowerInvariant())
            {
                case "both": return "both";
                case "trados": return "trados";
                case "workbench": return "workbench";
                case "memoq": return "memoq";
                default: return "memoq";
            }
        }

        private void HandlePromptSave(HttpListenerContext ctx)
        {
            var req = Read<SavePromptRequest>(ctx);
            if (req == null || string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Content))
            {
                TryWrite(ctx, 400, Json(new ErrorBody { Error = "name and content are required" }));
                return;
            }

            var library = new global::Supervertaler.Core.PromptLibrary();

            // Existing prompt of that name in that category updates in place;
            // otherwise this creates a new file. Same semantics as the editor.
            var category = string.IsNullOrWhiteSpace(req.Category) ? "Translate" : req.Category.Trim();
            var existing = library.GetAllPrompts().FirstOrDefault(p =>
                string.Equals(p.Name, req.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Category ?? "", category, StringComparison.OrdinalIgnoreCase));

            var prompt = existing ?? new global::Supervertaler.Core.Models.PromptTemplate
            {
                Name = req.Name.Trim(),
                Category = category
            };

            if (prompt.IsReadOnly)
            {
                TryWrite(ctx, 400, Json(new ErrorBody { Error = "that prompt is read-only" }));
                return;
            }

            prompt.Content = req.Content;
            if (!string.IsNullOrWhiteSpace(req.Description)) prompt.Description = req.Description.Trim();

            // Recorded by the bridge rather than asked for, and not overridable:
            // everything arriving here was written by a model, and a caller must
            // not be able to describe its own output as hand-written. It is the
            // same fact AutoPrompt records about its drafts, by the route that
            // produced it - which is what the translator sees when they wonder
            // where a prompt came from, and what makes the runtime hold back the
            // glossary from a prompt that carries its own locked terms.
            prompt.DraftedBy = "chat";

            // Which product it is for. Only on a NEW prompt, unlike DraftedBy:
            // the app field is a restriction rather than a description - a prompt
            // marked for one product vanishes from the other's list - so
            // re-saving must not quietly take a prompt away from a product that
            // has been using it.
            if (existing == null) prompt.App = AppFor(req.App);

            // Stamped with the project's languages rather than asked for, because
            // the bridge knows them and the caller would have to be told. Only on
            // a new prompt: re-saving an existing one must not silently relabel a
            // prompt written for another pair.
            if (existing == null && _context != null)
            {
                prompt.SourceLang = _context.SourceLangCode ?? string.Empty;
                prompt.TargetLang = _context.TargetLangCode ?? string.Empty;
            }

            library.SavePrompt(prompt);
            PromptResolver.Invalidate();

            TryWrite(ctx, 200, Json(new OkBody
            {
                Ok = true,
                // memoQ's own library since 21 Nov 2026: Trados no longer sees it.
                Message = "Saved to the memoQ prompt library as \"" + prompt.Name + "\" (" + prompt.RelativePath + "). "
                        + "Recorded as drafted by the chat. "
                        + "Because it is a drafted prompt, the runtime sends its own locked terms rather than "
                        + "the translator's glossary as well - forbidden terms still go. "
                        + "The user selects it in memoQ under Resources > Settings > MT > Supervertaler > Prompt."
            }));
        }

        /// <summary>
        /// AutoPrompt: draft a project-specific translation prompt from what
        /// the plugin has seen, using the plugin's own provider, model and key.
        ///
        /// Lives in the bridge rather than in the prompt editor because this is
        /// where the inputs are — captured segments, confirmed pairs, the
        /// glossary — and where the API key is (memoQ stores it encrypted; an
        /// external process cannot read it). The editor is a thin caller.
        ///
        /// Deliberately NOT in the MCP tool registry: when Claude is the client,
        /// Claude is the model, and it drafts prompts with save_prompt directly.
        /// This endpoint is for the button.
        /// </summary>
        private void HandleAutoPrompt(HttpListenerContext ctx)
        {
            var req = Read<AutoPromptRequest>(ctx) ?? new AutoPromptRequest();
            var context = _context;
            var general = context?.General;

            // A missing key, or one this computer cannot unlock, is said here rather
            // than sent to the provider blank (ApiKeys.ForRequest).
            var key = general == null ? default(ApiKeys.Resolved) : context.ResolveApiKey(general.Provider);
            if (general == null || key.Problem != null || (Settings.LlmProviders.NeedsKey(general.Provider) && !key.HasKey))
            {
                TryWrite(ctx, 409, Json(new ErrorBody
                {
                    Error = key.Problem != null
                        ? key.Problem + " AutoPrompt uses the plugin's provider and key."
                        : "No API key is configured in memoQ's Supervertaler settings. "
                          + "AutoPrompt uses the plugin's provider and key; set them under "
                          + "Resource console > MT settings: edit your MT profile and click the gear icon beside Supervertaler."
                }));
                return;
            }
            var apiKey = key.Key;

            var doc = ResolveAutoPromptSource(req.Document);
            if (doc.Sources.Count == 0)
            {
                TryWrite(ctx, 409, Json(new ErrorBody
                {
                    Error = "No document text is available yet. Open the document in memoQ so the preview "
                          + "tool can read it, or run Pre-translate once (with the Pre-translate-only box "
                          + "ticked it costs nothing), then try again."
                }));
                return;
            }

            try
            {
                var plan = PlanAutoPrompt(req, doc, general, apiKey, mayClassify: true);

                // Phase 2: the generation itself.
                string raw;
                string stopped;          // the provider's own word for why it stopped
                bool ranOutOfRoom;
                using (var client = Settings.LlmProviders.CreateClient(general.Provider, general.Model, apiKey, general.Endpoint))
                {
                    var meta = global::Supervertaler.Core.PromptGenerator.BuildMetaPrompt(plan.Context);
                    raw = LocalServer.AskAsync(general, client,
                            ct => client.SendPromptAsync(meta, maxTokens: 32768, cancellationToken: ct),
                            meta, null, CancellationToken.None)
                        .GetAwaiter().GetResult();

                    // Read before the using ends: these belong to the client.
                    stopped = client.LastFinishReason;
                    ranOutOfRoom = client.WasTruncated;
                }

                var content = ExtractDraft(raw, stopped);

                // The prompt is about to become the one every segment of this job
                // is translated with, so it is checked before it is handed back
                // rather than after somebody notices the output. A refusal costs
                // one regeneration; a pass that should have been a refusal costs a
                // document. Shared with Supervertaler for Trados.
                // Checked against the section list the meta-prompt asked for, not
                // only for internal damage: a response cut off part-way loses a run
                // of sections off the end, and nothing else in the file has to look
                // wrong for that to be true.
                //
                // Measured, since it bounds the value: all seven domain templates
                // end with OUTPUT FORMAT, so a plain tail cut already trips the
                // output-format check on its own. What this adds is a refusal that
                // NAMES the sections that never arrived, and a search of the text
                // rather than of the numbered run - the older check reads the run
                // of headings starting at 1, so a model that misnumbers one heading
                // can hide the sections after it from that check but not from this.
                var check = global::Supervertaler.Core.PromptValidator.Validate(
                    content, global::Supervertaler.Core.PromptGenerator.SectionsFor(plan.Domain));
                if (!check.Ok)
                {
                    PluginLog.Write("AutoPrompt: refused a draft of " + content.Length
                        + " chars for " + doc.Key + " - " + string.Join(" | ", check.Failures));
                    TryWrite(ctx, 502, Json(new ErrorBody
                    {
                        Error = "The model's answer came back incomplete, so nothing has been "
                            + "saved." + Environment.NewLine + Environment.NewLine + check.Describe()
                            + Environment.NewLine + Environment.NewLine
                            + "Press Generate again - this usually succeeds on a second attempt."
                            + Because(stopped)
                    }));
                    return;
                }

                // The memoQ project's own name, which is what its title bar shows
                // and what the translator calls the job. Used as-is: the pair is
                // already in the frontmatter, the chooser shows it, and appending
                // it produced "Example project (patent, en-nl) eng-dut" - the same
                // fact twice, in two vocabularies.
                //
                // The language codes are a fallback for having nothing better to
                // say, not a component of a good name.
                var nameBits = new List<string>();
                if (!string.IsNullOrWhiteSpace(doc.ProjectName))
                {
                    nameBits.Add(doc.ProjectName.Trim());
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(doc.Client)) nameBits.Add(doc.Client.Trim());
                    else if (!string.IsNullOrWhiteSpace(plan.Domain)) nameBits.Add(plan.Domain);

                    nameBits.Add((doc.SourceLangCode ?? "?") + "-" + (doc.TargetLangCode ?? "?"));
                }

                PluginLog.Write($"AutoPrompt: drafted {content.Length} chars for {doc.Key} "
                    + $"(domain {plan.Domain}, {plan.TermCount} terms, {plan.PairCount} confirmed pairs)");

                TryWrite(ctx, 200, Json(new AutoPromptResponse
                {
                    Content = content,
                    SuggestedName = string.Join(" ", nameBits),
                    Domain = plan.Domain,
                    Summary = plan.Summary,
                    Description = "Generated by AutoPrompt from the memoQ project"
                        + (plan.TermCount == 0 ? " – glossary derived from the document (no glossary hits)" : ""),
                    TermCount = plan.TermCount,
                    ConfirmedPairCount = plan.PairCount,
                    SourceLang = context.SourceLangCode,
                    TargetLang = context.TargetLangCode
                }));
            }
            catch (Exception ex)
            {
                PluginLog.Write("AutoPrompt failed", ex);
                TryWrite(ctx, 500, Json(new ErrorBody { Error = "AutoPrompt failed: " + ex.Message }));
            }
        }

        /// <summary>
        /// The provider's own stop reason, as a sentence, or nothing.
        ///
        /// <para>Only the values that actually mean "ran out of room" are turned
        /// into a cause. Anything else - a normal stop, a content filter, silence -
        /// is left unsaid rather than guessed at, because the wrong cause sends the
        /// user to the wrong setting. Before this was captured all four causes left
        /// identical wreckage and the message could only describe the symptom.</para>
        /// </summary>
        private static string Because(string stopped)
        {
            if (string.IsNullOrWhiteSpace(stopped)) return "";
            var r = stopped.Trim().ToLowerInvariant();
            if (r != "max_tokens" && r != "length") return "";

            return Environment.NewLine + Environment.NewLine
                + "The provider reported that the model hit its output limit "
                + "(" + stopped.Trim() + "), so the answer stopped where it did "
                + "rather than being finished.";
        }

        /// <summary>
        /// The generated prompt out of the model's answer.
        ///
        /// <para>A start delimiter with no end is the signature of a truncated
        /// response, and used to fall through to the raw answer - which saved the
        /// truncation, delimiter line and all, without a word. It is now an error.
        /// No delimiters at all is a different thing: some models ignore the
        /// instruction and return a bare prompt, which is complete and usable, so
        /// that case still falls back. Either way the content is validated after.</para>
        /// </summary>
        private static string ExtractDraft(string raw, string stopped)
        {
            var parsed = global::Supervertaler.Core.PromptGenerator.ParseGeneratedPrompt(raw);
            if (parsed != null) return parsed;

            if (raw != null && raw.IndexOf("===PROMPT_START===", StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException(
                    "The model's answer begins the prompt but never ends it, which means it "
                    + "was cut off. Nothing has been saved. Press Generate again."
                    + Because(stopped));

            return raw;
        }
        /// <summary>
        /// Everything AutoPrompt assembles before it says a word to the model: the
        /// source text, the glossary hits, the confirmed pairs, the project
        /// metadata and the host constraints.
        ///
        /// It exists so that the preview and the generation cannot disagree. A
        /// preview that rebuilt the context separately would be a second
        /// implementation of the same assembly, and the first time the two drifted
        /// the preview would start lying about what was sent – which is worse
        /// than having no preview at all.
        /// </summary>
        private sealed class AutoPromptPlan
        {
            public global::Supervertaler.Core.PromptGenerationContext Context;
            public string Domain;
            public string Summary;
            public int TermCount;
            public int PairCount;
        }

        /// <param name="mayClassify">
        /// False for the preview, which must cost nothing.
        /// </param>
        private AutoPromptPlan PlanAutoPrompt(
            AutoPromptRequest req, AutoPromptSource doc,
            Settings.SupervertalerGeneralSettings general, string apiKey, bool mayClassify)
        {
            var sources = doc.Sources;
            var sourceLang = PromptBuilder.DescribeLanguage(doc.SourceLangCode);
            var targetLang = PromptBuilder.DescribeLanguage(doc.TargetLangCode);

            var analysis = global::Supervertaler.Core.DocumentAnalyzer.Analyze(doc.Plain);

            // Glossary hits across the whole document, deduplicated.
            var terms = new List<global::Supervertaler.Core.Models.TermEntry>();
            if (req.IncludeTerms)
            {
                // A blank line between paragraphs: the matcher treats one line
                // break as a space, so a single one would let a term span two.
                var matches = TermIndex.FindForModel(TermbaseSelection.CurrentProject, string.Join("\n\n", doc.Plain))
                              ?? (IReadOnlyList<TermIndex.Match>)new TermIndex.Match[0];
                terms = matches
                    .GroupBy(m => m.Entry.Source + "\t" + m.Entry.Target, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First().Entry)
                    .Select(e => new global::Supervertaler.Core.Models.TermEntry
                    {
                        SourceTerm = e.Source,
                        TargetTerm = e.Target,
                        Forbidden = e.Forbidden,
                        SourceLang = sourceLang,
                        TargetLang = targetLang,
                        TermbaseName = "Supervertaler glossary"
                    })
                    .ToList();
            }

            // The translator's confirmed pairs are the TM here: not fuzzy
            // matches from an archive, but this document's own approved
            // renderings.
            var pairs = req.IncludeConfirmed
                ? DocumentMemory.GetAll(doc.Key, 60).Select(p => new global::Supervertaler.Core.Models.TmMatch
                {
                    SourceText = p.Source,
                    TargetText = p.Target,
                    MatchPercentage = 100,
                    TmName = "Confirmed in memoQ"
                }).ToList()
                : new List<global::Supervertaler.Core.Models.TmMatch>();

            // Phase 1: domain and a one-line description. Normally the editor
            // has already run /v1/autoprompt/classify and the user confirmed
            // or changed the domain, which arrives in the request; only a
            // caller that skipped that step pays for the classification here.
            string detectedDomain, description;
            if (!string.IsNullOrWhiteSpace(req.Domain))
            {
                detectedDomain = req.Domain.Trim();
                description = req.Description ?? "";
            }
            else if (mayClassify)
            {
                Classify(doc.Plain, analysis.PrimaryDomain, general, apiKey,
                    out detectedDomain, out description);
            }
            else
            {
                // The preview costs nothing, so it settles for the keyword guess.
                // In practice the editor has classified already and sends the
                // domain the user confirmed.
                detectedDomain = analysis.PrimaryDomain;
                description = "";
            }

            var summary = string.IsNullOrEmpty(description)
                ? $"{analysis.SegmentCount:N0} {doc.Unit} | {analysis.WordCount:N0} words"
                : $"Context: {description} | {analysis.SegmentCount:N0} {doc.Unit} | {analysis.WordCount:N0} words";

            var meta = new List<string>();
            if (!string.IsNullOrWhiteSpace(doc.Client)) meta.Add("Client: " + doc.Client);
            if (!string.IsNullOrWhiteSpace(doc.Domain)) meta.Add("memoQ domain: " + doc.Domain);
            if (!string.IsNullOrWhiteSpace(doc.Subject)) meta.Add("memoQ subject: " + doc.Subject);
            var hint = string.Join("\n", new[] { string.Join(" | ", meta), req.Hint ?? "" }
                .Where(s => !string.IsNullOrWhiteSpace(s)));

            return new AutoPromptPlan
            {
                Domain = detectedDomain,
                Summary = summary,
                TermCount = terms.Count,
                PairCount = pairs.Count,
                Context = new global::Supervertaler.Core.PromptGenerationContext
                {
                    SourceLang = sourceLang,
                    TargetLang = targetLang,
                    DetectedDomain = detectedDomain,
                    AnalysisSummary = summary,
                    SegmentCount = sources.Count,
                    SegmentUnit = doc.Unit,
                    SourceSegments = sources,
                    TermbaseTerms = terms,
                    TotalTermCount = terms.Count,
                    TmPairs = pairs,
                    UserContextHint = hint,
                    HostConstraints = MemoQHostConstraints,

                    // The selected memory bank, whole. A drafted prompt is the
                    // one place a client's standing decisions can be written in
                    // once and then apply to every request of the job, which is
                    // both cheaper and more reliable than re-sending the bank
                    // with each batch - so this is where the bank is worth the
                    // most, and where it is least worth trimming.
                    KbContext = _context?.KbContextForAutoPrompt()
                }
            };

        }

        /// <summary>
        /// POST /v1/autoprompt/preview – the meta-prompt itself, verbatim,
        /// without sending it anywhere.
        ///
        /// AutoPrompt gathers its context from four places the translator cannot
        /// see at once: the live document, the glossary, their own confirmed
        /// segments, and memoQ's project metadata. Approving a call that takes
        /// minutes and costs money on faith is a poor deal when the briefing box
        /// is right there and one look at the assembled context is what tells you
        /// whether it needs filling in.
        /// </summary>
        private void HandleAutoPromptPreview(HttpListenerContext ctx)
        {
            var req = Read<AutoPromptRequest>(ctx) ?? new AutoPromptRequest();
            var context = _context;
            var general = context?.General;

            if (general == null)
            {
                TryWrite(ctx, 409, Json(new ErrorBody
                {
                    Error = "memoQ has not built a Supervertaler engine yet. Open a document first."
                }));
                return;
            }

            var doc = ResolveAutoPromptSource(req.Document);
            if (doc.Sources.Count == 0)
            {
                TryWrite(ctx, 409, Json(new ErrorBody
                {
                    Error = "No document text is available yet. Open the document in memoQ so the preview "
                          + "tool can read it, or run Pre-translate once, then try again."
                }));
                return;
            }

            try
            {
                // No key: a preview makes no request, so it never classifies.
                var plan = PlanAutoPrompt(req, doc, general, null, mayClassify: false);

                TryWrite(ctx, 200, Json(new AutoPromptPreviewResponse
                {
                    MetaPrompt = global::Supervertaler.Core.PromptGenerator.BuildMetaPrompt(plan.Context),
                    Origin = doc.Origin,
                    DocumentName = doc.DocumentName,
                    SegmentCount = doc.Sources.Count,
                    Unit = doc.Unit,
                    TermCount = plan.TermCount,
                    ConfirmedPairCount = plan.PairCount,
                    Provider = general.Provider,
                    Model = general.Model
                }));
            }
            catch (Exception ex)
            {
                PluginLog.Write("AutoPrompt preview failed", ex);
                TryWrite(ctx, 500, Json(new ErrorBody { Error = "Could not assemble the context: " + ex.Message }));
            }
        }

        /// <summary>
        /// The text AutoPrompt should work from, and the document it belongs to.
        ///
        /// Two sources exist and they are very unequal. The capture store fills as
        /// segments pass through translation, so on a project the translator has
        /// merely opened it holds whatever rows they happened to visit — one, in
        /// the case that prompted this. The preview tool has had the entire
        /// document since memoQ opened it. Classifying and drafting from one
        /// sentence produced a "general" domain for a patent, which is what a
        /// reader of the resulting prompt would have had to live with.
        ///
        /// So: prefer the live document when it is richer, and keep the capture
        /// store's metadata either way, because client, domain and subject arrive
        /// on translation requests and the preview channel carries none of them.
        /// </summary>
        private sealed class AutoPromptSource
        {
            /// <summary>
            /// The segments as they arrive, tag markers and all. This is what the
            /// drafting call sees, because a document's tag behaviour is one of the
            /// things a project prompt most needs to pin down and it is invisible
            /// once the markers are gone. The prompt AutoPrompt wrote for the
            /// Trados side of the same job devotes a whole section to this document
            /// mixing tagged digits with Unicode subscripts; the memoQ side could
            /// not, because the evidence was stripped before drafting.
            /// </summary>
            public List<string> Sources = new List<string>();

            /// <summary>
            /// The same segments with the markers removed, for the passes that want
            /// prose: keyword analysis, domain classification and glossary
            /// matching. A tag marker is not a word, and letting one act like one
            /// skews all three.
            /// </summary>
            public List<string> Plain = new List<string>();
            public string SourceLangCode;
            public string TargetLangCode;
            public string Client;
            public string Domain;
            public string Subject;
            public string DocumentName;

            /// <summary>
            /// The memoQ project's own name, which is what the title bar shows and
            /// therefore what the translator calls this job. Not in the MT
            /// metadata - only a document GUID is - so it comes from resolving
            /// that GUID against memoQ's folders.
            /// </summary>
            public string ProjectName;

            public string Origin;

            /// <summary>
            /// What one entry of <c>Sources</c> is: "segments" from the capture
            /// store, "paragraphs" from the live document. A preview part is a
            /// paragraph, and a 370-segment document showed as 170 for as long as
            /// the two were labelled alike.
            /// </summary>
            public string Unit = "segments";

            /// <summary>The capture key, which is what DocumentMemory is filed under.</summary>
            public string Key;
        }

        private AutoPromptSource ResolveAutoPromptSource(string documentKey)
        {
            var captured = CaptureStore.Get(documentKey);
            var context = _context;

            var result = new AutoPromptSource
            {
                SourceLangCode = captured?.SourceLangCode ?? context?.SourceLangCode,
                TargetLangCode = captured?.TargetLangCode ?? context?.TargetLangCode,
                Client = captured?.Client,
                Domain = captured?.Domain,
                Subject = captured?.Subject,
                Key = captured?.Key ?? documentKey,
                ProjectName = ProjectNameOf(captured?.DocumentId)
            };

            if (captured != null)
            {
                result.Sources = captured.Sources.ToList();
                result.Plain = result.Sources.Select(TagBridge.StripTagMarkers).ToList();
                result.Origin = "captured segments";
                result.Unit = "segments";
            }

            // The live document, when the preview tool is connected and holds more
            // than has been captured. Its rows are paragraphs, which is if anything
            // better for classification than a scattering of sentences.
            // "docs:<guid>,<guid>,..." - several documents drafted from as one.
            // A memoQ VIEW is several files merged into one editor tab, and memoQ
            // reports it as separate documents with nothing marking them as one
            // tab: measured on a real three-file view, each carried its own view
            // guid as well as its own id and import path. So the caller names the
            // set and this only concatenates it, in the order given, each
            // document's paragraphs in its own order.
            const string setPrefix = "docs:";
            if (PreviewStore.ToolAlive
                && (documentKey ?? "").StartsWith(setPrefix, StringComparison.Ordinal))
            {
                var wantedDocs = documentKey.Substring(setPrefix.Length)
                    .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => { Guid g; return Guid.TryParse(part.Trim(), out g) ? g : Guid.Empty; })
                    .Where(g => g != Guid.Empty)
                    .Distinct()
                    .ToList();

                var rows = PreviewStore.RowsOfDocuments(wantedDocs);
                if (rows.Count > 0)
                {
                    result.Sources = rows
                        .Select(r => r.Source ?? string.Empty)
                        .Where(t => !string.IsNullOrWhiteSpace(TagBridge.StripTagMarkers(t)))
                        .ToList();
                    result.Plain = result.Sources.Select(TagBridge.StripTagMarkers).ToList();

                    var documents = rows.Select(r => r.DocumentGuid).Distinct().Count();
                    result.DocumentName = documents + (documents == 1 ? " document" : " documents") + " memoQ is showing";
                    result.Origin = "the live document (" + documents + " documents together)";
                    result.Unit = "paragraphs";

                    var head = rows[0];
                    result.SourceLangCode = head.SourceLangCode ?? result.SourceLangCode;
                    result.TargetLangCode = head.TargetLangCode ?? result.TargetLangCode;
                }

                return result;
            }

            if (PreviewStore.ToolAlive)
            {
                // The document the caller actually chose, when the key names one
                // the preview tool is reporting. Without this the largest live
                // document won whatever was picked - fine with one document open,
                // wrong with several, and on a project whose MT plugins are
                // disabled EVERY document is live-only, so the choice is the only
                // thing distinguishing them.
                Guid chosen;
                var wanted = Guid.TryParse(documentKey ?? "", out chosen) && chosen != Guid.Empty ? chosen : Guid.Empty;

                // None chosen: the document the cursor is in, and only when
                // memoQ has not said where the cursor is, the largest.
                var cursor = PreviewStore.ActiveDocument();

                var live = PreviewStore.Documents()
                    .Where(d => d != null)
                    .Where(d => wanted == Guid.Empty || d.DocumentGuid == wanted)
                    .Select(d => new { d.DocumentGuid, d.DocumentName, Rows = PreviewStore.Rows(d.DocumentGuid) })
                    .OrderByDescending(d => cursor.HasValue && d.DocumentGuid == cursor.Value)
                    .ThenByDescending(d => d.Rows.Count)
                    .FirstOrDefault();

                // A document chosen by name has nothing captured to beat.
                if (live != null && (live.Rows.Count > result.Sources.Count || wanted != Guid.Empty))
                {
                    result.Sources = live.Rows
                        .Select(r => r.Source ?? string.Empty)
                        .Where(t => !string.IsNullOrWhiteSpace(TagBridge.StripTagMarkers(t)))
                        .ToList();

                    result.Plain = result.Sources.Select(TagBridge.StripTagMarkers).ToList();

                    result.DocumentName = live.DocumentName ?? result.DocumentName;
                    result.Origin = "the live document";
                    result.Unit = "paragraphs";

                    var first = live.Rows.FirstOrDefault();
                    if (first != null)
                    {
                        result.SourceLangCode = first.SourceLangCode ?? result.SourceLangCode;
                        result.TargetLangCode = first.TargetLangCode ?? result.TargetLangCode;
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// The project a document belongs to, or null. Labels only: memoQ gives a
        /// plugin a GUID and nothing else, so this reads the folder the GUID lives
        /// in and must never be used as a key.
        /// </summary>
        private static string ProjectNameOf(Guid? documentId)
        {
            if (documentId == null || documentId == Guid.Empty) return null;

            try { return DocumentNames.Resolve(documentId.Value)?.Project; }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// memoQ's own answer, when the model has too little text to give one. A
        /// project carries both fields in its metadata, and that beats defaulting
        /// to "general" on a document the classifier never really saw.
        ///
        /// Subject is tried first, deliberately. memoQ's own guidance is that
        /// Subject holds the subject matter and Domain holds the end client, which
        /// is the opposite of what the names suggest and is why translators have
        /// asked which is which for years. Reading Domain first offered a client
        /// name as a subject-matter guess on any project filled in the recommended
        /// way. Domain stays as the second guess, because plenty of projects do
        /// use it for subject matter regardless.
        ///
        /// Note that this ordering governs only this fallback. The prompt itself
        /// shows the model both fields under memoQ's own labels and interprets
        /// neither, which is the right treatment for a convention this contested.
        /// </summary>
        private static string DomainFromProject(string domain, string subject)
        {
            foreach (var candidate in new[] { subject, domain })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;

                var needle = candidate.Trim().ToLowerInvariant().TrimEnd('s');

                foreach (var known in global::Supervertaler.Core.DocumentContextClassifier.Domains)
                {
                    var k = (known ?? string.Empty).ToLowerInvariant();
                    if (k.Length == 0 || k == "general") continue;
                    if (k.TrimEnd('s') == needle) return known;
                }
            }

            return null;
        }

        /// POST /v1/autoprompt/classify — the cheap first step: what kind of
        /// document is this? The editor shows the answer and lets the user
        /// confirm or correct it before the expensive generation call, as the
        /// Trados plugin does. Returns the detected domain, a one-line
        /// description, and the list of domains the generator has templates for.
        /// </summary>
        private void HandleClassify(HttpListenerContext ctx)
        {
            var req = Read<AutoPromptRequest>(ctx) ?? new AutoPromptRequest();
            var context = _context;
            var general = context?.General;

            var key = general == null ? default(ApiKeys.Resolved) : context.ResolveApiKey(general.Provider);
            if (general == null || key.Problem != null || (Settings.LlmProviders.NeedsKey(general.Provider) && !key.HasKey))
            {
                TryWrite(ctx, 409, Json(new ErrorBody { Error = key.Problem ?? "No API key is configured in memoQ's Supervertaler settings." }));
                return;
            }
            var apiKey = key.Key;

            var doc = ResolveAutoPromptSource(req.Document);
            if (doc.Sources.Count == 0)
            {
                TryWrite(ctx, 409, Json(new ErrorBody
                {
                    Error = "No document text is available yet. Open the document in memoQ so the preview "
                          + "tool can read it, or run Pre-translate once, then try again."
                }));
                return;
            }

            // Classification reads prose: tag markers are not evidence of a domain.
            var sources = doc.Plain;
            var analysis = global::Supervertaler.Core.DocumentAnalyzer.Analyze(sources);

            Classify(sources, analysis.PrimaryDomain, general, apiKey,
                out var domain, out var description);

            // memoQ knows what kind of project this is. Prefer that over a guess
            // the model could not really make.
            if (string.IsNullOrWhiteSpace(domain) || domain.Equals("general", StringComparison.OrdinalIgnoreCase))
            {
                var fromProject = DomainFromProject(doc.Domain, doc.Subject);
                if (fromProject != null)
                {
                    domain = fromProject;
                    description = (string.IsNullOrWhiteSpace(description) ? "" : description + " ")
                        + $"(domain taken from the memoQ project, which is set to {doc.Domain ?? doc.Subject}.)";
                }
            }

            PluginLog.Write($"AutoPrompt classify: {sources.Count} source(s) from {doc.Origin}, "
                + $"domain={domain}");

            TryWrite(ctx, 200, Json(new ClassifyResponse
            {
                Domain = domain,
                Description = description,
                KeywordDomain = analysis.PrimaryDomain,
                Domains = global::Supervertaler.Core.DocumentContextClassifier.Domains,
                SegmentCount = analysis.SegmentCount,
                WordCount = analysis.WordCount,
                Origin = doc.Origin,
                Unit = doc.Unit
            }));
        }

        /// <summary>One short model call: domain plus a one-line description. Falls back to the keyword domain on any failure.</summary>
        private static void Classify(
            List<string> sources, string keywordDomain,
            Settings.SupervertalerGeneralSettings general, string apiKey,
            out string domain, out string description)
        {
            domain = keywordDomain;
            description = "";
            try
            {
                var sample = global::Supervertaler.Core.DocumentContextClassifier.BuildSample(sources);
                if (string.IsNullOrEmpty(sample)) return;

                string classified;
                using (var client = Settings.LlmProviders.CreateClient(general.Provider, general.Model, apiKey, general.Endpoint))
                {
                    var user = global::Supervertaler.Core.DocumentContextClassifier.BuildUserPrompt(sample);
                    var system = global::Supervertaler.Core.DocumentContextClassifier.SystemPrompt;
                    classified = LocalServer.AskAsync(general, client,
                            ct => client.SendPromptAsync(user, system, maxTokens: 300, cancellationToken: ct, suppressLog: true),
                            user, system, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }

                global::Supervertaler.Core.DocumentContextClassifier.Parse(classified, out var aiDomain, out var aiDesc);
                if (!string.IsNullOrEmpty(aiDomain)) { domain = aiDomain; description = aiDesc ?? ""; }
            }
            catch (Exception ex)
            {
                PluginLog.Write("AutoPrompt: classification failed; using keyword domain", ex);
            }
        }

        [DataContract]
        internal class ClassifyResponse
        {
            [DataMember(Name = "domain")] public string Domain { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "keywordDomain")] public string KeywordDomain { get; set; }
            [DataMember(Name = "domains")] public string[] Domains { get; set; }
            [DataMember(Name = "segmentCount")] public int SegmentCount { get; set; }
            [DataMember(Name = "wordCount")] public int WordCount { get; set; }

            /// <summary>"segments" or "paragraphs" - what segmentCount counts.</summary>
            [DataMember(Name = "unit")] public string Unit { get; set; }

            /// <summary>
            /// Where the text came from. The dialog used to report the capture
            /// store's count, which read "1 segment captured" on a run that in
            /// fact drafted from 374 paragraphs of the live document.
            /// </summary>
            [DataMember(Name = "origin")] public string Origin { get; set; }
        }

        [DataContract]
        internal class AutoPromptPreviewResponse
        {
            [DataMember(Name = "metaPrompt")] public string MetaPrompt { get; set; }
            [DataMember(Name = "origin")] public string Origin { get; set; }
            [DataMember(Name = "documentName")] public string DocumentName { get; set; }
            [DataMember(Name = "segmentCount")] public int SegmentCount { get; set; }
            [DataMember(Name = "unit")] public string Unit { get; set; }
            [DataMember(Name = "termCount")] public int TermCount { get; set; }
            [DataMember(Name = "confirmedPairCount")] public int ConfirmedPairCount { get; set; }
            [DataMember(Name = "provider")] public string Provider { get; set; }
            [DataMember(Name = "model")] public string Model { get; set; }
        }

        /// <summary>
        /// What the memoQ runtime actually does with a prompt — the ways it
        /// differs from the Trados plugin the meta-prompt was written for.
        /// </summary>
        private const string MemoQHostConstraints =
            "This prompt will run inside memoQ, through the Supervertaler MT plugin. The runtime differs from " +
            "the defaults described above in these ways, and the generated prompt MUST reflect them:\n" +
            "- The prompt is the SYSTEM prompt of every request. During Pre-translate the runtime delivers " +
            "numbered batches of about 10 segments in the format described above; during interactive work it " +
            "delivers ONE segment at a time with no numbering. The prompt must handle both: when a single " +
            "unnumbered segment is delivered, return only its translation.\n" +
            "- EVERY character the model returns is written verbatim into the target cell, exactly as in Trados. " +
            "Keep the translator-comment convention described above exactly as written, [[TC: ...]] included. " +
            "No other non-translation text of any kind.\n" +
            "- Inline formatting arrives as tag markers such as <t1>...</t1> or <b>...</b>. The prompt must " +
            "require every marker to be reproduced exactly, in the equivalent position, never invented, dropped " +
            "or renumbered.\n" +
            "- The document sample below retains its tag markers, so inspect them. Note any pattern worth " +
            "locking: a symbol or digit that appears sometimes inside a tag pair and sometimes as a plain " +
            "Unicode character, tags wrapping nothing but a symbol, or tags nested unusually. Where the same " +
            "thing is represented two ways in one document, the prompt must forbid harmonising it in either " +
            "direction: normalising a tagged digit into a Unicode character destroys a tag pair, and expanding " +
            "a Unicode character into a tagged digit invents one. Do NOT state which notation the runtime uses " +
            "as though it were fixed \u2013 the sample may have been rendered by a different channel than the " +
            "one that will deliver the segments. State the rule in terms of what arrives.\n" +
            "- The runtime appends, per request, the glossary terms found in that request's segments and up to " +
            "five of the translator's own CONFIRMED translations from this document as reference. The prompt " +
            "should say that confirmed translations supplied at request time take precedence over the prompt's " +
            "own glossary where they conflict, because they are the translator's later decisions.\n" +
            "- Glossary terms supplied at request time are marked as either preferred or FORBIDDEN. Forbidden " +
            "terms are absolute. Preferred terms should be followed unless clearly wrong for the sentence.\n" +
            "- Those runtime terms come from a glossary file the translator edits, which is normally exported " +
            "from this prompt's own glossary table, so the two are the same terminology in two places. The " +
            "prompt should say that where they disagree the runtime terms govern, because the file is the copy " +
            "the translator maintains, and that a runtime FORBIDDEN term overrides this prompt's glossary even " +
            "when the glossary locks that exact rendering.\n" +
            "- IMPORTANT – the TERMINOLOGY DATA above did NOT come from a project termbase. It is the set of " +
            "hits from the user's GENERAL glossary (patents, legal, technical, all mixed) that happen to occur " +
            "in this document, and a general glossary carries senses that are wrong for a given text: " +
            "\"application\" as a patent application (aanvrage) in a document about software applications, " +
            "\"program\" as a course of study in a document about computer programs. Therefore: (a) read the " +
            "document text and decide, term by term, whether the glossary sense is the sense this document " +
            "uses; (b) where the document plainly uses a different sense, LOCK the document's sense and say " +
            "explicitly that the glossary rendering does not apply here; (c) present glossary-derived " +
            "mappings as \"preferred (from the general glossary)\", not as \"project termbase\", and never " +
            "write \"never use X\" against a rendering merely because the glossary offered another – reserve " +
            "prohibitions for terms actually marked FORBIDDEN. Getting this wrong locks a nonsense rendering " +
            "into every segment of the job.\n" +
            "- Because the whole prompt is re-sent with every ~10-segment request, aim for 1500-3000 words " +
            "rather than 2000-5000: complete, but no padding.\n" +
            "- Use the placeholders {{SOURCE_LANGUAGE}} and {{TARGET_LANGUAGE}} for the language names wherever " +
            "they occur, instead of writing the names out. Do NOT use any other {{PLACEHOLDER}}; the runtime " +
            "fills only those two.";

        [DataContract]
        internal class AutoPromptRequest
        {
            [DataMember(Name = "document")] public string Document { get; set; }
            [DataMember(Name = "hint")] public string Hint { get; set; }
            [DataMember(Name = "domain")] public string Domain { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "includeTerms")] public bool IncludeTerms { get; set; } = true;
            [DataMember(Name = "includeConfirmed")] public bool IncludeConfirmed { get; set; } = true;
        }

        [DataContract]
        internal class AutoPromptResponse
        {
            [DataMember(Name = "content")] public string Content { get; set; }
            [DataMember(Name = "suggestedName")] public string SuggestedName { get; set; }
            [DataMember(Name = "domain")] public string Domain { get; set; }
            [DataMember(Name = "summary")] public string Summary { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "termCount")] public int TermCount { get; set; }
            [DataMember(Name = "confirmedPairCount")] public int ConfirmedPairCount { get; set; }

            /// <summary>
            /// The languages the prompt was written for. A prompt is not
            /// direction-neutral — it names them in its role, locks terminology
            /// one way round and carries register rules for one target — so the
            /// draft is stamped with the pair it was drafted against and the
            /// plugin can say so later if it is used the other way round.
            /// </summary>
            [DataMember(Name = "sourceLang")] public string SourceLang { get; set; }

            [DataMember(Name = "targetLang")] public string TargetLang { get; set; }
        }

        // ── preview tool channel ─────────────────────────────────────────
        //
        // memoQ's Preview SDK talks to a separate process, not to a plugin. So
        // Supervertaler.MemoQ.Preview.exe registers as a preview tool, receives
        // memoQ's pushes, and forwards them here — the same bridge, the same
        // token. What it forwards is exactly what the MT SDK never showed us:
        // target text, the active row, the document's real name.

        /// <summary>The project follows what the preview tool shows - see <see cref="ProjectFollow"/>.</summary>
        private void Follow(Guid documentGuid, string documentName)
        {
            try { ProjectFollow.Follow(documentGuid, documentName, _context); }
            catch (Exception ex) { PluginLog.Write("ProjectFollow failed", ex); }
        }

        /// <summary>
        /// The editor's "Sync with memoQ": take the project from the document
        /// memoQ is showing, now, and say what happened in words the panel can show.
        /// </summary>
        private void HandleProjectSync(HttpListenerContext ctx)
        {
            if (!PreviewStore.ToolAlive)
            {
                TryWrite(ctx, 200, Json(new OkBody { Ok = false, Message = "The live document link is not connected, so memoQ has not said which document is open. "
                    + "memoQ starts the Supervertaler preview tool itself when it is enabled under Options \u2192 External preview tools; then click into a segment and try again." }));
                return;
            }

            var doc = PreviewStore.Documents().FirstOrDefault(d => d.DocumentGuid != Guid.Empty);
            if (doc == null)
            {
                TryWrite(ctx, 200, Json(new OkBody { Ok = false, Message = "The live document link is connected but memoQ has not reported a document yet. Click into a segment in memoQ and try again." }));
                return;
            }

            DocumentNames.Names names = null;
            try { names = ProjectFollow.Follow(doc.DocumentGuid, doc.DocumentName, _context); }
            catch (Exception ex) { PluginLog.Write("ProjectFollow failed", ex); }

            if (names == null || names.ProjectId == Guid.Empty)
            {
                // Deliberately not "the folder was not found": the folder is
                // found. A project checked out from a memoQ server stores its
                // documents under short codes rather than under the id memoQ
                // hands a plugin, so nothing on disk carries that id, and the
                // document's own name is then the only way to place it.
                TryWrite(ctx, 200, Json(new OkBody { Ok = false, Message = "memoQ is showing '" + (doc.DocumentName ?? doc.DocumentGuid.ToString("D"))
                    + "', but none of the projects memoQ knows about holds a document of that name or id, so the project cannot be named. "
                    + "This happens when two projects hold a file of the same name - naming one of them could file a memory bank against the wrong client - "
                    + "and on a project checked out from a server whose documents memoQ stores without their id." }));
                return;
            }

            TryWrite(ctx, 200, Json(new OkBody { Ok = true, Message = "Project: " + names.Project }));
        }

        private void HandlePreviewContent(HttpListenerContext ctx)
        {
            var req = Read<PreviewContentRequest>(ctx);
            var parts = (req?.Parts ?? new PreviewPartBody[0])
                .Where(p => p != null && !string.IsNullOrEmpty(p.PartId))
                .Select(p => new PreviewStore.Part
                {
                    PartId = p.PartId,
                    DocumentGuid = Guid.TryParse(p.DocumentGuid, out var g) ? g : Guid.Empty,
                    DocumentName = p.DocumentName,
                    ImportPath = p.ImportPath,
                    SourceLangCode = p.SourceLangCode,
                    TargetLangCode = p.TargetLangCode,
                    Source = p.Source ?? "",
                    Target = p.Target ?? "",
                    WordCount = p.WordCount,
                    CharCount = p.CharCount
                })
                .ToList();

            PreviewStore.Upsert(parts);
            PreviewStore.NoteTool(true);
            var shownPart = parts.FirstOrDefault(x => x.DocumentGuid != Guid.Empty);
            if (shownPart != null) Follow(shownPart.DocumentGuid, shownPart.DocumentName);
            TryWrite(ctx, 200, Json(new OkBody { Ok = true, Message = parts.Count + " part(s) stored" }));
        }

        private void HandlePreviewIds(HttpListenerContext ctx)
        {
            var req = Read<PreviewIdsRequest>(ctx);

            // A body that could not be read says nothing about what is open, and
            // must not be taken for "nothing is": that would empty the live view.
            if (req?.PartIds != null)
            {
                var dropped = PreviewStore.KeepOnly(req.PartIds);
                if (dropped > 0)
                    PluginLog.Write("Live view: " + dropped + " paragraph(s) of documents no longer open in memoQ dropped.");
            }

            PreviewStore.NoteTool(true);
            TryWrite(ctx, 200, Json(new OkBody { Ok = true }));
        }

        private void HandlePreviewHighlight(HttpListenerContext ctx)
        {
            var req = Read<PreviewHighlightRequest>(ctx);
            if (req?.Part != null) PreviewStore.Upsert(new[]
            {
                new PreviewStore.Part
                {
                    PartId = req.Part.PartId,
                    DocumentGuid = Guid.TryParse(req.Part.DocumentGuid, out var g) ? g : Guid.Empty,
                    DocumentName = req.Part.DocumentName,
                    ImportPath = req.Part.ImportPath,
                    SourceLangCode = req.Part.SourceLangCode,
                    TargetLangCode = req.Part.TargetLangCode,
                    Source = req.Part.Source ?? "",
                    Target = req.Part.Target ?? "",
                    WordCount = req.Part.WordCount,
                    CharCount = req.Part.CharCount
                }
            });

            PreviewStore.SetActive(req?.Part == null ? null : new PreviewStore.Active
            {
                PartId = req.Part.PartId,
                SourceStart = req.SourceStart, SourceLength = req.SourceLength,
                TargetStart = req.TargetStart, TargetLength = req.TargetLength,
                AtUtc = DateTime.UtcNow
            });
            if (req?.Part != null && Guid.TryParse(req.Part.DocumentGuid, out var shown)) Follow(shown, req.Part.DocumentName);
            PreviewStore.NoteTool(true);
            TryWrite(ctx, 200, Json(new OkBody { Ok = true }));
        }

        private void HandlePreviewStatus(HttpListenerContext ctx)
        {
            var req = Read<PreviewStatusRequest>(ctx);
            PreviewStore.NoteTool(req?.Connected ?? false);
            TryWrite(ctx, 200, Json(new OkBody { Ok = true }));
        }

        /// <summary>Long-poll: the tool asks, and waits up to ~25 s for something to do.</summary>
        private void HandlePreviewCommands(HttpListenerContext ctx)
        {
            var wait = Math.Min(25, ParseInt(Query(ctx)["wait"], 20));
            PreviewStore.NoteTool(true);
            var commands = PreviewStore.TakeCommands(TimeSpan.FromSeconds(wait));

            TryWrite(ctx, 200, Json(new PreviewCommandsBody
            {
                Commands = commands.Select(c => new PreviewCommandBody
                {
                    Type = c.Type,
                    PartId = c.PartId,
                    SourceStart = c.SourceStart,
                    SourceLength = c.SourceLength,
                    Part = ToBody(PreviewStore.GetPart(c.PartId))
                }).ToArray()
            }));
        }

        private void HandleActiveSegment(HttpListenerContext ctx)
        {
            if (!PreviewStore.ToolAlive)
            {
                TryWrite(ctx, 409, Json(new ErrorBody
                {
                    Error = "The Supervertaler preview tool is not connected, so the active segment is unknown. "
                          + "It starts with memoQ once registered under Options > External preview tools; "
                          + "if it is not running, ask the user to start Supervertaler.MemoQ.Preview.exe."
                }));
                return;
            }

            var active = PreviewStore.GetActive();
            var part = PreviewStore.GetPart(active?.PartId);
            if (part == null)
            {
                TryWrite(ctx, 200, Json(new ActiveSegmentBody { Note = "No segment has been selected yet in this session." }));
                return;
            }

            var rows = PreviewStore.Rows(part.DocumentGuid);
            var index = rows.FindIndex(r => r.PartId == part.PartId);

            // A part is a paragraph; the focused range says which sentence of it
            // — which memoQ grid row — the cursor is on. Cut it out so the
            // caller gets the segment, not the paragraph, when they differ.
            string Slice(string text, int start, int length)
            {
                if (string.IsNullOrEmpty(text) || length <= 0 || start < 0 || start >= text.Length) return null;
                var cut = text.Substring(start, Math.Min(length, text.Length - start));
                return cut.Length == text.Length ? null : cut;
            }

            TryWrite(ctx, 200, Json(new ActiveSegmentBody
            {
                Index = index >= 0 ? index + 1 : 0,
                Part = ToBody(part),
                ActiveSource = Slice(part.Source, active.SourceStart, active.SourceLength),
                ActiveTarget = Slice(part.Target, active.TargetStart, active.TargetLength),
                SourceSelectionStart = active.SourceStart, SourceSelectionLength = active.SourceLength,
                TargetSelectionStart = active.TargetStart, TargetSelectionLength = active.TargetLength,
                SelectedAgoSeconds = (int)(DateTime.UtcNow - active.AtUtc).TotalSeconds
            }));
        }

        /// <summary>
        /// go_to_segment. Resolved to a part id here, executed by the preview
        /// tool through RequestHighlightChange — the call memoQ's own PDF tool
        /// uses to select a row from outside.
        /// </summary>
        private void HandleGoTo(HttpListenerContext ctx)
        {
            var req = Read<GoToRequest>(ctx) ?? new GoToRequest();

            if (!PreviewStore.ToolAlive)
            {
                TryWrite(ctx, 409, Json(new ErrorBody { Error = "The Supervertaler preview tool is not connected; memoQ cannot be navigated." }));
                return;
            }

            PreviewStore.Part target = null;
            if (!string.IsNullOrEmpty(req.PartId))
            {
                target = PreviewStore.GetPart(req.PartId);
            }
            else if (req.Index.GetValueOrDefault() > 0)
            {
                var doc = DocumentKeys.Live(req.Document, PreviewStore.Documents(), CaptureStore.Snapshot(), PreviewStore.Rows, out var problem);
                if (doc == null) { TryWrite(ctx, 404, Json(new ErrorBody { Error = problem })); return; }

                var rows = PreviewStore.Rows(doc.DocumentGuid);
                if (req.Index.Value <= rows.Count) target = rows[req.Index.Value - 1];
            }

            if (target == null)
            {
                TryWrite(ctx, 404, Json(new ErrorBody { Error = "No such segment. Use get_segments to see indexes and part ids." }));
                return;
            }

            // A part is a paragraph. A range within it says which sentence —
            // memoQ's grid row — to land on; without one, the whole paragraph.
            var start = Math.Max(0, req.SourceStart ?? 0);
            var wanted = req.SourceLength ?? 0;
            var length = wanted > 0 ? Math.Min(wanted, Math.Max(0, target.Source.Length - start)) : 0;

            PreviewStore.Enqueue(new PreviewStore.Command
            {
                Type = "goto", PartId = target.PartId, SourceStart = start, SourceLength = length
            });

            var shown = length > 0 && start < target.Source.Length
                ? target.Source.Substring(start, Math.Min(length, target.Source.Length - start))
                : target.Source;
            TryWrite(ctx, 200, Json(new OkBody
            {
                Ok = true,
                Message = "Asked memoQ to select \"" + Truncate(TagBridge.StripTagMarkers(shown), 60) + "\"."
            }));
        }

        private static string Truncate(string s, int n) =>
            string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "…";

        private static PreviewPartBody ToBody(PreviewStore.Part p)
        {
            if (p == null) return null;
            return new PreviewPartBody
            {
                PartId = p.PartId,
                DocumentGuid = p.DocumentGuid.ToString("D"),
                DocumentName = p.DocumentName,
                ImportPath = p.ImportPath,
                SourceLangCode = p.SourceLangCode,
                TargetLangCode = p.TargetLangCode,
                Source = p.Source,
                Target = p.Target,
                WordCount = p.WordCount,
                CharCount = p.CharCount
            };
        }

        [DataContract]
        internal class PreviewPartBody
        {
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "documentGuid")] public string DocumentGuid { get; set; }
            [DataMember(Name = "documentName", EmitDefaultValue = false)] public string DocumentName { get; set; }
            [DataMember(Name = "importPath", EmitDefaultValue = false)] public string ImportPath { get; set; }
            [DataMember(Name = "sourceLangCode", EmitDefaultValue = false)] public string SourceLangCode { get; set; }
            [DataMember(Name = "targetLangCode", EmitDefaultValue = false)] public string TargetLangCode { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
            [DataMember(Name = "wordCount")] public int WordCount { get; set; }
            [DataMember(Name = "charCount")] public int CharCount { get; set; }
        }

        [DataContract] internal class PreviewContentRequest { [DataMember(Name = "parts")] public PreviewPartBody[] Parts { get; set; } }
        [DataContract] internal class PreviewIdsRequest { [DataMember(Name = "partIds")] public string[] PartIds { get; set; } }
        [DataContract] internal class PreviewStatusRequest { [DataMember(Name = "connected")] public bool Connected { get; set; } }

        [DataContract]
        internal class PreviewHighlightRequest
        {
            [DataMember(Name = "part")] public PreviewPartBody Part { get; set; }
            [DataMember(Name = "sourceStart")] public int SourceStart { get; set; }
            [DataMember(Name = "sourceLength")] public int SourceLength { get; set; }
            [DataMember(Name = "targetStart")] public int TargetStart { get; set; }
            [DataMember(Name = "targetLength")] public int TargetLength { get; set; }
        }

        [DataContract]
        internal class PreviewCommandsBody { [DataMember(Name = "commands")] public PreviewCommandBody[] Commands { get; set; } }

        [DataContract]
        internal class PreviewCommandBody
        {
            [DataMember(Name = "type")] public string Type { get; set; }
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "sourceStart")] public int SourceStart { get; set; }
            [DataMember(Name = "sourceLength")] public int SourceLength { get; set; }
            [DataMember(Name = "part", EmitDefaultValue = false)] public PreviewPartBody Part { get; set; }
        }

        [DataContract]
        internal class ActiveSegmentBody
        {
            [DataMember(Name = "index")] public int Index { get; set; }
            [DataMember(Name = "part", EmitDefaultValue = false)] public PreviewPartBody Part { get; set; }
            [DataMember(Name = "activeSource", EmitDefaultValue = false)] public string ActiveSource { get; set; }
            [DataMember(Name = "activeTarget", EmitDefaultValue = false)] public string ActiveTarget { get; set; }
            [DataMember(Name = "sourceSelectionStart")] public int SourceSelectionStart { get; set; }
            [DataMember(Name = "sourceSelectionLength")] public int SourceSelectionLength { get; set; }
            [DataMember(Name = "targetSelectionStart")] public int TargetSelectionStart { get; set; }
            [DataMember(Name = "targetSelectionLength")] public int TargetSelectionLength { get; set; }
            [DataMember(Name = "selectedAgoSeconds")] public int SelectedAgoSeconds { get; set; }
            [DataMember(Name = "note", EmitDefaultValue = false)] public string Note { get; set; }
        }

        [DataContract]
        internal class GoToRequest
        {
            // Nullable for the same reason as AddTermRequest.Forbidden.
            [DataMember(Name = "index")] public int? Index { get; set; }
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "document")] public string Document { get; set; }
            [DataMember(Name = "sourceStart")] public int? SourceStart { get; set; }
            [DataMember(Name = "sourceLength")] public int? SourceLength { get; set; }
        }

        // ── QA over the live view ────────────────────────────────────────

        /// <summary>The live document to run QA on: the one asked for, else the most recently active. Null with a reason when there is none.</summary>
        private static List<PreviewStore.Part> QaRows(HttpListenerContext ctx, out string problem, out PreviewStore.Part doc)
        {
            problem = null; doc = null;
            if (!PreviewStore.ToolAlive)
            {
                problem = "The Supervertaler preview tool is not connected, so the target text is not available. "
                        + "QA checks need it; ask the user to start Supervertaler.MemoQ.Preview.exe (memoQ auto-starts it once registered).";
                return null;
            }

            doc = DocumentKeys.Live(Query(ctx)["document"], PreviewStore.Documents(), CaptureStore.Snapshot(), PreviewStore.Rows, out problem);
            return doc == null ? null : PreviewStore.Rows(doc.DocumentGuid);
        }

        // ── SuperMemory ──────────────────────────────────────────────
        //
        // The translator's own notes on a client: terminology decisions and the
        // reasoning behind them, style rules, standing instructions. Read-only,
        // and read on demand rather than injected: this is the path used when
        // someone says "look at the memory bank for this project" mid-chat.
        //
        // Query-string parameter names match the Trados bridge exactly, because
        // one MCP server exe serves both products.

        private void HandleSuperMemoryBanks(HttpListenerContext ctx)
        {
            TryWrite(ctx, 200, Json(SuperMemory.Banks(SharedSettings.MemoryBank)));
        }

        private void HandleSuperMemoryContext(HttpListenerContext ctx)
        {
            var q = Query(ctx);

            // No bank named falls back to the one selected for this project,
            // which is normally nothing. It never falls back to "whichever was
            // used last": a bank supplies one client's terminology, and the
            // wrong one reads exactly like the right one.
            var named = Trim(q["bank"]);
            var bank = named ?? SharedSettings.MemoryBank;

            int budget;
            if (!int.TryParse(q["tokenBudget"], out budget)) budget = 0;

            var context = _context;

            // The open project's instructions go with the active bank only: a bank
            // asked for by name is not this project's context.
            var instructions = named == null ? OpenProjectInstructions(context) : null;

            TryWrite(ctx, 200, Json(SuperMemory.Context(
                bank,
                Trim(q["q"]),
                Trim(q["domain"]),
                budget,
                PromptBuilder.DescribeLanguage(context?.SourceLangCode),
                PromptBuilder.DescribeLanguage(context?.TargetLangCode),
                Trim(SharedSettings.MemoryBankProjectName),
                instructions)));
        }

        /// <summary>
        /// The instructions of the project memoQ has open, read now: its folder
        /// from memoQ's project list by the project last recorded (by a request or
        /// the live link), else the engine's own. Null when there is none.
        /// </summary>
        private static global::Supervertaler.Core.ProjectInstructions.Loaded OpenProjectInstructions(EngineContext context)
        {
            try
            {
                Guid.TryParse(SharedSettings.MemoryBankProject ?? "", out var project);
                var folder = MemoQProjects.FolderOf(project) ?? context?.ProjectFolderOrNull();
                return folder == null ? null : global::Supervertaler.Core.ProjectInstructions.Load(folder, context?.TargetLangCode);
            }
            catch (Exception ex)
            {
                PluginLog.Write("Could not read the project instructions for get_supermemory_context", ex);
                return null;
            }
        }

        private void HandleSuperMemorySearch(HttpListenerContext ctx)
        {
            var q = Query(ctx);

            int limit;
            if (!int.TryParse(q["limit"], out limit)) limit = 0;

            TryWrite(ctx, 200, Json(SuperMemory.Search(
                Trim(q["bank"]) ?? SharedSettings.MemoryBank,
                Trim(q["q"]),
                limit)));
        }

        private static string Trim(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return value.Trim();
        }

        private void HandleQaCheck(HttpListenerContext ctx)
        {
            var type = (Query(ctx)["type"] ?? "").ToLowerInvariant();
            if (type != "numbers" && type != "tags" && type != "nbsp" && type != "terminology")
            {
                TryWrite(ctx, 400, Json(new ErrorBody { Error = "missing or unknown 'type' – use numbers, tags, nbsp or terminology" }));
                return;
            }

            var rows = QaRows(ctx, out var problem, out var doc);
            if (rows == null) { TryWrite(ctx, 409, Json(new ErrorBody { Error = problem })); return; }

            var limit = Math.Min(200, ParseInt(Query(ctx)["limit"], 50));

            // The tag check works on memoQ's own tags, row by row; the others on
            // the live view's paragraphs.
            var result = type == "tags"
                ? QaChecks.RunTags(LiveRows.Build(rows, LiveRows.RowsFor(doc, PreviewStore.Documents())), limit)
                : QaChecks.Run(type, rows, limit, TermbaseSelection.CurrentProject);

            TryWrite(ctx, 200, Json(new QaBody
            {
                Check = result.Check,
                DocumentName = doc.DocumentName,
                Checked = result.Checked,
                Found = result.Found,
                Truncated = result.Truncated,
                Note = result.Note,
                Unit = "paragraph – pass 'index' to go_to_segment to jump there",
                Issues = result.Issues.Select(i => new QaIssueBody
                {
                    Index = i.Index, PartId = i.PartId, Detail = i.Detail, Source = i.Source, Target = i.Target
                }).ToArray()
            }));
        }

        private void HandleInconsistencies(HttpListenerContext ctx)
        {
            var rows = QaRows(ctx, out var problem, out var doc);
            if (rows == null) { TryWrite(ctx, 409, Json(new ErrorBody { Error = problem })); return; }

            var limit = Math.Min(500, ParseInt(Query(ctx)["limit"], 50));
            var offset = ParseInt(Query(ctx)["offset"], 0);
            var groups = QaChecks.Inconsistencies(rows);

            TryWrite(ctx, 200, Json(new InconsistenciesBody
            {
                DocumentName = doc.DocumentName,
                Total = groups.Count,
                Unit = "paragraph – the same source paragraph translated differently",
                Note = groups.Count == 0 ? "No repeated source paragraph has more than one translation." : null,
                Groups = groups.Skip(offset).Take(limit).Select(g => new InconsistencyGroupBody
                {
                    Source = g.Source,
                    Occurrences = g.Occurrences.Select(o => new OccurrenceBody { Index = o.Index, PartId = o.PartId, Target = o.Target }).ToArray()
                }).ToArray()
            }));
        }

        [DataContract]
        internal class QaBody
        {
            [DataMember(Name = "check")] public string Check { get; set; }
            [DataMember(Name = "documentName", EmitDefaultValue = false)] public string DocumentName { get; set; }
            [DataMember(Name = "unit")] public string Unit { get; set; }
            [DataMember(Name = "checked")] public int Checked { get; set; }
            [DataMember(Name = "found")] public int Found { get; set; }
            [DataMember(Name = "truncated")] public bool Truncated { get; set; }
            [DataMember(Name = "note", EmitDefaultValue = false)] public string Note { get; set; }
            [DataMember(Name = "issues")] public QaIssueBody[] Issues { get; set; }
        }

        [DataContract]
        internal class QaIssueBody
        {
            [DataMember(Name = "index")] public int Index { get; set; }
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "detail")] public string Detail { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
        }

        [DataContract]
        internal class InconsistenciesBody
        {
            [DataMember(Name = "documentName", EmitDefaultValue = false)] public string DocumentName { get; set; }
            [DataMember(Name = "unit")] public string Unit { get; set; }
            [DataMember(Name = "total")] public int Total { get; set; }
            [DataMember(Name = "note", EmitDefaultValue = false)] public string Note { get; set; }
            [DataMember(Name = "groups")] public InconsistencyGroupBody[] Groups { get; set; }
        }

        [DataContract]
        internal class InconsistencyGroupBody
        {
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "occurrences")] public OccurrenceBody[] Occurrences { get; set; }
        }

        [DataContract]
        internal class OccurrenceBody
        {
            [DataMember(Name = "index")] public int Index { get; set; }
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
        }


        // ── plumbing ─────────────────────────────────────────────────────

        private static string LangPair(EngineContext context)
        {
            if (context == null) return null;
            return (context.SourceLangCode ?? "?") + "-" + (context.TargetLangCode ?? "?");
        }

        private static int ParseInt(string s, int fallback)
        {
            return int.TryParse(s, out var v) && v >= 0 ? v : fallback;
        }

        private static T Read<T>(HttpListenerContext ctx) where T : class
        {
            try
            {
                using (var body = ctx.Request.InputStream)
                {
                    var serializer = new DataContractJsonSerializer(typeof(T));
                    return (T)serializer.ReadObject(body);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Json(object body)
        {
            using (var stream = new MemoryStream())
            {
                var serializer = new DataContractJsonSerializer(body.GetType());
                serializer.WriteObject(stream, body);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        private static void TryWrite(HttpListenerContext ctx, int status, string json)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch (Exception)
            {
                // Client went away mid-response; nothing to do.
            }
        }

        public void Dispose()
        {
            _stopping = true;
            try { _listener?.Stop(); } catch (Exception) { }
            try { File.Delete(HandshakePath); } catch (Exception) { }
        }

        // ── bodies ───────────────────────────────────────────────────────
        // DataContract types, because DataContractJsonSerializer is the JSON
        // this plugin gets without shipping a package (see "Dependencies: ship
        // nothing" in CLAUDE.md).

        [DataContract]
        internal class ErrorBody
        {
            [DataMember(Name = "error")] public string Error { get; set; }
        }

        [DataContract]
        internal class OkBody
        {
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            [DataMember(Name = "message", EmitDefaultValue = false)] public string Message { get; set; }
        }

        [DataContract]
        internal class SendBody
        {
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            [DataMember(Name = "token", EmitDefaultValue = false)] public string Token { get; set; }
            [DataMember(Name = "ended")] public bool Ended { get; set; }
        }

        [DataContract]
        internal class HelpBody
        {
            [DataMember(Name = "markdown")] public string Markdown { get; set; }
        }

        [DataContract]
        internal class ProjectBody
        {
            [DataMember(Name = "sourceLanguage", EmitDefaultValue = false)] public string SourceLanguage { get; set; }
            [DataMember(Name = "targetLanguage", EmitDefaultValue = false)] public string TargetLanguage { get; set; }
            [DataMember(Name = "langPair", EmitDefaultValue = false)] public string LangPair { get; set; }
            [DataMember(Name = "documents")] public ProjectDocumentBody[] Documents { get; set; }
            [DataMember(Name = "stagedTranslations")] public int StagedTranslations { get; set; }
            [DataMember(Name = "previewToolConnected")] public bool PreviewToolConnected { get; set; }
            [DataMember(Name = "activeTermbases", EmitDefaultValue = false)] public string[] ActiveTermbases { get; set; }
            [DataMember(Name = "liveDocuments", EmitDefaultValue = false)] public LiveDocumentBody[] LiveDocuments { get; set; }
            [DataMember(Name = "contentRoot", EmitDefaultValue = false)] public string ContentRoot { get; set; }
            [DataMember(Name = "teamFolder", EmitDefaultValue = false)] public string TeamFolder { get; set; }
            [DataMember(Name = "note", EmitDefaultValue = false)] public string Note { get; set; }
        }

        [DataContract]
        internal class LiveDocumentBody
        {
            [DataMember(Name = "documentGuid")] public string DocumentGuid { get; set; }
            [DataMember(Name = "documentName", EmitDefaultValue = false)] public string DocumentName { get; set; }
            [DataMember(Name = "langPair")] public string LangPair { get; set; }
            [DataMember(Name = "rows")] public int Rows { get; set; }
            [DataMember(Name = "importPath", EmitDefaultValue = false)] public string ImportPath { get; set; }

            /// <summary>The cursor is in this document: the one a tool uses when none is named.</summary>
            [DataMember(Name = "isActive", EmitDefaultValue = false)] public bool IsActive { get; set; }
        }

        [DataContract]
        internal class ProjectDocumentBody
        {
            [DataMember(Name = "key")] public string Key { get; set; }
            [DataMember(Name = "documentGuid", EmitDefaultValue = false)] public string DocumentGuid { get; set; }
            [DataMember(Name = "importPath", EmitDefaultValue = false)] public string ImportPath { get; set; }
            [DataMember(Name = "origin")] public string Origin { get; set; }
            [DataMember(Name = "projectName", EmitDefaultValue = false)] public string ProjectName { get; set; }
            [DataMember(Name = "documentName", EmitDefaultValue = false)] public string DocumentName { get; set; }
            [DataMember(Name = "client", EmitDefaultValue = false)] public string Client { get; set; }
            [DataMember(Name = "domain", EmitDefaultValue = false)] public string Domain { get; set; }
            [DataMember(Name = "subject", EmitDefaultValue = false)] public string Subject { get; set; }
            [DataMember(Name = "capturedSegments")] public int CapturedSegments { get; set; }
            [DataMember(Name = "confirmedPairs")] public int ConfirmedPairs { get; set; }
            [DataMember(Name = "lastSeenUtc")] public string LastSeenUtc { get; set; }
        }

        [DataContract]
        internal class SegmentsBody
        {
            [DataMember(Name = "documentKey", EmitDefaultValue = false)] public string DocumentKey { get; set; }
            [DataMember(Name = "documentName", EmitDefaultValue = false)] public string DocumentName { get; set; }
            [DataMember(Name = "total")] public int Total { get; set; }
            [DataMember(Name = "source", EmitDefaultValue = false)] public string Source { get; set; }
            [DataMember(Name = "segments")] public SegmentBody[] Segments { get; set; }
            [DataMember(Name = "note", EmitDefaultValue = false)] public string Note { get; set; }
        }

        [DataContract]
        internal class SegmentBody
        {
            [DataMember(Name = "index")] public int Index { get; set; }
            [DataMember(Name = "partId", EmitDefaultValue = false)] public string PartId { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target", EmitDefaultValue = false)] public string Target { get; set; }
            [DataMember(Name = "taggedSource", EmitDefaultValue = false)] public string TaggedSource { get; set; }
            [DataMember(Name = "staged", EmitDefaultValue = false)] public string Staged { get; set; }
            [DataMember(Name = "isActive", EmitDefaultValue = false)] public bool? IsActive { get; set; }

            /// <summary>
            /// The different tagged forms the row could have, when the same
            /// words occur in several rows and nothing tells which is this one.
            /// Given in place of <see cref="TaggedSource"/>, never beside it.
            /// </summary>
            [DataMember(Name = "taggedSourceCandidates", EmitDefaultValue = false)] public string[] TaggedSourceCandidates { get; set; }

            /// <summary>What the plugin last handed memoQ for the row, tags included. The translator may have changed it since.</summary>
            [DataMember(Name = "delivered", EmitDefaultValue = false)] public string Delivered { get; set; }

            /// <summary>What was done about a staged translation's tags when it was delivered to this row.</summary>
            [DataMember(Name = "tagNote", EmitDefaultValue = false)] public string TagNote { get; set; }

            /// <summary>The grid rows of a paragraph memoQ splits, once it has asked about them.</summary>
            [DataMember(Name = "sentences", EmitDefaultValue = false)] public SentenceBody[] Sentences { get; set; }

            /// <summary>
            /// memoQ's state for the row, in words: not started, pre-translated,
            /// partially edited, confirmed, proofread, machine translated,
            /// rejected. Absent when memoQ did not say, which is every row of a
            /// live-view document and every row captured through terminology
            /// lookups rather than translation requests.
            /// </summary>
            [DataMember(Name = "status", EmitDefaultValue = false)] public string Status { get; set; }
        }

        /// <summary>One grid row of a paragraph the live view delivers whole.</summary>
        [DataContract]
        internal class SentenceBody
        {
            /// <summary>1-based, within the paragraph: what stage_translations takes as 'sentence'.</summary>
            [DataMember(Name = "sentence")] public int Sentence { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "sourceStart")] public int SourceStart { get; set; }
            [DataMember(Name = "sourceLength")] public int SourceLength { get; set; }
            [DataMember(Name = "taggedSource", EmitDefaultValue = false)] public string TaggedSource { get; set; }
            [DataMember(Name = "taggedSourceCandidates", EmitDefaultValue = false)] public string[] TaggedSourceCandidates { get; set; }

            /// <summary>False for text memoQ has not asked about (filled from a TM, or not requested yet); absent otherwise.</summary>
            [DataMember(Name = "requested", EmitDefaultValue = false)] public bool? Requested { get; set; }
            [DataMember(Name = "staged", EmitDefaultValue = false)] public string Staged { get; set; }
            [DataMember(Name = "delivered", EmitDefaultValue = false)] public string Delivered { get; set; }
            [DataMember(Name = "tagNote", EmitDefaultValue = false)] public string TagNote { get; set; }
            [DataMember(Name = "status", EmitDefaultValue = false)] public string Status { get; set; }
        }

        [DataContract]
        internal class ConfirmedBody
        {
            [DataMember(Name = "documentKey", EmitDefaultValue = false)] public string DocumentKey { get; set; }
            [DataMember(Name = "pairs")] public PairBody[] Pairs { get; set; }
        }

        [DataContract]
        internal class PairBody
        {
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
        }

        [DataContract]
        internal class TermsBody
        {
            [DataMember(Name = "terms")] public TermBody[] Terms { get; set; }
        }

        [DataContract]
        internal class TermBody
        {
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
            [DataMember(Name = "forbidden")] public bool Forbidden { get; set; }
        }

        [DataContract]
        internal class AddTermRequest
        {
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
            // Nullable: the MCP server sends null for a value the caller left out,
            // and null into a plain bool fails the whole body.
            [DataMember(Name = "forbidden")] public bool? Forbidden { get; set; }
        }

        [DataContract]
        internal class StageRequest
        {
            [DataMember(Name = "pairs")] public StagePairBody[] Pairs { get; set; }
            [DataMember(Name = "label")] public string Label { get; set; }
        }

        [DataContract]
        internal class StagePairBody
        {
            /// <summary>
            /// Which row this is for, from get_segments. Optional.
            ///
            /// <para>When given, the plugin takes the source text from its own
            /// copy of that row and ignores <see cref="Source"/> entirely, so the
            /// caller never has to re-emit a string character for character. That
            /// is the whole point: a source retyped with one character wrong is
            /// accepted and then never matches anything, which on a production job
            /// left four rows untranslated behind a clean confirmation.</para>
            ///
            /// <para>It does NOT fix a paragraph memoQ splits into several grid
            /// rows. memoQ asks per sentence and a part is a paragraph, so a
            /// paragraph staged under one id still matches none of its sentences.
            /// Only staging each sentence does that.</para>
            /// </summary>
            [DataMember(Name = "partId")] public string PartId { get; set; }

            /// <summary>
            /// Which grid row of the paragraph, 1-based, as get_segments numbers
            /// its sentences. Only with <see cref="PartId"/>, and only for a
            /// paragraph memoQ splits: the pair is then staged for that row, in
            /// memoQ's own form of it.
            /// </summary>
            [DataMember(Name = "sentence", EmitDefaultValue = false)] public int? Sentence { get; set; }

            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
        }

        [DataContract]
        internal class StagedVerifyBody
        {
            [DataMember(Name = "rows")] public int Rows { get; set; }
            [DataMember(Name = "matches")] public int Matches { get; set; }
            [DataMember(Name = "differs")] public int Differs { get; set; }
            [DataMember(Name = "empty")] public int Empty { get; set; }
            [DataMember(Name = "notStaged")] public int NotStaged { get; set; }
            [DataMember(Name = "truncated")] public bool Truncated { get; set; }
            [DataMember(Name = "note")] public string Note { get; set; }
            [DataMember(Name = "documents")] public StagedVerifyDocumentBody[] Documents { get; set; }
            [DataMember(Name = "problems")] public StagedVerifyRowBody[] Problems { get; set; }

            /// <summary>Rows answered from a staged translation whose tags were not that row's own. Apart from the counts above, which compare words.</summary>
            [DataMember(Name = "tagIssues")] public int TagIssues { get; set; }
            [DataMember(Name = "tagProblems")] public StagedTagProblemBody[] TagProblems { get; set; }
        }

        [DataContract]
        internal class SendVerifyBody
        {
            [DataMember(Name = "connected")] public bool Connected { get; set; }
            [DataMember(Name = "problem", EmitDefaultValue = false)] public string Problem { get; set; }
            [DataMember(Name = "document", EmitDefaultValue = false)] public string Document { get; set; }
            [DataMember(Name = "staged")] public int Staged { get; set; }
            [DataMember(Name = "landed")] public int Landed { get; set; }
            [DataMember(Name = "truncated")] public bool Truncated { get; set; }
            [DataMember(Name = "quietMs")] public long QuietMs { get; set; }
            [DataMember(Name = "ms")] public long Ms { get; set; }
            [DataMember(Name = "rows")] public SendVerifyRowBody[] Rows { get; set; }
        }

        [DataContract]
        internal class GridBody
        {
            [DataMember(Name = "version")] public string Version { get; set; }
            [DataMember(Name = "unchanged")] public bool Unchanged { get; set; }
            [DataMember(Name = "connected")] public bool Connected { get; set; }
            [DataMember(Name = "busy", EmitDefaultValue = false)] public bool Busy { get; set; }
            [DataMember(Name = "document", EmitDefaultValue = false)] public string Document { get; set; }
            [DataMember(Name = "documentGuid", EmitDefaultValue = false)] public string DocumentGuid { get; set; }
            [DataMember(Name = "activeKey", EmitDefaultValue = false)] public string ActiveKey { get; set; }
            [DataMember(Name = "lastUpdate", EmitDefaultValue = false)] public string LastUpdate { get; set; }
            [DataMember(Name = "ms")] public long Ms { get; set; }
            /// <summary>The rows are memoQ's own, not the live view's paragraphs.</summary>
            [DataMember(Name = "exact")] public bool Exact { get; set; }
            [DataMember(Name = "rows", EmitDefaultValue = false)] public GridRowBody[] Rows { get; set; }
        }

        [DataContract]
        internal class GridRowBody
        {
            [DataMember(Name = "key")] public string Key { get; set; }
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "start")] public int SourceStart { get; set; }
            [DataMember(Name = "length")] public int SourceLength { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "inMemoQ")] public string InMemoQ { get; set; }
            [DataMember(Name = "shared", EmitDefaultValue = false)] public bool Shared { get; set; }
            [DataMember(Name = "staged")] public string Staged { get; set; }
            [DataMember(Name = "state")] public string State { get; set; }
            [DataMember(Name = "note", EmitDefaultValue = false)] public string Note { get; set; }
            [DataMember(Name = "joined", EmitDefaultValue = false)] public bool Joined { get; set; }
            [DataMember(Name = "number", EmitDefaultValue = false)] public int Number { get; set; }
            [DataMember(Name = "status", EmitDefaultValue = false)] public int Status { get; set; }
            [DataMember(Name = "matchRate", EmitDefaultValue = false)] public int MatchRate { get; set; }
            [DataMember(Name = "locked", EmitDefaultValue = false)] public bool Locked { get; set; }
        }

        [DataContract]
        internal class SendVerifyRowBody
        {
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "sentence", EmitDefaultValue = false)] public int? Sentence { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "reason")] public string Reason { get; set; }
            [DataMember(Name = "explanation")] public string Explanation { get; set; }
        }

        [DataContract]
        internal class StagedTagProblemBody
        {
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "sentence", EmitDefaultValue = false)] public int? Sentence { get; set; }
            [DataMember(Name = "documentName")] public string DocumentName { get; set; }
            [DataMember(Name = "taggedSource")] public string TaggedSource { get; set; }
            [DataMember(Name = "stagedTarget")] public string StagedTarget { get; set; }
            [DataMember(Name = "note")] public string Note { get; set; }
        }

        [DataContract]
        internal class StagedVerifyDocumentBody
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "documentKey")] public string DocumentKey { get; set; }
            [DataMember(Name = "rows")] public int Rows { get; set; }
            [DataMember(Name = "matches")] public int Matches { get; set; }
            [DataMember(Name = "differs")] public int Differs { get; set; }
            [DataMember(Name = "empty")] public int Empty { get; set; }
            [DataMember(Name = "notStaged")] public int NotStaged { get; set; }
        }

        [DataContract]
        internal class StagedVerifyRowBody
        {
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "documentName")] public string DocumentName { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "verdict")] public string Verdict { get; set; }
        }

        [DataContract]
        internal class StagedListBody
        {
            [DataMember(Name = "total")] public int Total { get; set; }
            [DataMember(Name = "matched")] public int Matched { get; set; }
            [DataMember(Name = "offset")] public int Offset { get; set; }
            [DataMember(Name = "returned")] public int Returned { get; set; }
            [DataMember(Name = "staged")] public StagedEntryBody[] Staged { get; set; }
        }

        [DataContract]
        internal class StagedEntryBody
        {
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "target")] public string Target { get; set; }
            [DataMember(Name = "label")] public string Label { get; set; }
            [DataMember(Name = "timesServed")] public int TimesServed { get; set; }
            [DataMember(Name = "stagedUtc")] public string StagedUtc { get; set; }
            [DataMember(Name = "partId", EmitDefaultValue = false)] public string PartId { get; set; }
            [DataMember(Name = "variants", EmitDefaultValue = false)] public int? Variants { get; set; }
            [DataMember(Name = "tagNote", EmitDefaultValue = false)] public string TagNote { get; set; }
        }

        [DataContract]
        internal class PromptListBody
        {
            [DataMember(Name = "prompts")] public PromptInfoBody[] Prompts { get; set; }
        }

        [DataContract]
        internal class PromptInfoBody
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "relativePath")] public string RelativePath { get; set; }
            [DataMember(Name = "category", EmitDefaultValue = false)] public string Category { get; set; }
            [DataMember(Name = "description", EmitDefaultValue = false)] public string Description { get; set; }
            [DataMember(Name = "app", EmitDefaultValue = false)] public string App { get; set; }
        }

        [DataContract]
        internal class PromptBody
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "relativePath")] public string RelativePath { get; set; }
            [DataMember(Name = "category", EmitDefaultValue = false)] public string Category { get; set; }
            [DataMember(Name = "description", EmitDefaultValue = false)] public string Description { get; set; }
            [DataMember(Name = "content")] public string Content { get; set; }
        }

        [DataContract]
        internal class SavePromptRequest
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "category")] public string Category { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "content")] public string Content { get; set; }

            /// <summary>
            /// Which product may run this prompt: "both", "memoq" or "trados".
            /// Optional; a prompt saved through this bridge that does not say
            /// defaults to memoQ, because that is what it was written against.
            /// </summary>
            [DataMember(Name = "app")] public string App { get; set; }
        }

        // Shown whenever the user asks what they can do, so it is the one piece
        // of text in the product that describes the whole feature set - and the
        // one most likely to go quietly out of date, because nothing breaks when
        // it does. It had been written before the live document link, the QA
        // checks and the termbases existed, so it still said the cursor could
        // not be moved and that terms went into a glossary that no longer
        // exists. An assistant reading both this and the tool list noticed the
        // contradiction and told the user the help was outdated, which is a
        // better outcome than being believed, but not one to rely on.
        //
        // If a tool is added or removed, this changes in the same commit.
        // tools/help-card-test.ps1 fails when it names something that is not a
        // tool, or misses a capability the tool list claims.
        private const string HelpCard = @"# Supervertaler for memoQ – what you can ask

**Reading the project** (after one Pre-translate pass the plugin has seen the whole document):
- *What is this project about?* – languages, client, domain, documents
- *Show me the segments* – source and, with the preview tool running, the current target text too
- *What has the translator confirmed so far?* – human-approved pairs, the best guide to this job's style and terminology

**Where the translator is** (needs the Supervertaler preview tool, which memoQ starts by itself once it is registered):
- *What segment am I on?* – the paragraph and the sentence within it that is selected
- *Take me to segment 42* – moves the cursor in memoQ, to a row or to one sentence of a paragraph

**Terminology:**
- *Look up a term* – searches the termbases this project reads
- *Add a term* – written to the project's termbase, so memoQ's terminology pane and every later translation request pick it up

**Checking a translation** (needs the preview tool, since it reads the target text):
- *Check the numbers / the tags / the non-breaking spaces / the terminology*
- *Find inconsistencies* – the same source translated two different ways

**Translating (the memoQ way):**
- *Translate these segments* – translations are **staged**, not written. They reach the grid when the user runs Pre-translate or lands on the segment: memoQ asks the plugin, and the plugin serves the staged text. Nothing changes in memoQ until the user acts.
- *What's staged?* / *Which of my translations actually landed?* / *Clear the staging area*

**Prompts and memory:**
- *List / read / save prompts* in the shared Supervertaler library. Draft a prompt for this job, save it, and the user selects it under Resources > Settings > MT > Supervertaler.
- *What do we know about this client?* – the SuperMemory banks: instructions, style preferences and past decisions.

**What this bridge cannot do:** type into the grid, confirm a segment, or read memoQ's own translation memories – memoQ gives plugins no API for any of that. The translator stays the hands.";
    }
}
