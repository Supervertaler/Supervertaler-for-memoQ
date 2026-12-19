using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MemoQ.Addins.Common.DataStructures;
using MemoQ.MTInterfaces;
using Supervertaler.MemoQ.Core;

namespace Supervertaler.MemoQ.Settings
{
    /// <summary>
    /// The plugin's entire UI surface inside memoQ.
    ///
    /// memoQ gives an add-in no view part, no ribbon button and no menu item — an
    /// options dialog launched from Resources > Settings > MT is all there is. So
    /// everything a user must be able to change without leaving memoQ has to fit
    /// here, and everything richer (prompt library, AI assistant, terminology
    /// editor) belongs in the companion app.
    ///
    /// Built in code rather than with the designer: a .resx-backed form adds a
    /// satellite resource lookup inside memoQ's assembly-probing rules for no
    /// benefit on a dialog this size.
    /// </summary>
    internal sealed class OptionsForm : Form
    {
        private readonly ComboBox _provider = new ComboBox();
        private readonly ComboBox _model = new ComboBox();
        private readonly Button _fetchModels = new Button();
        private readonly CheckBox _showAllModels = new CheckBox();
        private Label _modelNote;
        private Label _apiKeyNote;
        private Label _endpointHint;
        private readonly TextBox _endpoint = new TextBox();
        private readonly TextBox _apiKey = new TextBox();
        private readonly ComboBox _promptPick = new ComboBox();
        private readonly TextBox _systemPrompt = new TextBox();
        private readonly NumericUpDown _maxParallel = new NumericUpDown();
        private readonly NumericUpDown _batchSize = new NumericUpDown();
        private readonly ComboBox _memoryBank = new ComboBox();
        private Label _memoryBankNote;
        private readonly CheckBox _useTerminology = new CheckBox();
        private readonly CheckBox _useDocumentContext = new CheckBox();
        private readonly CheckBox _sendWholeDocument = new CheckBox();
        private readonly CheckBox _sendMemoryBank = new CheckBox();
        private readonly CheckBox _keepRepetitions = new CheckBox();
        private readonly CheckBox _bridgeMode = new CheckBox();
        private readonly CheckBox _quickTerm = new CheckBox();
        private readonly Button _test = new Button();
        private readonly Label _status = new Label();
        private readonly Label _storedInfo = new Label();

        /// <summary>The edited settings. Only meaningful when the dialog returned OK.</summary>
        public SupervertalerSettings Result { get; private set; }

        public OptionsForm(SupervertalerSettings current)
        {
            Result = current ?? new SupervertalerSettings();

            // Before the layout, which makes room for them: what the start-up sync
            // had to say, and each provider whose shared key cannot be read here.
            _syncNotice = ApiKeys.TakeSyncNotice();
            foreach (var provider in LlmProviders.All)
            {
                var note = ApiKeys.UnreadableNote(provider);
                if (note != null) _unreadable[provider] = note;
            }

            BuildLayout();
            LoadFrom(Result);
        }

