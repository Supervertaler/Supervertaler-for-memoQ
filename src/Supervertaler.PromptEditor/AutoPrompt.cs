using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using Supervertaler.MemoQ.Core;
using System.Threading.Tasks;
using System.Windows.Forms;
using Supervertaler.Core;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// The editor's view of the running memoQ plugin, over the same localhost
    /// bridge the MCP server uses.
    ///
    /// The editor is a separate process and knows nothing about the project on
    /// its own. Everything AutoPrompt needs — the captured document, confirmed
    /// pairs, glossary hits, and the API key — lives inside memoQ's process, so
    /// the drafting happens there and this class only asks for it.
    /// </summary>
    internal sealed class MemoQBridgeClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly string _base;

        private MemoQBridgeClient(string baseUrl, string token, TimeSpan timeout)
        {
            _http = new HttpClient { Timeout = timeout };
            _base = baseUrl;
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        public static string HandshakePath => Path.Combine(SupervertalerPaths.Root, "memoq", "runtime", "bridge.json");

        /// <summary>
        /// Connects to the live bridge, or returns null with a reason. A handshake
        /// whose process has exited is treated as absent: memoQ closed without
        /// tidying up, and the port in the file is nobody's.
        /// </summary>
        public static MemoQBridgeClient TryConnect(out string reason) => TryConnect(out reason, TimeSpan.FromMinutes(6));

        /// <summary>As <see cref="TryConnect(out string)"/>, with a time limit of one's own for each request.</summary>
        public static MemoQBridgeClient TryConnect(out string reason, TimeSpan timeout)
        {
            return TryReadHandshake(out var baseUrl, out var token, out reason)
                ? new MemoQBridgeClient(baseUrl, token, timeout)
                : null;
        }

        /// <summary>The review grid's rows, or only "unchanged" when they are still <paramref name="since"/>.</summary>
        public Grid.GridAnswer Grid(string since)
        {
            var response = _http.GetAsync(_base + "/v1/grid?since=" + Uri.EscapeDataString(since ?? "")).GetAwaiter().GetResult();
            var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if ((int)response.StatusCode == 404)
                throw new InvalidOperationException("the add-in in memoQ is older than this grid; install the same version in both");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(Deserialize<ErrorBody>(json)?.Error ?? ("HTTP " + (int)response.StatusCode));
            return Deserialize<Grid.GridAnswer>(json);
        }

        /// <summary>Moves memoQ's cursor to a row of the live view: its paragraph, and its place in the paragraph's source.</summary>
        public void GoTo(string partId, int sourceStart, int sourceLength)
        {
            var body = new StringContent(Serialize(new GoToBody { PartId = partId, SourceStart = sourceStart, SourceLength = sourceLength }),
                Encoding.UTF8, "application/json");
            var response = _http.PostAsync(_base + "/v1/goto", body).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                throw new InvalidOperationException(Deserialize<ErrorBody>(json)?.Error ?? ("HTTP " + (int)response.StatusCode));
            }
        }

        [DataContract]
        internal class GoToBody
        {
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "sourceStart")] public int SourceStart { get; set; }
            [DataMember(Name = "sourceLength")] public int SourceLength { get; set; }
        }

        /// <summary>
        /// The live bridge's address and token, or false with a reason. Shared by
        /// this client and Supervertaler Chat's context reader, which wants short
        /// timeouts of its own.
        /// </summary>
        public static bool TryReadHandshake(out string baseUrl, out string token, out string reason)
        {
            baseUrl = null;
            token = null;
            reason = null;
            try
            {
                if (!File.Exists(HandshakePath))
                {
                    reason = "memoQ is not running with the Supervertaler engine active. Open your project in memoQ "
                           + "and click into a segment (or run Pre-translate), then try again.";
                    return false;
                }

                var text = File.ReadAllText(HandshakePath);
                var port = Regex.Match(text, "\"port\"\\s*:\\s*(\\d+)").Groups[1].Value;
                var foundToken = Regex.Match(text, "\"token\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
                var pid = Regex.Match(text, "\"pid\"\\s*:\\s*(\\d+)").Groups[1].Value;

                if (!IsAlive(pid))
                {
                    reason = "memoQ appears to have closed. Start it, open your project and click into a segment.";
                    return false;
                }

                baseUrl = "http://127.0.0.1:" + port;
                token = foundToken;
                return true;
            }
            catch (Exception ex)
            {
                reason = "Could not read the bridge handshake: " + ex.Message;
                return false;
            }
        }

        private static bool IsAlive(string pid)
        {
            try { return int.TryParse(pid, out var id) && !Process.GetProcessById(id).HasExited; }
            catch (Exception) { return false; }
        }

        public async Task<ProjectInfo> GetProjectAsync()
        {
            var json = await _http.GetStringAsync(_base + "/v1/project").ConfigureAwait(false);
            return Deserialize<ProjectInfo>(json);
        }

        /// <summary>
        /// Tells the plugin a Send to memoQ is starting (step 1 of the review
        /// grid): until <see cref="EndSend"/>, or <paramref name="seconds"/>,
        /// rows with nothing staged get no result instead of an error. Returns
        /// the token EndSend needs. Called from Send to memoQ's own thread.
        /// </summary>
        public string BeginSend(int seconds)
        {
            var response = _http.PostAsync(_base + "/v1/send/begin?seconds=" + seconds, new StringContent(""))
                .GetAwaiter().GetResult();
            var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(Deserialize<ErrorBody>(json)?.Error ?? ("HTTP " + (int)response.StatusCode));
            var token = Deserialize<SendBody>(json)?.Token;
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("The memoQ plugin did not answer the start of the send. "
                                                    + "Is it a version before Send to memoQ? Update Supervertaler for memoQ.");
            return token;
        }

        public void EndSend(string token)
        {
            _http.PostAsync(_base + "/v1/send/end?token=" + Uri.EscapeDataString(token ?? ""), new StringContent(""))
                .GetAwaiter().GetResult().Dispose();
        }

        /// <summary>
        /// After a send: which staged translations are in memoQ, by the live
        /// link (see Send\SendVerification). Called off the UI thread.
        /// </summary>
        public Send.SendVerification.Answer VerifySend(string token)
        {
            var response = _http.GetAsync(_base + "/v1/send/verify?limit=500&token=" + Uri.EscapeDataString(token ?? ""))
                .GetAwaiter().GetResult();
            var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(Deserialize<ErrorBody>(json)?.Error ?? ("HTTP " + (int)response.StatusCode));
            return Deserialize<Send.SendVerification.Answer>(json);
        }

        [DataContract]
        internal class SendBody
        {
            [DataMember(Name = "token")] public string Token { get; set; }
            [DataMember(Name = "ended")] public bool Ended { get; set; }
        }

        public async Task<AutoPromptResult> DraftAsync(AutoPromptRequest request)
        {
            var body = new StringContent(Serialize(request), Encoding.UTF8, "application/json");
            var response = await _http.PostAsync(_base + "/v1/autoprompt", body).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var err = Deserialize<ErrorBody>(json);
                throw new InvalidOperationException(err?.Error ?? ("HTTP " + (int)response.StatusCode));
            }

            return Deserialize<AutoPromptResult>(json);
        }

        private static string Serialize<T>(T obj)
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(ms, obj);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static T Deserialize<T>(string json) where T : class
        {
            try
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
            }
            catch (Exception) { return null; }
        }

        public void Dispose() => _http.Dispose();

        [DataContract] internal class ErrorBody { [DataMember(Name = "error")] public string Error { get; set; } }

        [DataContract]
        internal class ProjectInfo
        {
            [DataMember(Name = "sourceLanguage")] public string SourceLanguage { get; set; }
            [DataMember(Name = "targetLanguage")] public string TargetLanguage { get; set; }
            [DataMember(Name = "documents")] public DocumentInfo[] Documents { get; set; }
            [DataMember(Name = "liveDocuments")] public LiveDocumentInfo[] LiveDocuments { get; set; }
            [DataMember(Name = "note")] public string Note { get; set; }
            /// <summary>Where memoQ's plugin takes memory banks and prompts from this session.</summary>
            [DataMember(Name = "contentRoot")] public string ContentRoot { get; set; }
            /// <summary>Translations staged and waiting for memoQ to ask for them.</summary>
            [DataMember(Name = "stagedTranslations")] public int StagedTranslations { get; set; }
        }

        /// <summary>A document the preview tool has reported - present whether or not MT plugins are enabled for the project.</summary>
        [DataContract]
        internal class LiveDocumentInfo
        {
            [DataMember(Name = "documentGuid")] public string DocumentGuid { get; set; }
            [DataMember(Name = "documentName")] public string DocumentName { get; set; }
            [DataMember(Name = "langPair")] public string LangPair { get; set; }
            [DataMember(Name = "rows")] public int Rows { get; set; }
            [DataMember(Name = "importPath")] public string ImportPath { get; set; }
        }

        [DataContract]
        internal class DocumentInfo
        {
            [DataMember(Name = "key")] public string Key { get; set; }
            [DataMember(Name = "documentGuid")] public string DocumentGuid { get; set; }
            [DataMember(Name = "importPath")] public string ImportPath { get; set; }
            [DataMember(Name = "origin")] public string Origin { get; set; }
            [DataMember(Name = "projectName")] public string ProjectName { get; set; }
            [DataMember(Name = "documentName")] public string DocumentName { get; set; }
            [DataMember(Name = "client")] public string Client { get; set; }

            public bool IsVisitedBucket => Key != null && Key.StartsWith("visited_", StringComparison.Ordinal);

            /// <summary>Synthesised from the live document link rather than captured. Not sent over the wire.</summary>
            public bool IsLive;

            /// <summary>Several documents drafted from together, rather than a single file. Not sent over the wire.</summary>
            public bool IsSet;
            [DataMember(Name = "domain")] public string Domain { get; set; }
            [DataMember(Name = "subject")] public string Subject { get; set; }
            [DataMember(Name = "capturedSegments")] public int CapturedSegments { get; set; }
            [DataMember(Name = "confirmedPairs")] public int ConfirmedPairs { get; set; }
        }

        /// <summary>Have the plugin take the project from the document memoQ is showing. Key: whether it could; Value: what it says.</summary>
        public async Task<KeyValuePair<bool, string>> SyncProjectAsync()
        {
            var body = new StringContent("{}", Encoding.UTF8, "application/json");
            var response = await _http.PostAsync(_base + "/v1/project/sync", body).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var err = Deserialize<ErrorBody>(json);
                throw new InvalidOperationException(err?.Error ?? ("HTTP " + (int)response.StatusCode));
            }
            var ok = Regex.IsMatch(json, "\"ok\"\\s*:\\s*true");
            var m = Regex.Match(json, "\"message\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return new KeyValuePair<bool, string>(ok, m.Success ? Regex.Unescape(m.Groups[1].Value) : "");
        }

        private static string JsonString(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        public async Task<ClassifyResult> ClassifyAsync(string documentKey)
        {
            var body = new StringContent(Serialize(new AutoPromptRequest { Document = documentKey }), Encoding.UTF8, "application/json");
            var response = await _http.PostAsync(_base + "/v1/autoprompt/classify", body).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var err = Deserialize<ErrorBody>(json);
                throw new InvalidOperationException(err?.Error ?? ("HTTP " + (int)response.StatusCode));
            }
            return Deserialize<ClassifyResult>(json);
        }

        /// <summary>
        /// What the plugin is about to send, without sending it. Free: the plugin
        /// assembles the same context the draft would use and hands back the text.
        /// </summary>
        public async Task<AutoPromptPreviewResult> PreviewAsync(AutoPromptRequest request)
        {
            var body = new StringContent(Serialize(request), Encoding.UTF8, "application/json");
            var response = await _http.PostAsync(_base + "/v1/autoprompt/preview", body).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var err = Deserialize<ErrorBody>(json);
                throw new InvalidOperationException(err?.Error ?? ("HTTP " + (int)response.StatusCode));
            }
            return Deserialize<AutoPromptPreviewResult>(json);
        }

        [DataContract]
        internal class AutoPromptPreviewResult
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

        [DataContract]
        internal class AutoPromptRequest
        {
            [DataMember(Name = "document")] public string Document { get; set; }
            [DataMember(Name = "hint")] public string Hint { get; set; }
            [DataMember(Name = "domain")] public string Domain { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "includeTerms")] public bool IncludeTerms { get; set; }
            [DataMember(Name = "includeConfirmed")] public bool IncludeConfirmed { get; set; }
        }

        [DataContract]
        internal class ClassifyResult
        {
            [DataMember(Name = "domain")] public string Domain { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "keywordDomain")] public string KeywordDomain { get; set; }
            [DataMember(Name = "domains")] public string[] Domains { get; set; }
            [DataMember(Name = "segmentCount")] public int SegmentCount { get; set; }
            [DataMember(Name = "wordCount")] public int WordCount { get; set; }
            [DataMember(Name = "origin")] public string Origin { get; set; }
            [DataMember(Name = "unit")] public string Unit { get; set; }
        }

        /// <summary>
        /// "170 paragraphs" or "9 segments" - the count with the unit the bridge
        /// said it was counting. Saying "segments" for paragraphs under-reported a
        /// 370-segment document by half in the one place a job's size is judged
        /// before money is spent on a draft.
        /// </summary>
        internal static string Counted(int count, string unit)
        {
            unit = (unit ?? "").Trim();
            if (unit.Length == 0) unit = "segments";
            if (count == 1 && unit.EndsWith("s")) unit = unit.Substring(0, unit.Length - 1);
            return count.ToString("N0") + " " + unit;
        }

        [DataContract]
        internal class AutoPromptResult
        {
            [DataMember(Name = "content")] public string Content { get; set; }
            [DataMember(Name = "suggestedName")] public string SuggestedName { get; set; }
            [DataMember(Name = "domain")] public string Domain { get; set; }
            [DataMember(Name = "summary")] public string Summary { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "termCount")] public int TermCount { get; set; }
            [DataMember(Name = "confirmedPairCount")] public int ConfirmedPairCount { get; set; }
            [DataMember(Name = "sourceLang")] public string SourceLang { get; set; }
            [DataMember(Name = "targetLang")] public string TargetLang { get; set; }
        }
    }

    /// <summary>
    /// "Draft a prompt for this project": pick the captured document, see what
    /// the AI thinks it is and correct it if needed, add a briefing, generate.
    /// The result opens in the editor as a saved prompt for review — the same
    /// place every other prompt is edited.
    ///
    /// Two model calls, same as the Trados plugin: a short classification the
    /// moment a document is chosen, so the user confirms the domain before the
    /// long generation call is paid for.
    /// </summary>
    internal sealed class AutoPromptDialog : Form
    {
        private readonly MemoQBridgeClient _bridge;
        private readonly ComboBox _document = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Label _documentInfo = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly ComboBox _domain = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown };
        private readonly Label _detected = new Label { AutoSize = false, ForeColor = SystemColors.GrayText, Height = 34 };
        private readonly TextBox _hint = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true };
        private readonly CheckBox _terms = new CheckBox { Text = "Include termbase hits from the document", Checked = true, AutoSize = true };
        private readonly CheckBox _confirmed = new CheckBox { Text = "Include segments already confirmed in memoQ", Checked = true, AutoSize = true };

        // Whether each option has anything to offer at all, as opposed to being
        // switched off because a draft is running. Without the distinction the
        // busy-state restore would re-enable a checkbox that can do nothing.
        private bool _termsPossible = true;
        private bool _confirmedPossible = true;
        private readonly Button _preview = new Button { Text = "Preview context…", Width = 130, Height = 28, Enabled = false };
        private readonly Button _generate = new Button { Text = "Generate", Width = 110, Height = 28, Enabled = false };
        private readonly Button _cancel = new Button { Text = "Cancel", Width = 90, Height = 28, DialogResult = DialogResult.Cancel };
        private readonly Label _status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };

        private MemoQBridgeClient.DocumentInfo[] _documents = new MemoQBridgeClient.DocumentInfo[0];
        private string _detectedDescription = "";
        private int _classifyRun;

        public MemoQBridgeClient.AutoPromptResult Result { get; private set; }

        public AutoPromptDialog(MemoQBridgeClient bridge)
        {
            // The shell's own dialog font, before anything else is built: every
            // control created below inherits it. See Ui.Default.
            Font = Ui.Default;
            _bridge = bridge;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "AutoPrompt – draft a prompt for this memoQ project";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            AppIcon.Apply(this);
            ClientSize = new Size(600, 480);

            var y = 14;
            Controls.Add(new Label { Text = "Document", Left = 14, Top = y + 4, AutoSize = true });
            _document.Left = 120; _document.Top = y; _document.Width = 466;
            Controls.Add(_document);
            y += 30;
            _documentInfo.Left = 120; _documentInfo.Top = y;
            Controls.Add(_documentInfo);
            y += 30;

            Controls.Add(new Label { Text = "Domain", Left = 14, Top = y + 4, AutoSize = true });
            _domain.Left = 120; _domain.Top = y; _domain.Width = 466;
            Controls.Add(_domain);
            y += 30;
            _detected.Left = 120; _detected.Top = y; _detected.Width = 466;
            Controls.Add(_detected);
            y += 40;

            Controls.Add(new Label
            {
                Text = "Anything the AI should know? (client, audience, style, what to avoid)",
                Left = 14, Top = y, AutoSize = true
            });
            y += 22;
            _hint.Left = 14; _hint.Top = y; _hint.Width = 572; _hint.Height = 96;
            Controls.Add(_hint);
            y += 106;

            _terms.Left = 14; _terms.Top = y; Controls.Add(_terms); y += 24;
            _confirmed.Left = 14; _confirmed.Top = y; Controls.Add(_confirmed); y += 34;

            ShowWhatTheGlossaryCanOffer();

            _status.Left = 14; _status.Top = y + 36; Controls.Add(_status);
            _cancel.Left = 586 - 90; _cancel.Top = y; Controls.Add(_cancel);
            _generate.Left = _cancel.Left - 110 - 8; _generate.Top = y; Controls.Add(_generate);
            _preview.Left = _generate.Left - 130 - 8; _preview.Top = y; Controls.Add(_preview);

            AcceptButton = _generate;
            CancelButton = _cancel;

            _document.SelectedIndexChanged += async (s, e) => await OnDocumentChangedAsync();
            _generate.Click += async (s, e) => await GenerateAsync();
            _preview.Click += async (s, e) => await ShowContextAsync();
            Shown += async (s, e) => await LoadDocumentsAsync();
        }

        private async Task LoadDocumentsAsync()
        {
            _status.Text = "Reading the project\u2026";
            try
            {
                var project = await _bridge.GetProjectAsync();

                // Real documents first (most recently active first, as the
                // bridge orders them); the "rows you have visited" bucket last.
                // That bucket is one bag per language pair fed by the
                // terminology plugin, useful when a document was pre-translated
                // with another engine, but never the natural default.
                // Captured documents, plus any the live document link is
                // reporting that nothing has captured. On a project whose MT
                // plugins the project manager has switched off, the plugin is
                // never called and so captures nothing - the live link is then
                // the only source of the document, and without this the list was
                // empty on exactly the projects that most need a prompt written
                // for them.
                var captured = (project?.Documents ?? new MemoQBridgeClient.DocumentInfo[0]).ToList();
                var known = new HashSet<string>(
                    captured.Select(d => d.DocumentGuid).Where(g => !string.IsNullOrWhiteSpace(g)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var l in project?.LiveDocuments ?? new MemoQBridgeClient.LiveDocumentInfo[0])
                {
                    if (string.IsNullOrWhiteSpace(l.DocumentGuid) || !known.Add(l.DocumentGuid)) continue;
                    captured.Add(new MemoQBridgeClient.DocumentInfo
                    {
                        Key = l.DocumentGuid,
                        DocumentGuid = l.DocumentGuid,
                        DocumentName = l.DocumentName,
                        ImportPath = l.ImportPath,
                        CapturedSegments = l.Rows,
                        IsLive = true,
                    });
                }

                // Everything memoQ is showing, as one body of text. A memoQ VIEW
                // merges several files into one editor tab, and memoQ reports it
                // as separate documents with nothing saying they belong together -
                // measured on a real three-file view: 82, 10 and 27 paragraphs,
                // three document ids, three import paths, three view guids. So the
                // set is named here rather than detected, and the entry says
                // plainly what it covers: the documents listed beneath it. Without
                // it, a prompt for such a tab is drafted from one file of the
                // three, and the two small ones are far too thin on their own.
                var open = (project?.LiveDocuments ?? new MemoQBridgeClient.LiveDocumentInfo[0])
                    .Where(l => !string.IsNullOrWhiteSpace(l.DocumentGuid))
                    .ToList();

                if (open.Count > 1)
                {
                    captured.Insert(0, new MemoQBridgeClient.DocumentInfo
                    {
                        Key = "docs:" + string.Join(",", open.Select(l => l.DocumentGuid)),
                        DocumentName = "All " + open.Count + " documents memoQ is showing",
                        CapturedSegments = open.Sum(l => l.Rows),
                        IsLive = true,
                        IsSet = true,
                    });
                }

                _documents = captured
                    .OrderBy(d => d.IsSet ? 0 : 1)
                    .ThenBy(d => d.IsVisitedBucket ? 1 : 0)
                    .ToArray();

                _document.Items.Clear();
                foreach (var d in _documents)
                {
                    string label;
                    if (d.IsSet)
                        label = d.DocumentName;
                    else if (d.IsVisitedBucket)
                        label = "Rows you have visited in the editor (any MT engine)";
                    else if (!string.IsNullOrWhiteSpace(d.DocumentName))
                    {
                        // A document named after its project reads twice over;
                        // show the project only when it adds something.
                        var stem = Path.GetFileNameWithoutExtension(d.DocumentName);
                        var showProject = !string.IsNullOrWhiteSpace(d.ProjectName)
                            && !string.Equals(stem, d.ProjectName, StringComparison.OrdinalIgnoreCase);
                        label = d.DocumentName + (showProject ? "  \u2013  " + d.ProjectName : "");
                    }
                    else if (!string.IsNullOrWhiteSpace(d.Client))
                        label = d.Client + (string.IsNullOrWhiteSpace(d.Subject) ? "" : " / " + d.Subject);
                    else
                        label = (d.Subject ?? d.Domain ?? "Document") + "  (name unknown)";

                    // A live document is measured in paragraphs, not segments -
                    // a preview part is a paragraph - and saying so keeps the
                    // count honest against memoQ's row numbers.
                    var unit = d.IsLive ? "paragraph" : "segment";
                    _document.Items.Add(label + "   (" + d.CapturedSegments + " " + unit
                        + (d.CapturedSegments == 1 ? "" : "s") + (d.IsLive ? ", from the live document" : "") + ")");
                }

                if (_documents.Length == 0)
                {
                    _status.Text = project?.Note ?? "Nothing captured yet.";
                }
                else
                {
                    _status.Text = (project.SourceLanguage ?? "?") + " \u2192 " + (project.TargetLanguage ?? "?");
                    _document.SelectedIndex = 0;   // triggers classification
                }
            }
            catch (Exception ex)
            {
                _status.Text = "Could not read the project: " + ex.Message;
            }
        }

        /// <summary>
        /// Greys out the glossary option when there is no glossary to draw on.
        ///
        /// <para>An enabled checkbox is a claim that ticking it changes
        /// something. With no active glossary it changes nothing, and the tick
        /// left over from last time reads as "the glossary went in" - which is
        /// exactly the wrong thing to believe about a prompt you are about to
        /// rely on. The reason goes in the caption rather than a tooltip: a
        /// disabled control with no explanation is its own small mystery.</para>
        /// </summary>
        private void ShowWhatTheGlossaryCanOffer()
        {
            // Hits come from the termbases ticked AI for the project: those are
            // the ones whose terms may be sent to a model, and drafting a prompt
            // sends them.
            var project = TermbaseSelection.CurrentProject;
            var have = project != Guid.Empty && TermbaseSelection.AiFor(project).Count > 0;

            _termsPossible = have;
            _terms.Enabled = have;
            if (!have) _terms.Checked = false;

            _terms.Text = have
                ? "Include termbase hits from the document"
                : "Include termbase hits from the document \u2013 no termbase is ticked AI for this project";
        }

        private void ShowWhatTheDocumentCanOffer(int confirmedPairs)
        {
            _confirmedPossible = confirmedPairs > 0;
            _confirmed.Enabled = _confirmedPossible;
            if (!_confirmedPossible) _confirmed.Checked = false;

            _confirmed.Text = _confirmedPossible
                ? "Include segments already confirmed in memoQ"
                : "Include segments already confirmed in memoQ \u2013 none confirmed yet";
        }

        private async Task OnDocumentChangedAsync()
        {
            var i = _document.SelectedIndex;
            if (i < 0 || i >= _documents.Length) { _documentInfo.Text = ""; return; }
            var d = _documents[i];

            // Per document, so switching documents in the dropdown re-answers it.
            ShowWhatTheDocumentCanOffer(d.ConfirmedPairs);

            // Provisional. The real figure arrives with the classification
            // below, because the plugin prefers the live document when the preview
            // tool has it \u2013 and it usually does, which is why this line once
            // read "1 segment captured" for a draft made from 374 paragraphs.
            _documentInfo.Text = d.ConfirmedPairs + " confirmed \u00b7 reading the document\u2026";

            // Classify. A stale answer arriving after the user switched documents
            // must not overwrite the newer one, hence the run counter.
            var run = ++_classifyRun;
            _generate.Enabled = false; _preview.Enabled = false;
            _domain.Items.Clear(); _domain.Text = "";
            _detected.Text = "Working out what kind of document this is\u2026";
            _detectedDescription = "";

            try
            {
                var c = await _bridge.ClassifyAsync(d.Key);
                if (run != _classifyRun) return;

                _domain.Items.Clear();
                foreach (var name in c.Domains ?? new string[0]) _domain.Items.Add(name);
                _domain.Text = c.Domain ?? c.KeywordDomain ?? "";
                _detectedDescription = c.Description ?? "";

                _documentInfo.Text = MemoQBridgeClient.Counted(c.SegmentCount, c.Unit)
                    + (string.IsNullOrWhiteSpace(c.Origin) ? "" : " from " + c.Origin)
                    + ", " + c.WordCount.ToString("N0") + " words \u00b7 "
                    + d.ConfirmedPairs + " confirmed"
                    + (string.IsNullOrWhiteSpace(d.Domain) ? "" : " \u00b7 memoQ domain: " + d.Domain)
                    + (c.SegmentCount < 5
                        ? "   \u26a0 very little text \u2013 open the document in memoQ, or pre-translate"
                        : "");

                _detected.Text = "Detected: " + (c.Domain ?? c.KeywordDomain ?? "?")
                    + (string.IsNullOrWhiteSpace(c.Description) ? "" : " \u2013 " + c.Description)
                    + ". Change it above if that is wrong.";
                _generate.Enabled = true; _preview.Enabled = true;
            }
            catch (Exception ex)
            {
                if (run != _classifyRun) return;
                _documentInfo.Text = d.ConfirmedPairs + " confirmed";
                _detected.Text = "Could not classify (" + ex.Message + "). Type a domain, or leave blank.";
                _generate.Enabled = true; _preview.Enabled = true;
            }
        }

        /// <summary>
        /// The exact instructions the drafting call will carry, in a window you can
        /// read and copy. Nothing is sent, and the briefing box stays editable, so
        /// the natural loop is: look, add what is missing, look again, generate.
        /// </summary>
        private async Task ShowContextAsync()
        {
            var i = _document.SelectedIndex;
            if (i < 0 || i >= _documents.Length) return;

            _preview.Enabled = false;
            _status.Text = "Assembling the context…";
            UseWaitCursor = true;

            try
            {
                var assembled = await _bridge.PreviewAsync(new MemoQBridgeClient.AutoPromptRequest
                {
                    Document = _documents[i].Key,
                    Domain = _domain.Text.Trim(),
                    Description = _detectedDescription,
                    Hint = _hint.Text.Trim(),
                    IncludeTerms = _terms.Checked,
                    IncludeConfirmed = _confirmed.Checked
                });

                UseWaitCursor = false;
                _status.Text = "";

                using (var viewer = new ContextPreviewForm(assembled))
                    viewer.ShowDialog(this);
            }
            catch (Exception ex)
            {
                UseWaitCursor = false;
                _status.Text = "";
                MessageBox.Show(this, ex.Message, "AutoPrompt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _preview.Enabled = true;
            }
        }

        private async Task GenerateAsync()
        {
            var i = _document.SelectedIndex;
            if (i < 0 || i >= _documents.Length) return;

            _generate.Enabled = false; _preview.Enabled = false; _cancel.Enabled = false;
            _document.Enabled = false; _domain.Enabled = false; _hint.Enabled = false;
            _terms.Enabled = false; _confirmed.Enabled = false;
            _status.Text = "Drafting\u2026 this takes a minute or two.";
            UseWaitCursor = true;

            try
            {
                Result = await _bridge.DraftAsync(new MemoQBridgeClient.AutoPromptRequest
                {
                    Document = _documents[i].Key,
                    Domain = _domain.Text.Trim(),
                    Description = _detectedDescription,
                    Hint = _hint.Text.Trim(),
                    IncludeTerms = _terms.Checked,
                    IncludeConfirmed = _confirmed.Checked
                });

                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                UseWaitCursor = false;
                _status.Text = "";
                MessageBox.Show(this, ex.Message, "AutoPrompt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _generate.Enabled = true; _preview.Enabled = true; _cancel.Enabled = true;
                _document.Enabled = true; _domain.Enabled = true; _hint.Enabled = true;

                // Back to what each can actually offer, not blindly to enabled.
                _terms.Enabled = _termsPossible; _confirmed.Enabled = _confirmedPossible;
            }
        }
    }

    /// <summary>
    /// A read-only look at the drafting instructions. Resizable and monospaced
    /// because what is being read is several hundred lines of prompt with a
    /// glossary table in it, and selectable because the usual next step after
    /// spotting something wrong is to paste a piece of it somewhere.
    /// </summary>
    internal sealed class ContextPreviewForm : Form
    {
        public ContextPreviewForm(MemoQBridgeClient.AutoPromptPreviewResult p)
        {
            // The shell's own dialog font, before anything else is built: every
            // control created below inherits it. See Ui.Default.
            Font = Ui.Default;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "What AutoPrompt will send";
            StartPosition = FormStartPosition.CenterParent;
            AppIcon.Apply(this);
            ClientSize = new Size(820, 620);
            MinimumSize = new Size(520, 400);
            MinimizeBox = false; ShowInTaskbar = false;

            var summary = new Label
            {
                Dock = DockStyle.Top,
                Height = 42,
                Padding = new Padding(10, 8, 10, 0),
                ForeColor = SystemColors.GrayText,
                Text = MemoQBridgeClient.Counted(p.SegmentCount, p.Unit)
                     + (string.IsNullOrWhiteSpace(p.Origin) ? "" : " from " + p.Origin)
                     + (string.IsNullOrWhiteSpace(p.DocumentName) ? "" : " (" + p.DocumentName + ")")
                     + "  \u00b7  " + p.TermCount + " glossary term" + (p.TermCount == 1 ? "" : "s")
                     + "  \u00b7  " + p.ConfirmedPairCount + " confirmed pair"
                     + (p.ConfirmedPairCount == 1 ? "" : "s")
                     + Environment.NewLine
                     + "Going to " + (p.Provider ?? "?") + " " + (p.Model ?? "?")
                     + ". Nothing has been sent \u2013 close this and press Generate to send it."
            };

            var text = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9F),
                BackColor = SystemColors.Window,
                Text = Displayable(p.MetaPrompt)
            };

            var close = new Button { Text = "Close", Width = 90, Height = 28, DialogResult = DialogResult.OK };
            var bar = new Panel { Dock = DockStyle.Bottom, Height = 44 };
            bar.Controls.Add(close);
            bar.Resize += (s, e) => { close.Left = bar.ClientSize.Width - close.Width - 10; close.Top = 8; };

            Controls.Add(text);
            Controls.Add(bar);
            Controls.Add(summary);

            AcceptButton = close;
            CancelButton = close;
            Shown += (s, e) => { text.Select(0, 0); close.Focus(); };
        }

        /// <summary>
        /// How much of a Win32 edit control is worth filling.
        ///
        /// The meta-prompt embeds the whole document, so its size is the
        /// document's size: about 32 KB for the 374-paragraph patent this was
        /// built against, but a book-length job would be megabytes and a
        /// multiline TextBox holding that is a several-second freeze on every
        /// scroll. The cap is on the display only – the full text still goes to
        /// the model, and the note says so rather than letting a truncated read
        /// pass for the whole thing.
        /// </summary>
        private const int DisplayLimit = 400 * 1024;

        private static string Displayable(string metaPrompt)
        {
            // The wire carries bare newlines; a TextBox renders those as one long
            // line, so normalise without doubling what is already CRLF.
            var text = (metaPrompt ?? "").Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
            if (text.Length <= DisplayLimit) return text;

            var hidden = text.Length - DisplayLimit;
            return text.Substring(0, DisplayLimit)
                 + Environment.NewLine + Environment.NewLine
                 + "[ " + hidden.ToString("N0") + " more characters are not shown here. "
                 + "All of them are sent. ]";
        }
    }
}
