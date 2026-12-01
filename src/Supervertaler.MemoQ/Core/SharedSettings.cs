using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// The settings that do not belong to memoQ's per-plugin storage, kept in a
    /// file the plugin and the prompt editor both read and write.
    ///
    /// It began as the handful the two directors had to agree on. The two SDKs
    /// persist settings quite differently: an MT plugin round-trips a
    /// <c>PluginSettings</c> blob through memoQ, scoped to an *MT settings
    /// resource*; a TB plugin gets no such thing, only <c>ShowOptionsForm</c> and
    /// the expectation that it persists its own state. A setting they share, like
    /// the glossary path, has nowhere to live in either scheme.
    ///
    /// It has since become the home for settings that are not properties of a
    /// project at all, and for settings the user should be able to reach without
    /// opening memoQ. Reaching the MT plugin's dialog costs six clicks through
    /// Project home; the prompt editor is a program you can pin to the taskbar.
    ///
    /// Every accessor comes in an <c>...Or(fallback)</c> form that answers with
    /// the value in the settings resource until this file has ever carried the
    /// key. That is the whole migration story: nothing is copied, no flag records
    /// whether a move has happened, and an install that never opens either dialog
    /// keeps behaving exactly as it did.
    ///
    /// A file at
    /// <c>C:\Users\&lt;you&gt;\AppData\Local\Supervertaler.memoQ\shared.txt</c>,
    /// deliberately not JSON: a file the user can open in Notepad and fix is a
    /// feature for a plugin whose failure mode is otherwise invisible. Values are
    /// single-line by construction. The one multi-line setting, the inline
    /// instructions, gets its own file rather than an escaping scheme.
    /// </summary>
    internal static class SharedSettings
    {
        private static readonly object _lock = new object();

        private const string MemoryBankKey = "membank";
        private const string MemoryBankProjectKey = "membank.project";
        private const string MemoryBankProjectNameKey = "membank.projectname";
        private const string MemoryBankSessionKey = "membank.session";
        private const string BridgeModeKey = "bridgemode";
        private const string ProviderKey = "provider";
        private const string ModelKey = "model";
        private const string EndpointKey = "endpoint";
        private const string ParallelKey = "parallel";
        private const string LocalParallelKey = "parallel.local";
        private const string BatchSizeKey = "batchsize";
        private const string TerminologyContextKey = "useterminology";
        private const string DocumentContextKey = "usedocumentcontext";
        private const string WholeDocumentKey = "documentcontext.whole";
        private const string SendMemoryBankKey = "sendmemorybank";
        private const string KeepRepetitionsKey = "keeprepetitions";
        private const string BankExtractKey = "bankextract";
        private const string LiveLinkStartedKey = "livelinkstarted";
        private const string ShowAllModelsKey = "showallmodels";
        private const string ChatTextSizeKey = "chat.textsize";
        private const string ChatContextKey = "chat.context";
        private const string StructureContextKey = "structurecontext";
        private const string QuickTermHotkeyKey = "quicktermhotkey";
        private const string UsageStatsKey = "usagestats";
        private const string UsageStatsIdKey = "usagestats.id";
        private const string UsageStatsAskedKey = "usagestats.asked";
        private const string UpdateSkippedKey = "updateskip";
        private const string PromptPathKey = "promptpath";
        private const string ApiKeyKey = "apikey";
        private const string SourceLangKey = "langsource";
        private const string TargetLangKey = "langtarget";
        private const string MemoQApiKeyKey = "apikey.memoq";

        /// <summary>
        /// Where failures are reported. The plugin points this at its log; the
        /// prompt editor compiles this same file and has no plugin log, so it
        /// leaves it silent. The alternative was a second implementation of the
        /// file format in the editor, and two readers of one file that can drift
        /// apart is exactly what this class exists to prevent.
        /// </summary>
        internal static Action<string, Exception> ErrorSink = (message, ex) => { };

        /// <summary>
        /// Set by the test harnesses and by the build's smoke test. A harness
        /// builds an engine from a bare defaults object, and two things follow
        /// that must not: seeding writes those defaults into the user's settings
        /// and, because seeding only fills gaps, memoQ then never seeds the real
        /// ones; and key resolution finds the user's real key, so a test that
        /// expects "no key configured" instead makes a billable call. Both have
        /// happened. One variable turns both off.
        /// </summary>
        internal static bool InHarness =>
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SUPERVERTALER_HARNESS"));

        internal static void ReportError(string message, Exception ex) => Report(message, ex);

        private static void Report(string message, Exception ex)
        {
            var sink = ErrorSink;
            if (sink == null) return;
            try { sink(message, ex); } catch { }
        }

        /// <summary>
        /// A test points this somewhere disposable, before anything reads the file.
        /// Nothing in the product sets it: the key tests write legacy keys into this
        /// file, and the one copy they must never touch is the user's.
        /// </summary>
        internal static string DirectoryOverride { get; set; }

        internal static string Directory
        {
            get
            {
                var dir = !string.IsNullOrEmpty(DirectoryOverride)
                    ? DirectoryOverride
                    : System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Supervertaler.memoQ");
                System.IO.Directory.CreateDirectory(dir);
                return dir;
            }
        }

        internal static string Path => System.IO.Path.Combine(Directory, "shared.txt");

        /// <summary>The file's write time as ticks (0 when absent): what a watcher compares, without parsing anything.</summary>
        public static long FileStamp
        {
            get { try { var p = Path; return File.Exists(p) ? File.GetLastWriteTimeUtc(p).Ticks : 0; } catch { return 0; } }
        }

        /// <summary>
        /// The inline instructions, in their own file because they are the one
        /// setting that spans lines and a line-based store has no honest way to
        /// hold them.
        /// </summary>
        internal static string InstructionsPath => System.IO.Path.Combine(Directory, "instructions.txt");

        // ── typed settings ───────────────────────────────────────────────

        /// <summary>
        /// The memory bank this translator has chosen, as a folder name under
        /// the shared memory-banks root. Empty by default and stays empty until
        /// something sets it.
        ///
        /// Empty means "none", never "whichever was used last". A bank carries
        /// one client's terminology and standing instructions, so inheriting the
        /// previous job's bank supplies confident, wrong answers that read
        /// exactly like right ones. Nothing here guesses a bank from the project
        /// name for the same reason.
        /// </summary>
        public static string MemoryBank
        {
            get => Read(MemoryBankKey);
            set => Write(MemoryBankKey, value);
        }

        /// <summary>
        /// The GUID of the memoQ project the engine last did work in, as
        /// <c>MTRequestMetadata.ProjectGuid</c> spells it.
        ///
        /// <para>Written by the engine and read by the two settings dialogs,
        /// which is the whole reason it exists: memoQ opens them from the MT
        /// settings resource, with no project attached, so a bank chosen there
        /// would have nothing to be recorded against. The engine is the only
        /// part of the plugin memoQ tells about projects at all.</para>
        ///
        /// <para>Stale by nature — it names the last project translated in, not
        /// the one on screen. That is the right trade for its one job: a user
        /// opening this dialog has almost always just been translating.</para>
        /// </summary>
        public static string MemoryBankProject
        {
            get => Read(MemoryBankProjectKey);
            set => Write(MemoryBankProjectKey, value);
        }

        /// <summary>
        /// That project's name, for the two dialogs to show.
        ///
        /// <para>A label and never a key - the GUID above is the key. It is
        /// stored rather than derived because deriving it needs memoQ's folder
        /// layout and a document id, and the dialogs have neither; the
        /// alternative is showing the user a GUID, which identifies nothing.
        /// Blank when memoQ's layout did not yield a name, which the dialogs
        /// handle by naming no project rather than showing an empty pair of
        /// quotation marks.</para>
        /// </summary>
        public static string MemoryBankProjectName
        {
            get => Read(MemoryBankProjectNameKey);
            set => Write(MemoryBankProjectNameKey, value);
        }

        /// <summary>
        /// Which memoQ session reported that project: memoQ's process start time.
        /// Without it the editor could not tell yesterday's project from today's,
        /// and a memory bank chosen before memoQ had spoken was filed against the
        /// wrong client (issue #8). See <see cref="Core.MemoQSession"/>.
        /// </summary>
        public static string MemoryBankSession
        {
            get => Read(MemoryBankSessionKey);
            set => Write(MemoryBankSessionKey, value);
        }

        /// <summary>
        /// Whether Pre-translate hands the segments to Claude Desktop instead of
        /// calling the model. Shared rather than kept in memoQ's MT settings
        /// resource because it says how the translator is working right now, not
        /// anything about a particular project.
        /// </summary>
        public static bool BridgeMode
        {
            get => Read(BridgeModeKey) == "1";
            set => Write(BridgeModeKey, value ? "1" : "0");
        }

        public static bool BridgeModeOr(bool fromResource) => BoolOr(BridgeModeKey, fromResource);

        public static string Provider { get => Read(ProviderKey); set => Write(ProviderKey, value); }
        public static string ProviderOr(string fromResource) => StringOr(ProviderKey, fromResource);

        public static string Model { get => Read(ModelKey); set => Write(ModelKey, value); }
        public static string ModelOr(string fromResource) => StringOr(ModelKey, fromResource);

        public static string Endpoint { get => Read(EndpointKey); set => Write(EndpointKey, value); }
        public static string EndpointOr(string fromResource) => StringOr(EndpointKey, fromResource);

        public static int Parallel { get => IntOr(ParallelKey, 4); set => Write(ParallelKey, value.ToString(CultureInfo.InvariantCulture)); }
        public static int ParallelOr(int fromResource) => IntOr(ParallelKey, fromResource);

        /// <summary>
        /// Parallel requests for a server of the translator's own - Ollama or
        /// OpenAI-compatible - kept apart from <see cref="Parallel"/>, which is the
        /// cloud providers' value. One number for both meant choosing Ollama set
        /// it to 1 and going back to Anthropic left it there, for the user to
        /// notice and raise again. One by default: a server on one computer
        /// usually answers one request at a time.
        /// </summary>
        public static int LocalParallel { get => IntOr(LocalParallelKey, 1); set => Write(LocalParallelKey, value.ToString(CultureInfo.InvariantCulture)); }

        public static int BatchSize { get => IntOr(BatchSizeKey, 20); set => Write(BatchSizeKey, value.ToString(CultureInfo.InvariantCulture)); }
        public static int BatchSizeOr(int fromResource) => IntOr(BatchSizeKey, fromResource);

        public static bool UseTerminologyContext { get => BoolOr(TerminologyContextKey, true); set => Write(TerminologyContextKey, value ? "1" : "0"); }
        public static bool UseTerminologyContextOr(bool fromResource) => BoolOr(TerminologyContextKey, fromResource);

        public static bool UseDocumentContext { get => BoolOr(DocumentContextKey, true); set => Write(DocumentContextKey, value ? "1" : "0"); }
        public static bool UseDocumentContextOr(bool fromResource) => BoolOr(DocumentContextKey, fromResource);

        /// <summary>
        /// "Send long documents whole": the document block's limit goes from about
        /// 25,000 tokens to about 200,000 (DocumentContext). Off unless ticked,
        /// because every lookup then carries the whole document and a long job
        /// costs several times as much. Only in the shared file: it is new, and
        /// memoQ's resource has never had it.
        /// </summary>
        public static bool SendWholeDocument { get => BoolOr(WholeDocumentKey, false); set => Write(WholeDocumentKey, value ? "1" : "0"); }

        /// <summary>
        /// Whether the memory bank goes to the model at all - the chosen client
        /// bank and <c>_shared</c> alike, for translation and AutoPrompt both.
        /// The choice Supervertaler for Trados has always offered, asked for in
        /// memoQ once a bill showed what a large bank costs on every row. On
        /// unless switched off: memoQ has always sent it, and a setting that
        /// quietly stopped sending a translator's client notes would be worse
        /// than the cost it saves. Only in the shared file - the bank itself is
        /// chosen there, not in memoQ's resource.
        /// </summary>
        public static bool SendMemoryBank { get => BoolOr(SendMemoryBankKey, true); set => Write(SendMemoryBankKey, value ? "1" : "0"); }

        /// <summary>
        /// Whether a Pre-translate gives every repetition of a source the
        /// translation its group got first (<c>PreTranslateRuns</c>). On
        /// unless switched off, as in Supervertaler for Trados: two translations
        /// of one sentence in a delivered file is the fault this exists to stop,
        /// and nothing sent to the model changes. Only in the shared file.
        /// </summary>
        public static bool KeepRepetitionsConsistent { get => BoolOr(KeepRepetitionsKey, true); set => Write(KeepRepetitionsKey, value ? "1" : "0"); }

        /// <summary>
        /// The latest per-job extract of a large bank, as "path|summary": written
        /// by the plugin when it selects, read by the editor to say so on the
        /// Bank row. Empty when the bank was sent whole.
        /// </summary>
        public static string BankExtract { get => StringOr(BankExtractKey, string.Empty); set => Write(BankExtractKey, value ?? string.Empty); }

        /// <summary>
        /// Whether the plugin has ever started the live document link itself. It
        /// does so once (see LiveLink); after that memoQ starts it, or the
        /// translator declined and is not asked again.
        /// </summary>
        public static bool LiveLinkStarted { get => BoolOr(LiveLinkStartedKey, false); set => Write(LiveLinkStartedKey, value ? "1" : "0"); }

        /// <summary>
        /// Whether the model dropdown shows the provider's whole inventory as well
        /// as the short list. Off by default, and remembered: someone who went
        /// looking for a model outside the short list is usually still using it
        /// next time they open the dialog.
        /// </summary>
        public static bool ShowAllModels { get => BoolOr(ShowAllModelsKey, false); set => Write(ShowAllModelsKey, value ? "1" : "0"); }

        /// <summary>
        /// Supervertaler Chat's text size, in percent of normal (Ctrl+mouse wheel,
        /// Ctrl+plus / Ctrl+minus / Ctrl+0, the A− and A+ buttons). Editor only.
        /// </summary>
        public static int ChatTextSize { get => IntOr(ChatTextSizeKey, 100); set => Write(ChatTextSizeKey, value.ToString(CultureInfo.InvariantCulture)); }

        /// <summary>
        /// What Supervertaler Chat sends about the open memoQ project: a comma list of
        /// segment, terms, supermemory, document ("none" for nothing). Empty means the
        /// default (all but the whole document). Editor only.
        /// </summary>
        public static string ChatContext { get => StringOr(ChatContextKey, ""); set => Write(ChatContextKey, value ?? ""); }

        /// <summary>
        /// Whether the document’s list markers - the a), b), c) on the steps of a
        /// claim - go to the model as structure context (#7). On by default and
        /// deliberately without a tick box in either dialog: two real runs showed
        /// no echoed marker and no false defect flag, and a switch for something
        /// whose failure mode is benign is one more thing to explain. The key is
        /// a kill switch, read from the file only. Absent means on.
        /// </summary>
        public static bool StructureContext { get => BoolOr(StructureContextKey, true); set => Write(StructureContextKey, value ? "1" : "0"); }

        /// <summary>
        /// Whether Alt+Up in memoQ's grid collects a term for the project
        /// termbase. On by default; the switch exists because this is the one
        /// feature that watches the keyboard, and anything that does should be
        /// possible to turn off without uninstalling it.
        /// </summary>
        public static bool QuickTermHotkey { get => BoolOr(QuickTermHotkeyKey, true); set => Write(QuickTermHotkeyKey, value ? "1" : "0"); }

        /// <summary>
        /// Anonymous usage statistics: one ping per memoQ session (see Stats).
        /// Off unless the translator said yes - the editor asks once, and closing
        /// the question counts as no - and switchable in Settings.
        /// </summary>
        public static bool UsageStats => BoolOr(UsageStatsKey, false);

        /// <summary>The random id the ping carries. Empty until the translator says yes.</summary>
        public static string UsageStatsId => StringOr(UsageStatsIdKey, string.Empty);

        /// <summary>
        /// A release the translator chose to skip in the editor's update dialog;
        /// neither the dialog nor the notice on memoQ's hits offers it again. A
        /// later release is offered as usual. Written by the editor only.
        /// </summary>
        public static string UpdateSkipped { get => StringOr(UpdateSkippedKey, string.Empty); set => Write(UpdateSkippedKey, value ?? string.Empty); }

        /// <summary>Whether the editor has asked the question, so it is asked once.</summary>
        public static bool UsageStatsAsked => BoolOr(UsageStatsAskedKey, false);

        /// <summary>
        /// Records the answer, and mints the id on a first yes. Only the editor
        /// calls this: one writer, so the plugin can never race it into a second
        /// id for the same install. The plugin only reads.
        /// </summary>
        public static void SetUsageStats(bool on)
        {
            if (on && UsageStatsId.Length == 0)
                Write(UsageStatsIdKey, Guid.NewGuid().ToString("D"));
            Write(UsageStatsKey, on ? "1" : "0");
            Write(UsageStatsAskedKey, "1");
        }


        public static string PromptPath { get => Read(PromptPathKey); set => Write(PromptPathKey, value); }

        /// <summary>
        /// The language pair of the project memoQ last did real work in. Recorded
        /// so the prompt editor can stamp an exported glossary with the right
        /// direction while memoQ is closed. Two keys rather than one, because a
        /// code may carry a region and "dut-NL-eng-GB" cannot be split back apart.
        /// </summary>
        public static string SourceLang { get => Read(SourceLangKey); set => Write(SourceLangKey, value); }

        public static string TargetLang { get => Read(TargetLangKey); set => Write(TargetLangKey, value); }

        /// <summary>
        /// An API key typed into either dialog. Empty means "no override",
        /// and the key is then taken from Supervertaler for Trados, or failing
        /// that from what memoQ stored. Deliberately not seeded from the
        /// settings resource: seeding it would pin memoQ's copy here and stop
        /// the Trados key ever being picked up.
        /// </summary>
        public static string ApiKey { get => Read(ApiKeyKey); set => Write(ApiKeyKey, value); }

        /// <summary>
        /// A copy of whatever key memoQ holds in its settings resource, seeded so
        /// that the prompt editor, which cannot read that resource, resolves the
        /// same key the plugin does. It sits in its own slot rather than in
        /// <see cref="ApiKey"/> because it must not shadow the Trados key.
        /// </summary>
        public static string MemoQApiKey { get => Read(MemoQApiKeyKey); set => Write(MemoQApiKeyKey, value); }
        public static string PromptPathOr(string fromResource) => StringOr(PromptPathKey, fromResource);

        /// <summary>
        /// The inline instructions, or the value from the settings resource while
        /// the file has never been written. An empty file is a real value: the
        /// user is allowed to clear the box.
        /// </summary>
        public static string InstructionsOr(string fromResource)
        {
            lock (_lock)
            {
                try
                {
                    // Cached on the same terms as the key file. This is read once
                    // per segment on the translation path, and going to disk for
                    // it every time would put a file open behind every row of a
                    // ten-thousand-segment document.
                    var now = DateTime.UtcNow;
                    if (_instructions == null || now - _instructionsCheck >= CheckInterval)
                    {
                        _instructionsCheck = now;
                        var path = InstructionsPath;

                        if (!File.Exists(path))
                        {
                            _instructions = null;
                            return fromResource;
                        }

                        var stamp = File.GetLastWriteTimeUtc(path);
                        if (_instructions == null || stamp != _instructionsStamp)
                        {
                            _instructions = SettingsFile.ReadAllText(path);
                            _instructionsStamp = stamp;
                        }
                    }

                    return _instructions ?? fromResource;
                }
                catch (Exception ex)
                {
                    Report("SharedSettings: instructions read failed", ex);
                    return fromResource;
                }
            }
        }

        private static string _instructions;
        private static DateTime _instructionsStamp;
        private static DateTime _instructionsCheck = DateTime.MinValue;

        public static void WriteInstructions(string value)
        {
            try
            {
                SettingsFile.WriteAllText(InstructionsPath, value ?? string.Empty, byteOrderMark: false);
                lock (_lock)
                {
                    _instructions = null;
                    _instructionsCheck = DateTime.MinValue;
                }
            }
            catch (Exception ex)
            {
                Report("SharedSettings: instructions write failed", ex);
            }
        }

        /// <summary>
        /// Copies anything this file does not yet carry out of memoQ's settings
        /// resource. Called when memoQ hands the plugin its settings, so the
        /// prompt editor, which cannot see that resource, shows what is actually
        /// in force rather than its own defaults.
        ///
        /// Only ever fills gaps. A key already here is the user's, and a second
        /// call must not walk over it.
        /// </summary>
        public static void SeedIfUnset(
            string provider, string model, string endpoint, string promptPath,
            int parallel, int batchSize, bool useTerminology, bool useDocumentContext,
            bool bridgeMode, string instructions, string apiKey)
        {
            if (InHarness) return;

            SeedString(ProviderKey, provider);
            SeedString(ModelKey, model);
            SeedString(EndpointKey, endpoint);
            SeedString(PromptPathKey, promptPath);
            SeedString(ParallelKey, parallel.ToString(CultureInfo.InvariantCulture));
            SeedString(BatchSizeKey, batchSize.ToString(CultureInfo.InvariantCulture));
            SeedString(TerminologyContextKey, useTerminology ? "1" : "0");
            SeedString(DocumentContextKey, useDocumentContext ? "1" : "0");
            SeedString(BridgeModeKey, bridgeMode ? "1" : "0");

            // Only when memoQ actually has one. Writing an empty value would make
            // the slot look deliberately cleared and stop a later seed.
            if (!string.IsNullOrWhiteSpace(apiKey)) SeedString(MemoQApiKeyKey, apiKey);

            try
            {
                if (!File.Exists(InstructionsPath) && !string.IsNullOrEmpty(instructions))
                    WriteInstructions(instructions);
            }
            catch (Exception ex)
            {
                Report("SharedSettings: instructions seed failed", ex);
            }
        }

        private static void SeedString(string key, string value)
        {
            if (TryRead(key, out _)) return;
            Write(key, value ?? string.Empty);
        }

        // ── store ────────────────────────────────────────────────────────

        private static Dictionary<string, string> _map;
        private static DateTime _stamp;
        private static DateTime _lastCheck = DateTime.MinValue;
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(3);

        private static string StringOr(string key, string fromResource)
        {
            return TryRead(key, out var value) ? value : fromResource;
        }

        private static bool BoolOr(string key, bool fromResource)
        {
            return TryRead(key, out var value) ? value == "1" : fromResource;
        }

        private static int IntOr(string key, int fromResource)
        {
            return TryRead(key, out var value)
                && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fromResource;
        }

        private static string Read(string key)
        {
            return TryRead(key, out var value) ? value : string.Empty;
        }

        /// <summary>
        /// False when the key has never been written, which is what separates
        /// "not set, defer to the settings resource" from a value the user has
        /// deliberately cleared.
        /// </summary>
        private static bool TryRead(string key, out string value)
        {
            lock (_lock)
            {
                value = string.Empty;
                try
                {
                    // Read on the translation path, so the file is parsed once and
                    // re-parsed only when it changes, and its timestamp is checked
                    // at most every few seconds. Everything downstream asks for
                    // several keys per segment.
                    var now = DateTime.UtcNow;
                    if (_map == null || now - _lastCheck >= CheckInterval)
                    {
                        _lastCheck = now;
                        var path = Path;

                        if (!File.Exists(path))
                        {
                            _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        }
                        else
                        {
                            var stamp = File.GetLastWriteTimeUtc(path);
                            if (_map == null || stamp != _stamp)
                            {
                                _map = Parse(SettingsFile.ReadAllText(path));
                                _stamp = stamp;
                            }
                        }
                    }

                    return _map.TryGetValue(key, out value);
                }
                catch (Exception ex)
                {
                    Report("SharedSettings: read failed", ex);
                    value = string.Empty;
                    return false;
                }
            }
        }

        private static Dictionary<string, string> Parse(string contents)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in (contents ?? string.Empty).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return map;
        }

        private static void Write(string key, string value)
        {
            lock (_lock)
            {
                try
                {
                    var path = Path;
                    var existing = File.Exists(path) ? SettingsFile.ReadAllText(path) : string.Empty;

                    var sb = new StringBuilder();
                    var replaced = false;

                    foreach (var line in existing.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                    {
                        if (line.Length == 0) continue;

                        if (line.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.Append(key).Append('=').Append(value ?? string.Empty).Append("\r\n");
                            replaced = true;
                        }
                        else sb.Append(line).Append("\r\n");
                    }

                    if (!replaced) sb.Append(key).Append('=').Append(value ?? string.Empty).Append("\r\n");

                    // Swapped in whole: the other process reads this file too, and
                    // a half-written one read back here would be saved as the whole.
                    SettingsFile.WriteAllText(path, sb.ToString(), byteOrderMark: true);

                    // Force the next read to re-parse rather than wait out the
                    // freshness interval: the writer expects to see its own value.
                    _map = null;
                    _lastCheck = DateTime.MinValue;
                }
                catch (Exception ex)
                {
                    Report("SharedSettings: write failed", ex);
                }
            }
        }
    }
}