        /// <summary>
        /// Core's note for each provider whose shared key this Windows account
        /// cannot unlock, as it stood when the dialog opened. Shown under the key
        /// box while the box is empty, which it is for such a key.
        /// </summary>
        private readonly Dictionary<string, string> _unreadable =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>That a damaged locked key file was set aside (core's wording), once; else null.</summary>
        private readonly string _syncNotice;

        /// <summary>What to say under an empty key box for this provider, or null.</summary>
        private string KeyProblem(string provider)
        {
            _unreadable.TryGetValue(provider, out var note);
            if (note == null) return _syncNotice;
            return _syncNotice == null ? note : note + Environment.NewLine + _syncNotice;
        }

        private DialogLayout _layout;

        private void BuildLayout()
        {
            Text = "Supervertaler";
            Icon = IconLoader.AppIcon;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            // Laid out by WinForms from the font, never in pixels: see
            // DialogLayout for why the pixel layout broke at 250%.
            var layout = _layout = new DialogLayout(this, 500);

            // The ? in the title bar. This dialog is most of the plugin's UI, so
            // it is also the only place the documentation can be reached from
            // inside memoQ.
            HelpLinks.Attach(this, HelpLinks.GettingStarted);

            _provider.DropDownStyle = ComboBoxStyle.DropDownList;
            _provider.Items.AddRange(LlmProviders.All);

            // A different provider is a different list, and the model that was
            // chosen for the old one is meaningless under the new one - leaving
            // claude-opus-5 selected under Google saves a pair that can only fail
            // at the provider, with an error that does not say why. Clearing it
            // lets the new provider's first recommendation take the field.
            //
            // Only on a switch the user made. During loading the stored model has
            // to survive, because it may be a gateway id in neither list.
            _provider.SelectedIndexChanged += (s, e) =>
            {
                if (_loading) return;
                RememberTypedKey();
                KeepParallel();
                _lastProvider = CurrentProvider;
                _modelId = "";

                ShowForProvider();
                ShowKeyFor(CurrentProvider);
                ShowModels();
                // After the models: which value applies depends on the model too.
                ShowParallel();
            };
            layout.Row("Provider", _provider);

            // Editable, and it was a plain text box until now - which meant this
            // dialog, the one the setup guide sends people to first, asked them to
            // know a model id by heart. It offers the short list instead, and
            // still takes anything typed, because a gateway or a local model
            // appears in no provider's catalogue.
            _model.DropDownStyle = ComboBoxStyle.DropDown;
            _model.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
            _model.AutoCompleteSource = AutoCompleteSource.ListItems;
            _model.SelectedIndexChanged += (s, e) =>
            {
                if (_model.SelectedItem is ModelCatalog.Entry entry) _modelId = entry.Id;
            };

            // Picked or typed, a cloud model is said to be one at once, and takes
            // the cloud's Parallel requests.
            _model.TextChanged += (s, e) =>
            {
                if (_loading) return;
                ShowCloudWarning();
                FollowParallel();
            };
            layout.Row("Model", _model);

            _fetchModels.Text = "Fetch list";
            _fetchModels.AutoSize = true;
            _fetchModels.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _fetchModels.MinimumSize = new Size(Dpi.Scale(85), 0);
            _fetchModels.Click += OnFetchModelsClicked;

            _showAllModels.Text = "Show all models";
            _showAllModels.AutoSize = true;
            _showAllModels.Margin = new Padding(Dpi.Scale(10), Dpi.Scale(6), 0, 0);
            _showAllModels.CheckedChanged += (s, e) => { if (!_loading) ShowModels(); };
            layout.Row(null, DialogLayout.Pair(_fetchModels, _showAllModels, rightKeepsItsSize: true));

            var modelTips = new ToolTip();
            modelTips.SetToolTip(_fetchModels,
                "Ask the provider for its current model list, using the API key below. "
                + "What it returns is remembered and shown with Show all models ticked.");
            modelTips.SetToolTip(_showAllModels,
                "Off: the short list \u2013 the few models worth recommending, with a verdict "
                + "each. On: everything the provider's own list returned as well.");

            // One line, ellipsised. This label is rewritten at runtime with
            // whatever a provider says went wrong, and a two-line failure message
            // would reflow a dialog that has already been laid out.
            _modelNote = layout.Row(null, DialogLayout.Line(SystemColors.GrayText));

            _apiKey.UseSystemPasswordChar = true;
            _apiKey.TextChanged += (s, e) => ShowKeyShape();
            layout.Row("API key", _apiKey);

            // Said as it is typed rather than after the request fails. A provider
            // answering a key from another service says the key is incorrect,
            // which is true and the least useful way to put it.
            //
            // One line, unless a key cannot be read on this computer: core's note
            // then says why and what to do, and it is read in full or not at all,
            // so room is kept for the longest such note.
            _apiKeyNote = layout.Row(null, DialogLayout.Hint(string.Empty));
            _apiKeyNote.ForeColor = Color.Firebrick;
            layout.Reserve(_apiKeyNote, LlmProviders.All.Select(KeyProblem).Where(p => p != null)
                .Concat(LlmProviders.All.Select(ProviderText.KeyNote)).ToArray());

            layout.Row("Endpoint", _endpoint);

            // Rewritten for each provider, so one line, like the notes above.
            _endpointHint = layout.Row(null, DialogLayout.Line(SystemColors.GrayText));

            _maxParallel.Minimum = 1; _maxParallel.Maximum = 16;
            _maxParallel.Width = Dpi.Scale(70);
            // It says what is kept apart and what to choose, so it wraps.
            layout.Row("Parallel requests", DialogLayout.Pair(_maxParallel, DialogLayout.Hint(ProviderText.ParallelHint)));

            // Segments per batch during Pre-translate. Matters beyond cost:
            // prompts written for batch translation refer to segment numbers, and
            // only get them when several segments travel together.
            //
            // memoQ decides how many segments it hands the plugin at a time — 10
            // on a measured Pre-translate run — and this setting can only
            // subdivide that array, never combine across calls. Above memoQ's own
            // chunk size it therefore does nothing, which is worth saying rather
            // than letting someone set 100 and wonder why nothing changed.
            _batchSize.Minimum = 1; _batchSize.Maximum = 100;
            _batchSize.Width = Dpi.Scale(70);
            layout.Row("Segments per batch", DialogLayout.Pair(_batchSize,
                DialogLayout.Hint("Pre-translate only; memoQ caps a batch at about 10.")));

            CheckBox Tick(CheckBox box, string text)
            {
                box.Text = text;
                box.AutoSize = true;
                box.Margin = new Padding(Dpi.Scale(3), Dpi.Scale(2), Dpi.Scale(3), Dpi.Scale(2));
                return box;
            }

            layout.Row(null, Tick(_useTerminology, "Send memoQ's termbase hits and forbidden terms to the model"));
            layout.Row(null, Tick(_useDocumentContext, "Send the document, confirmed segments and project metadata to the model"));
            _useDocumentContext.CheckedChanged += (s, e) => ShowWholeDocumentState();

            // Under the box it depends on, indented to say so. Off by default:
            // every lookup then carries the whole document (DocumentContext).
            layout.Indented(Tick(_sendWholeDocument, "Send long documents whole (up to about 130,000 words; costs more)"));
            layout.Row(null, Tick(_sendMemoryBank, "Send the memory bank to the model"));

            // The same sentence gets the same translation throughout a
            // Pre-translate (PreTranslateRuns). On by default, as in Trados.
            layout.Row(null, Tick(_keepRepetitions, "Keep repetitions consistent in Pre-translate"));

            // Named for the question it answers — who translates? — rather than
            // for the plumbing. "Bridge" stays the internal term (MemoQBridge,
            // the handshake file); the user-facing word is MCP, the thing they
            // actually set up.
            layout.Row(null, Tick(_bridgeMode, "Pre-translate via Claude Desktop (MCP) instead of the API key above"));
            layout.Indented(DialogLayout.Hint(
                "Pre-translate then only hands the segments to the chat and inserts the translations it sends back; "
                + "nothing is charged to the API key. Suggestions as you move through segments still use the API key."));

            // The one feature that watches the keyboard, so it has a switch. It
            // is off nowhere else: the shortcut is swallowed only while memoQ is
            // the window in front, and only with Alt held and nothing else.
            layout.Row(null, Tick(_quickTerm, "Alt+Up in the grid collects a term for the project termbase"));
            layout.Indented(DialogLayout.Hint(
                "Select a word, press Alt+Up, select its translation, press Alt+Up again. "
                + "Outside memoQ the shortcut does nothing, so Alt+Up still opens the parent folder in Explorer. "
                + "Takes effect straight away; no restart."));

            // The shared prompt library, the same folder the Trados plugin reads.
            // Selecting one stores its path, not its text, so a prompt edited
            // anywhere takes effect here on the next segment.
            //
            // The Edit button is the only way into the library from memoQ. An
            // add-in owns no ribbon button, no menu item and no panel, so this
            // dialog is the single UI surface available — without it a memoQ user
            // could pick a prompt but never write or correct one.
            _promptPick.DropDownStyle = ComboBoxStyle.DropDownList;
            _promptPick.SelectedIndexChanged += OnPromptPicked;
            var editPrompts = DialogLayout.Button("Edit…");
            editPrompts.Click += OnEditPrompts;
            var promptRow = DialogLayout.Pair(_promptPick, editPrompts, rightKeepsItsSize: true);
            // The box takes the spare width, the button keeps its own.
            promptRow.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100);
            promptRow.ColumnStyles[1] = new ColumnStyle(SizeType.AutoSize);
            _promptPick.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            editPrompts.Margin = new Padding(Dpi.Scale(6), 0, 0, 0);
            layout.Row("Prompt", promptRow);

            // Under Prompt because the two answer the same question - what does
            // the model know before it is shown a segment - and are what a
            // translator changes when moving from one client to another.
            _memoryBank.DropDownStyle = ComboBoxStyle.DropDownList;
            layout.Row("Memory bank", _memoryBank);
            _memoryBankNote = layout.Row(null, DialogLayout.Hint(MemoryBankPicker.ProjectNote()));

            _systemPrompt.Height = Dpi.Scale(170);
            _systemPrompt.Multiline = true;
            _systemPrompt.ScrollBars = ScrollBars.Vertical;
            _systemPrompt.AcceptsReturn = true;
            _systemPrompt.Font = new Font(FontFamily.GenericMonospace, 8.5f);
            layout.Row("Instructions", _systemPrompt);
            layout.Row(null, DialogLayout.Hint("{SOURCE_LANG} and {TARGET_LANG} are replaced with the project's languages."));

            _test.Text = "Test connection";
            _test.AutoSize = true;
            _test.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _test.MinimumSize = new Size(Dpi.Scale(120), 0);
            _test.Click += OnTestClicked;
            _status.AutoSize = true;
            DialogLayout.Wrap(_status);
            _status.ForeColor = SystemColors.GrayText;
            _status.Margin = new Padding(Dpi.Scale(8), Dpi.Scale(4), Dpi.Scale(3), 0);
            layout.Row(null, DialogLayout.Pair(_test, _status));
            // A failed test says why in up to 140 characters; room for it.
            layout.Reserve(_status, new string('m', 70) + " " + new string('m', 70));

            // Confirmed segments are cached on disk so recall survives a restart.
            // That is confidential client text sitting in LocalAppData, so the user
            // gets a visible statement of how much there is and a one-click way to
            // destroy it — not buried in a menu, and not something they have to
            // find a folder path for.
            var forget = layout.Bottom(DialogLayout.Button("Forget stored context", 150));
            forget.Click += OnForgetClicked;

            _storedInfo.AutoSize = false;
            _storedInfo.AutoEllipsis = true;
            _storedInfo.ForeColor = SystemColors.GrayText;
            _storedInfo.TextAlign = ContentAlignment.MiddleLeft;
            _storedInfo.Margin = new Padding(Dpi.Scale(6), 0, Dpi.Scale(6), 0);
            layout.Bottom(_storedInfo, fill: true);
            UpdateStoredInfo();

            // OK / Cancel / Help, in that order: the same button row memoQ's own
            // dialogs use, so Help is where a memoQ user looks for it.
            var ok = layout.Bottom(DialogLayout.Button("OK"));
            ok.DialogResult = DialogResult.OK;
            ok.Click += OnOkClicked;

            var cancel = layout.Bottom(DialogLayout.Button("Cancel"));
            cancel.DialogResult = DialogResult.Cancel;

            layout.Bottom(HelpLinks.CreateButton(HelpLinks.GettingStarted));

            AcceptButton = ok;
            CancelButton = cancel;
        }

        protected override void OnLoad(EventArgs e)
        {
            // The font is final now (memoQ's, at the screen's scale).
            _storedInfo.Height = _storedInfo.Font.Height + Dpi.Scale(4);
            _layout.Fit();
            base.OnLoad(e);
        }

        /// <summary>What memoQ stored, kept so OK can tell an override from a copy.</summary>
        private string _resourceApiKey;

        private void LoadFrom(SupervertalerSettings settings)
        {
            _loading = true;
            try { LoadFromCore(settings); }
            finally { _loading = false; }
        }

        private void LoadFromCore(SupervertalerSettings settings)
        {
            var g = settings.GeneralSettings ?? new SupervertalerGeneralSettings();
            var s = settings.SecureSettings ?? new SupervertalerSecureSettings();

            // Shown as they are actually in force: the shared file over the top
            // of whatever memoQ stored in this MT settings resource. Editing here
            // and editing in the prompt editor therefore cannot disagree.
            var provider = SharedSettings.ProviderOr(g.Provider);
            _provider.SelectedItem = Array.IndexOf(LlmProviders.All, provider) >= 0
                ? provider
                : LlmProviders.Anthropic;
            _modelId = SharedSettings.ModelOr(g.Model);
            _model.Text = _modelId;
            _endpoint.Text = SharedSettings.EndpointOr(g.Endpoint);
            _showAllModels.Checked = SharedSettings.ShowAllModels;
            ShowModels();
            // What is actually in force, which may be the key this user keeps
            // in Supervertaler for Trados rather than anything memoQ stored.
            _resourceApiKey = s.ApiKey;
            _loadedProvider = provider;
            _lastProvider = provider;
            _apiKey.Text = ApiKeys.Resolve(provider, s.ApiKey).Key;
            ShowForProvider();
            // Normalise to CRLF for display. A multiline TextBox does not treat a
            // bare LF as a line break, and the stored prompt reliably has them:
            // XML normalises CRLF to LF on read, so however the settings were
            // saved they come back LF-only and the box shows one run-on paragraph.
            var stored = SharedSettings.InstructionsOr(g.SystemPrompt);
            var prompt = string.IsNullOrWhiteSpace(stored)
                ? SupervertalerGeneralSettings.DefaultSystemPrompt
                : stored;
            _inlineInstructions = NormaliseForDisplay(prompt);
            _systemPrompt.Text = _inlineInstructions;
            var selectedPrompt = SharedSettings.PromptPathOr(g.PromptPath);
            PopulatePrompts(selectedPrompt);

            // The dropdown cannot offer a prompt belonging to the other product,
            // so a stored one simply vanishes from the list. Say why, once, where
            // the user can do something about it.
            var unavailable = PromptResolver.ExplainUnavailable(selectedPrompt);
            if (unavailable != null)
            {
                _status.ForeColor = Color.Firebrick;
                _status.Text = "Selected prompt not in use: " + unavailable;
            }
            _cloudParallel = Math.Max(1, Math.Min(16, SharedSettings.ParallelOr(g.MaxParallelRequests)));
            _localParallel = Math.Max(1, Math.Min(16, SharedSettings.LocalParallel));
            ShowParallel();
            _batchSize.Value = Math.Max(1, Math.Min(100, SharedSettings.BatchSizeOr(g.BatchSize)));
            _useTerminology.Checked = SharedSettings.UseTerminologyContextOr(g.UseTerminologyContext);
            _useDocumentContext.Checked = SharedSettings.UseDocumentContextOr(g.UseDocumentContext);
            _sendWholeDocument.Checked = SharedSettings.SendWholeDocument;
            ShowWholeDocumentState();
            _sendMemoryBank.Checked = SharedSettings.SendMemoryBank;
            _keepRepetitions.Checked = SharedSettings.KeepRepetitionsConsistent;
            _bridgeMode.Checked = SharedSettings.BridgeModeOr(g.BridgeMode);
            _quickTerm.Checked = SharedSettings.QuickTermHotkey;

            MemoryBankPicker.Fill(_memoryBank, SharedSettings.MemoryBank);
        }

        private SupervertalerSettings Collect()
        {
            return SupervertalerSettings.Create(
                new SupervertalerGeneralSettings
                {
                    Provider = (_provider.SelectedItem as string) ?? LlmProviders.Anthropic,
                    Model = ChosenModelId(),
                    Endpoint = _endpoint.Text.Trim(),
                    PromptPath = SelectedPromptPath(),
                    SystemPrompt = _systemPrompt.ReadOnly ? _inlineInstructions : _systemPrompt.Text,
                    // The cloud value: memoQ's resource is the cloud providers'
                    // fallback, and a local server's value lives in the shared
                    // file alone.
                    MaxParallelRequests = _cloudParallel,
                    UseTerminologyContext = _useTerminology.Checked,
                    UseDocumentContext = _useDocumentContext.Checked,
                    BridgeMode = _bridgeMode.Checked,
                    BatchSize = (int)_batchSize.Value
                },
                new SupervertalerSecureSettings
                {
                    // memoQ's copy stays the cloud key it was while a local
                    // provider is chosen: it is the last fallback for that
                    // provider, and the box now holds no key or a local one. The
                    // same while the box is empty because the shared key cannot be
                    // read here: memoQ's own store is left as it was, as core keeps
                    // that key, and it is never used in the shared key's place.
                    ApiKey = LlmProviders.NeedsKey(CurrentProvider) && !EmptyOverUnreadable()
                        ? _apiKey.Text.Trim()
                        : _resourceApiKey
                });
        }

        private void UpdateStoredInfo()
        {
            var files = DocumentMemoryStore.FileCount();
            if (files == 0)
            {
                _storedInfo.Text = "Nothing stored yet.";
                return;
            }

            var kb = Math.Max(1, DocumentMemoryStore.TotalBytes() / 1024);
            _storedInfo.Text = $"{files} document(s), {kb} KB on this computer.";
        }

        private void OnForgetClicked(object sender, EventArgs e)
        {
            var files = DocumentMemoryStore.FileCount();
            if (files == 0)
            {
                MessageBox.Show(this, "There is no stored context to forget.", "Supervertaler",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var answer = MessageBox.Show(this,
                $"Delete the confirmed segments Supervertaler has stored for {files} document(s)?"
                + Environment.NewLine + Environment.NewLine
                + "This is the material it uses to stay consistent with your earlier choices "
                + "within a document. Your translations in memoQ are not affected.",
                "Forget stored context",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

            if (answer != DialogResult.Yes) return;

            var removed = DocumentMemory.ForgetEverything();
            Core.PluginLog.Write($"User cleared stored document context ({removed} file(s))");
            UpdateStoredInfo();
        }

        /// <summary>
        /// Wraps a library prompt for the combo. The path is the identity; the
        /// display text is category plus name, since two folders may hold prompts
        /// with the same name.
        /// </summary>
        private sealed class PromptChoice
        {
            public string Path;
            public string Display;
            public string Content;
            public override string ToString() => Display;
        }

        private void PopulatePrompts(string selectedPath)
        {
            _promptPick.Items.Clear();

            // First entry is always the escape hatch: whatever is typed below.
            _promptPick.Items.Add(new PromptChoice
            {
                Path = PromptResolver.InlineInstructions,
                Display = "(use the instructions below)"
            });

            foreach (var p in PromptResolver.Available())
            {
                var category = string.IsNullOrWhiteSpace(p.Category) ? "" : p.Category + "  –  ";
                _promptPick.Items.Add(new PromptChoice
                {
                    Path = p.RelativePath,
                    Display = category + p.Name,
                    Content = p.Content
                });
            }

            var match = _promptPick.Items.Cast<PromptChoice>()
                .FirstOrDefault(c => string.Equals(c.Path, selectedPath, StringComparison.OrdinalIgnoreCase));

            _promptPick.SelectedItem = match ?? _promptPick.Items[0];
            UpdatePromptDisplay();
        }

        private string SelectedPromptPath()
        {
            return (_promptPick.SelectedItem as PromptChoice)?.Path ?? PromptResolver.InlineInstructions;
        }

        private void OnPromptPicked(object sender, EventArgs e)
        {
            UpdatePromptDisplay();
        }

        /// <summary>
        /// Opens the prompt editor on whichever prompt is currently selected, and
        /// re-reads the library when it closes so a prompt written or renamed in
        /// there appears in the dropdown straight away.
        ///
        /// Run as a separate process rather than a form of our own: the editor is
        /// shared with the Trados plugin, and hosting a second WinForms window
        /// inside memoQ's UI thread means its bugs become memoQ's bugs. It also
        /// keeps the add-in free of the editor's code entirely.
        ///
        /// It does NOT block this dialog, and must not. An earlier version set
        /// Enabled = false and span on Application.DoEvents until the editor
        /// exited, so that nobody could change the selected prompt while editing
        /// one. That made the whole of memoQ look hung: a disabled window still
        /// pumps messages, so Windows reports the application as responding and
        /// says nothing about "not responding" while every click is ignored — and
        /// when the editor opened behind memoQ, as it does, there was nothing on
        /// screen to explain why. A stale dropdown is cheaper than a host the user
        /// has to kill, so the list is re-read when the editor exits and whenever
        /// this dialog is activated with an editor open.
        /// </summary>
        private void OnEditPrompts(object sender, EventArgs e)
        {
            var exe = Path.Combine(
                Path.GetDirectoryName(typeof(OptionsForm).Assembly.Location) ?? "",
                "Supervertaler.PromptEditor.exe");

            if (!File.Exists(exe))
            {
                MessageBox.Show(this,
                    "The prompt editor is not installed next to the add-in.\r\n\r\nExpected:\r\n" + exe,
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // One editor at a time. Two windows over one folder of unlocked files
            // is how an edit in the first gets overwritten by a save in the second,
            // and a user who clicks Edit again means "show me the one I opened".
            using (var already = FindRunningEditor())
            {
                if (already != null) { BringEditorToFront(already); return; }
            }

            var selected = _promptPick.SelectedItem as PromptChoice;

            try
            {
                var process = Process.Start(new ProcessStartInfo(exe)
                {
                    Arguments = selected != null && !string.IsNullOrEmpty(selected.Path)
                        ? "\"" + selected.Path + "\""
                        : "",
                    UseShellExecute = false
                });

                if (process == null) return;

                process.EnableRaisingEvents = true;
                process.Exited += OnPromptEditorExited;
            }
            catch (Exception ex)
            {
                PluginLog.Write("Could not start the prompt editor", ex);
                MessageBox.Show(this, "Could not start the prompt editor.\r\n\r\n" + ex.Message,
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Runs on a thread-pool thread when the editor closes. Everything is
        /// wrapped: an exception escaping here takes memoQ down with it, not just
        /// this dialog. By now the dialog may be closed, in which case there is
        /// nothing to refresh and the Process object is simply released — the
        /// handle would leak otherwise, every time the editor is opened.
        /// </summary>
        private void OnPromptEditorExited(object sender, EventArgs e)
        {
            var process = sender as Process;
            try
            {
                if (process != null) process.Exited -= OnPromptEditorExited;
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(RefreshPromptsFromDisk));
            }
            catch (Exception ex) { PluginLog.Write("Prompt editor exit handler", ex); }
            finally { if (process != null) process.Dispose(); }
        }

        /// <summary>
        /// Picks up prompts written while the editor is still open. Only when one
        /// is actually running: re-reading the library on every activation would
        /// put a directory scan behind every focus change.
        /// </summary>
        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            using (var editor = FindRunningEditor())
            {
                if (editor != null) RefreshPromptsFromDisk();
            }
        }

        /// <summary>Re-reads the library, keeping the selection if it survived.</summary>
        private void RefreshPromptsFromDisk()
        {
            try
            {
                PromptResolver.Invalidate();
                PopulatePrompts(SelectedPromptPath());
            }
            catch (Exception ex) { PluginLog.Write("Refreshing the prompt list", ex); }
        }

        /// <summary>The running editor, or null. The caller disposes what it gets.</summary>
        private static Process FindRunningEditor()
        {
            Process found = null;
            foreach (var p in Process.GetProcessesByName("Supervertaler.PromptEditor"))
            {
                if (found == null)
                {
                    try { if (!p.HasExited) { found = p; continue; } } catch { }
                }
                p.Dispose();
            }
            return found;
        }

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        private const int SW_RESTORE = 9;

        /// <summary>
        /// Raises the editor the user already has open. Without this, clicking Edit
        /// a second time appears to do nothing when the editor is behind memoQ.
        /// </summary>
        private static void BringEditorToFront(Process editor)
        {
            try
            {
                editor.Refresh();
                var handle = editor.MainWindowHandle;
                if (handle == IntPtr.Zero) return;
                ShowWindow(handle, SW_RESTORE);
                SetForegroundWindow(handle);
            }
            catch (Exception ex) { PluginLog.Write("Raising the prompt editor window", ex); }
        }

        /// <summary>
        /// Shows the selected prompt's text read-only, or hands the box back when
        /// the inline instructions are chosen.
        ///
        /// Read-only on purpose: the library file is the original, and letting
        /// someone edit a copy here that silently does nothing would be worse than
        /// not offering it. Editing happens where the prompt lives.
        /// </summary>
        private void UpdatePromptDisplay()
        {
            var choice = _promptPick.SelectedItem as PromptChoice;

            if (choice == null || string.IsNullOrEmpty(choice.Path))
            {
                _systemPrompt.ReadOnly = false;
                _systemPrompt.BackColor = SystemColors.Window;
                _systemPrompt.Text = _inlineInstructions;
                return;
            }

            // Remember what was typed, so switching back does not lose it.
            if (!_systemPrompt.ReadOnly) _inlineInstructions = _systemPrompt.Text;

            _systemPrompt.ReadOnly = true;
            _systemPrompt.BackColor = SystemColors.Control;
            _systemPrompt.Text = NormaliseForDisplay(choice.Content);
        }

        private string _inlineInstructions = "";

        /// <summary>
        /// CRLF for the Instructions box. A multiline TextBox does not treat a
        /// bare LF as a line break, and prompt files — Markdown written on any
        /// platform, plus settings that XML has normalised — routinely arrive
        /// LF-only, which renders as one run-on paragraph.
        /// </summary>
        private static string NormaliseForDisplay(string text)
        {
            return (text ?? string.Empty).Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        /// <summary>
        /// The model id, kept apart from what the combo displays: the list shows a
        /// name and a verdict, and it is the id that goes to the provider.
        /// </summary>
        private string _modelId = "";

        /// <summary>Set while <see cref="LoadFrom"/> populates the controls.</summary>
        private bool _loading;

        private string CurrentProvider => (_provider.SelectedItem as string) ?? LlmProviders.Anthropic;

        /// <summary>The provider this dialog opened on. memoQ’s own stored key belongs
        /// to that one and to no other, so it is offered nowhere else.</summary>
        private string _loadedProvider = "";

        /// <summary>The provider the key box is currently showing a key for.</summary>
        private string _lastProvider = "";

        /// <summary>
        /// Keys typed here, by provider, for as long as this dialog is open. Only
        /// the current provider’s key is saved on OK - this exists so that looking
        /// at another provider and coming back does not silently discard what was
        /// half-typed.
        /// </summary>
        private readonly Dictionary<string, string> _typedKeys =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The API key box follows the provider. It used to be filled once, at
        /// load, for whichever provider the dialog opened on - so switching to
        /// OpenAI and pressing Fetch list sent an Anthropic key to OpenAI and got
        /// back a 401 blaming the key rather than the mix-up. Test connection had
        /// the same fault, more expensively, because it fails after the request.
        /// </summary>
        private void ShowKeyFor(string provider)
        {
            string typed;
            if (_typedKeys.TryGetValue(provider, out typed)) _apiKey.Text = typed;
            else _apiKey.Text = ApiKeys.Resolve(provider, ResourceKeyFor(provider)).Key;

            ShowKeyShape();
        }

        /// <summary>
        /// Whether the key in the box looks like one for the chosen provider, or,
        /// for a provider that can do without one, that it can.
        /// </summary>
        private void ShowKeyShape()
        {
            if (_apiKeyNote == null) return;

            // An empty box over a key that cannot be read here says so, in core's
            // words; pasting a key in its place is what the note asks for.
            var typed = _apiKey.Text.Trim();
            var problem = ApiKeys.CheckShape(CurrentProvider, typed)
                ?? (typed.Length == 0 ? KeyProblem(CurrentProvider) : null);
            _apiKeyNote.ForeColor = problem != null ? Color.Firebrick : SystemColors.GrayText;
            _apiKeyNote.Text = problem ?? ProviderText.KeyNote(CurrentProvider);
        }

        /// <summary>
        /// Parallel requests for the cloud providers and for a server of the
        /// translator's own, kept apart. One box shows whichever applies to the
        /// provider chosen, so choosing Ollama shows Ollama's value and going
        /// back to Anthropic shows Anthropic's again - nothing to remember to
        /// undo, which the single value it replaced required.
        /// </summary>
        private int _cloudParallel = 4;
        private int _localParallel = 1;

        /// <summary>
        /// Which of the two the box is showing. Kept rather than worked out again,
        /// because by the time the value is parked the provider or model has
        /// already changed to the one it is NOT for.
        /// </summary>
        private bool _parallelShowsLocal;

        /// <summary>Parks the box's value with the kind it was showing.</summary>
        private void KeepParallel()
        {
            if (_parallelShowsLocal) _localParallel = (int)_maxParallel.Value;
            else _cloudParallel = (int)_maxParallel.Value;
        }

        /// <summary>
        /// Shows the value for the provider and model chosen. An Ollama cloud
        /// model takes the cloud's (<see cref="LlmProviders.RunsLocally"/>).
        /// </summary>
        private void ShowParallel()
        {
            _parallelShowsLocal = LlmProviders.RunsLocally(CurrentProvider, ChosenModelId());
            _maxParallel.Value = _parallelShowsLocal ? _localParallel : _cloudParallel;
        }

        /// <summary>
        /// A model picked or typed can move the box from one value to the other -
        /// "qwen2.5:7b" to "gpt-oss:20b-cloud" - so park the one shown first.
        /// </summary>
        private void FollowParallel()
        {
            if (LlmProviders.RunsLocally(CurrentProvider, ChosenModelId()) == _parallelShowsLocal) return;
            KeepParallel();
            ShowParallel();
        }

        /// <summary>
        /// Puts the cloud warning in the model note while an Ollama cloud model is
        /// chosen, and returns whether it did. Otherwise leaves the note to say
        /// what it was saying, unless that was the warning itself.
        /// </summary>
        private bool ShowCloudWarning()
        {
            if (_modelNote == null) return false;

            if (LlmProviders.IsOllamaCloudModel(CurrentProvider, ChosenModelId()))
            {
                _modelNote.ForeColor = Color.Firebrick;
                _modelNote.Text = ProviderText.CloudWarning;
                return true;
            }

            if (_modelNote.Text == ProviderText.CloudWarning) ShowModelStatus();
            return false;
        }

        /// <summary>
        /// The fields that mean something only for some providers. The endpoint
        /// is greyed out for Anthropic, OpenAI and Google because their requests
        /// go to their own servers whatever it says - it used to be open for all
        /// of them, with a hint promising a local model, and was ignored. The key
        /// box is greyed out for Ollama, which is never sent one.
        /// </summary>
        private void ShowForProvider()
        {
            var provider = CurrentProvider;

            _endpoint.Enabled = LlmProviders.TakesEndpoint(provider);
            _endpointHint.Text = ProviderText.EndpointHint(provider);

            var ollama = string.Equals(provider, LlmProviders.Ollama, StringComparison.OrdinalIgnoreCase);
            _apiKey.Enabled = !ollama;
            if (ollama) _apiKey.Text = string.Empty;

            ShowWholeDocumentState();
            ShowKeyShape();
        }

        /// <summary>
        /// The long-document box means something only while the document is sent
        /// at all, and never for a local model, which gets no document. Greyed out,
        /// not cleared: the choice comes back with the provider.
        /// </summary>
        private void ShowWholeDocumentState()
        {
            _sendWholeDocument.Enabled = _useDocumentContext.Checked && !LlmProviders.TakesEndpoint(CurrentProvider);
        }

        /// <summary>
        /// Keeps what was typed for the provider being left. Compared against what
        /// that provider would have inherited, so a box merely showing an
        /// inherited key is not recorded as an override - which would pin a copy
        /// and stop the shared file being the one place to rotate it.
        /// </summary>
        private void RememberTypedKey()
        {
            if (string.IsNullOrEmpty(_lastProvider)) return;

            var shown = _apiKey.Text.Trim();
            var inherited = ApiKeys.Resolve(_lastProvider, ResourceKeyFor(_lastProvider)).Key;

            if (string.Equals(shown, inherited, StringComparison.Ordinal)) _typedKeys.Remove(_lastProvider);
            else _typedKeys[_lastProvider] = shown;
        }

        /// <summary>
        /// Writes every key this dialog touched into the shared file, where Trados,
        /// memoQ and Sidekick all read it. One file, one key per provider: the
        /// point of the exercise is that a key pasted anywhere works everywhere.
        ///
        /// <para>memoQ’s own <c>apikey</c> is cleared once the file has the key,
        /// so there is no second copy left to go stale - but only once, and only
        /// when the write succeeded.</para>
        /// </summary>
        private void SaveKeys()
        {
            RememberTypedKey();

            var wrote = true;
            foreach (var entry in _typedKeys)
                if (!ApiKeys.Remember(entry.Key, entry.Value)) wrote = false;

            // The box as it stands, whether typed or inherited. Saving an
            // inherited key is not a copy any more: it is the same file it came
            // from, and on a fresh install it is how memoQ’s stored key gets in.
            if (!ApiKeys.Remember(CurrentProvider, _apiKey.Text.Trim())) wrote = false;

            if (wrote) SharedSettings.ApiKey = string.Empty;
        }

        /// <summary>memoQ’s stored key, for the provider it was stored against only.</summary>
        private string ResourceKeyFor(string provider)
        {
            return string.Equals(provider, _loadedProvider, StringComparison.OrdinalIgnoreCase)
                ? _resourceApiKey
                : null;
        }

        /// <summary>
        /// Fills the dropdown from what is already known - the short list, plus the
        /// last fetch when the tick box asks for it. Never goes to the network, so
        /// opening this dialog costs nothing and sends no key anywhere.
        /// </summary>
        private void ShowModels()
        {
            var provider = CurrentProvider;
            var entries = ModelCatalog.Entries(provider, _showAllModels.Checked);

            var wanted = _modelId;

            _model.BeginUpdate();
            _model.Items.Clear();
            foreach (var entry in entries) _model.Items.Add(entry);
            _model.EndUpdate();

            // Re-select what is configured, or leave it in the box when neither
            // list carries it - which is normal for a gateway. With nothing
            // configured at all, the provider's default is the answer - not the
            // list's first entry, which is the most capable and, for OpenAI, the
            // most expensive.
            var match = entries.FirstOrDefault(e =>
                string.Equals(e.Id, wanted, StringComparison.OrdinalIgnoreCase));

            if (match == null && string.IsNullOrWhiteSpace(wanted))
            {
                var preferred = ModelCatalog.DefaultModelId(provider);
                match = entries.FirstOrDefault(e => string.Equals(e.Id, preferred, StringComparison.OrdinalIgnoreCase))
                        ?? entries.FirstOrDefault();
            }

            if (match != null)
            {
                _model.SelectedItem = match;
                _modelId = match.Id;
            }
            else
            {
                _model.Text = wanted;
                _modelId = wanted;
            }

            _fetchModels.Enabled = ModelCatalog.CanFetch(provider);

            if (!ShowCloudWarning()) ShowModelStatus();
        }

        /// <summary>What the model note says when there is no warning to give.</summary>
        private void ShowModelStatus()
        {
            var provider = CurrentProvider;
            _modelNote.ForeColor = SystemColors.GrayText;

            var extra = ModelCatalog.ExtraCount(provider);
            var on = ModelCatalog.FetchedOn(provider);

            if (on == null)
                _modelNote.Text = ProviderText.ModelNote(provider)
                    ?? "The models worth recommending. Fetch list asks the provider for the rest.";
            else if (extra == 0)
                _modelNote.Text = "Provider list fetched " + on + "; nothing in it beyond the short list.";
            else
                _modelNote.Text = "Provider list fetched " + on + "; " + extra
                    + (extra == 1 ? " model" : " models") + " beyond the short list.";
        }

        /// <summary>
        /// The id to send to the provider. A picked row is matched back to its id;
        /// anything else is taken literally, which is how a gateway is entered.
        /// </summary>
        private string ChosenModelId()
        {
            var typed = (_model.Text ?? string.Empty).Trim();

            // Trimmed on both sides: the text is, so a label with a space at
            // either end would otherwise never match, and its label would be
            // sent as the model's name.
            foreach (var item in _model.Items)
            {
                if (item is ModelCatalog.Entry entry
                    && string.Equals(entry.ToString().Trim(), typed, StringComparison.Ordinal))
                    return entry.Id;
            }

            return typed;
        }

        /// <summary>
        /// The key this dialog would translate with, typed or inherited. A stored
        /// key this computer cannot unlock throws with core's note instead of being
        /// sent blank, which the provider would answer as a wrong key; Test
        /// connection and Fetch list both show the message.
        /// </summary>
        private string ApiKeyInUse()
        {
            var typed = _apiKey.Text.Trim();
            if (typed.Length > 0) return typed;

            var resolved = ApiKeys.Resolve(CurrentProvider, ResourceKeyFor(CurrentProvider));
            if (resolved.Problem != null)
                throw new InvalidOperationException(ApiKeys.UnreadableNote(CurrentProvider) ?? resolved.Problem);
            return resolved.Key;
        }

        /// <summary>The key box is empty because the shared key cannot be read here.</summary>
        private bool EmptyOverUnreadable()
        {
            return _apiKey.Text.Trim().Length == 0 && _unreadable.ContainsKey(CurrentProvider);
        }

        /// <summary>
        /// Asks the provider for its own list. Explicit rather than automatic: the
        /// short list is what the dialog shows, so fetching is the act of saying
        /// "show me the rest" - and it ticks the box, because that is what the
        /// click meant.
        /// </summary>
        private async void OnFetchModelsClicked(object sender, EventArgs e)
        {
            var provider = CurrentProvider;

            _fetchModels.Enabled = false;
            _modelNote.ForeColor = SystemColors.GrayText;
            _modelNote.Text = "Asking " + provider + " for its model list\u2026";

            try
            {
                var fetched = await ModelCatalog
                    .FetchAsync(provider, ApiKeyInUse(), _endpoint.Text.Trim(), CancellationToken.None)
                    .ConfigureAwait(true);

                if (IsDisposed) return;

                if (fetched == null)
                {
                    _modelNote.Text = "No API key is set, so there is nobody to ask.";
                    return;
                }

                var extra = ModelCatalog.ExtraCount(provider);

                // A click on this button means "show me". Ticking the box
                // repopulates by itself, so only populate here when it was on.
                if (extra > 0 && !_showAllModels.Checked) _showAllModels.Checked = true;
                else ShowModels();

                // A cloud model still chosen keeps its warning over the count.
                if (ShowCloudWarning()) return;

                _modelNote.ForeColor = SystemColors.GrayText;
                _modelNote.Text = provider + ": " + fetched.Count + " models"
                    + (extra > 0
                        ? ", " + extra + " beyond the short list."
                        : ", none beyond the short list.");
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;

                // The dropdown still holds the short list, so this is a note
                // rather than a dialog: nothing anyone was doing is lost.
                PluginLog.Write("Could not list models for " + provider, ex);
                _modelNote.ForeColor = Color.Firebrick;
                _modelNote.Text = "Could not list models: " + ex.Message;
            }
            finally
            {
                if (!IsDisposed) _fetchModels.Enabled = ModelCatalog.CanFetch(provider);
            }
        }

        private void OnOkClicked(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_model.Text))
            {
                MessageBox.Show(this, "Enter a model name.", "Supervertaler",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                return;
            }

            // Written to the shared file as well as into the blob memoQ persists.
            // The shared copy is what the plugin and the prompt editor read; the
            // blob is kept in step so that an older build, or a copy of this
            // resource opened somewhere else, still finds sensible values.
            SharedSettings.Provider = (_provider.SelectedItem as string) ?? LlmProviders.Anthropic;
            SharedSettings.Model = ChosenModelId();
            SharedSettings.Endpoint = _endpoint.Text.Trim();
            SharedSettings.PromptPath = SelectedPromptPath();
            MemoryBankPicker.Save(MemoryBankPicker.Chosen(_memoryBank));
            KeepParallel();
            SharedSettings.Parallel = _cloudParallel;
            SharedSettings.LocalParallel = _localParallel;
            SharedSettings.BatchSize = (int)_batchSize.Value;
            SharedSettings.UseTerminologyContext = _useTerminology.Checked;
            SharedSettings.UseDocumentContext = _useDocumentContext.Checked;
            SharedSettings.SendWholeDocument = _sendWholeDocument.Checked;
            SharedSettings.SendMemoryBank = _sendMemoryBank.Checked;
            SharedSettings.KeepRepetitionsConsistent = _keepRepetitions.Checked;
            SharedSettings.BridgeMode = _bridgeMode.Checked;
            SharedSettings.QuickTermHotkey = _quickTerm.Checked;
            SharedSettings.ShowAllModels = _showAllModels.Checked;
            SharedSettings.WriteInstructions(_systemPrompt.ReadOnly ? _inlineInstructions : _systemPrompt.Text);

            SaveKeys();

            Result = Collect();
        }

        private async void OnTestClicked(object sender, EventArgs e)
        {
            _test.Enabled = false;
            _status.ForeColor = SystemColors.GrayText;
            _status.Text = "Contacting the provider…";

            try
            {
                // What is on screen, saved or not - which is what someone pressing
                // this button is asking about. It used to go through an engine
                // context, and a context lays the shared settings file over what
                // it is given, so the test quietly tried the SAVED provider and
                // model: choose another, press Test, and the old one answered
                // "OK". With local models that would have meant a sentence sent
                // to Anthropic by someone who had just chosen Ollama. It also
                // recorded the test sentence as a captured segment.
                var general = new SupervertalerGeneralSettings
                {
                    Provider = CurrentProvider,
                    Model = ChosenModelId(),
                    Endpoint = _endpoint.Text.Trim(),
                    MaxParallelRequests = (int)_maxParallel.Value
                };

                // A real round trip, not a ping: translating one short sentence
                // exercises the key, the model name, the endpoint and the response
                // shape together, which is what actually goes wrong.
                const string ask = "Translate into Dutch. Reply with the translation only.\n\nThe quick brown fox.";

                string text;
                using (var client = LlmProviders.CreateClient(general.Provider, general.Model, ApiKeyInUse(), general.Endpoint))
                {
                    text = await LocalServer.AskAsync(general, client,
                            ct => client.SendPromptAsync(ask, cancellationToken: ct), ask, null, CancellationToken.None)
                        .ConfigureAwait(true);
                }

                text = (text ?? string.Empty).Trim();
                if (text.Length == 0) throw new InvalidOperationException("The model answered with nothing.");

                if (IsDisposed) return;
                _status.ForeColor = Color.FromArgb(0, 120, 40);
                _status.Text = "OK – " + (text.Length > 40 ? text.Substring(0, 40) + "…" : text);
            }
            catch (Exception ex)
            {
                PluginLog.Write("Test connection failed", ex);
                if (IsDisposed) return;
                _status.ForeColor = Color.Firebrick;
                _status.Text = ex.Message.Length > 140 ? ex.Message.Substring(0, 140) + "…" : ex.Message;
            }
            finally
            {
                if (!IsDisposed) _test.Enabled = true;
            }
        }
    }
}
