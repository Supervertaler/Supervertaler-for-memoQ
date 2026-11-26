using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Supervertaler.Core;
using Supervertaler.Core.Models;
using Supervertaler.MemoQ.Core;
using Supervertaler.MemoQ.Settings;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// Supervertaler Chat for memoQ (docs/design/memoq-chat-window.md): a panel
    /// that lives in the editor window (MainForm lays it out beside the prompt or
    /// as a tab, by the window's width) and can be popped out into a small window
    /// of its own (<see cref="ChatPopout"/>). Saved conversations (shown with
    /// ☰ Chats), a model choice per conversation, Markdown replies with Copy,
    /// Stop and Retry, and the cost of each reply.
    ///
    /// <para>State kept here, and why each piece is needed: the open conversation's
    /// folder and its messages (what is on screen and what the next question is
    /// sent with); the request in flight (so Stop can cancel it); the cost since
    /// the window opened (shown under the box). Everything else is read from disk
    /// through <see cref="ChatStore"/> when needed.</para>
    ///
    /// <para>Scale: designed for conversations of 10,000 messages and folders of
    /// thousands of conversations. Only the newest <see cref="PageSize"/> messages
    /// are drawn (older ones on request), only the last <see cref="WindowSize"/>
    /// are sent, and the list reads <see cref="ListPage"/> conversations at a time.</para>
    /// </summary>
    internal sealed class ChatPanel : UserControl
    {
        /// <summary>Messages sent with each question, as in the Trados chat (10–13 there).</summary>
        internal const int WindowSize = 12;
        private const int PageSize = 50;
        private const int ListPage = 200;

        private const string SystemPrompt =
            "You are Supervertaler Chat, an assistant for a professional translator who works in memoQ. " +
            "Help with terminology, wording, style, research and anything else about their translation work. " +
            "When asked for term or wording options, give several, say briefly how they differ and which you would pick. " +
            "Be concise. Format answers in Markdown (bold, lists, tables, code blocks) where it helps reading.";

        private const string Hint = "Enter sends · Shift+Enter starts a new line · Esc stops a reply";

        private readonly ListBox _list = new ListBox();
        private readonly ComboBox _provider = new ComboBox();
        private readonly ComboBox _model = new ComboBox();
        private readonly CheckBox _onTop = new CheckBox();
        private readonly FlowLayoutPanel _flow = new FlowLayoutPanel();
        private readonly TextBox _input = new TextBox();
        private readonly Button _send = new Button();
        private readonly Label _status = new Label();
        private readonly Button _newChat = new Button();
        private readonly Button _chatsToggle = new Button();
        private readonly Button _popOut = new Button();
        private readonly Button _attach = new Button();
        private readonly FlowLayoutPanel _attachStrip = new FlowLayoutPanel();
        private readonly ToolTip _tips = new ToolTip();

        /// <summary>Pictures waiting under the box, sent with the next message.</summary>
        private readonly List<ImageAttachment> _pending = new List<ImageAttachment>();
        private SplitContainer _split;

        private string _currentDir;
        private List<ChatMessage> _messages = new List<ChatMessage>();
        private int _shownFrom;
        private CancellationTokenSource _cts;
        private bool _userStopped;
        private decimal _sessionCost;
        private bool _fillingModels;
        private bool _poppedOut;

        internal static string ChatsDir => Path.Combine(SupervertalerPaths.Root, "memoq", "chats");

        /// <summary>The ⧉ button: the host pops the panel out, or puts it back.</summary>
        internal event EventHandler PopOutClicked;

        public ChatPanel()
        {
            Font = Ui.Default;
            BackColor = Ui.Chrome;

            BuildLayout();
            FillProviders();
            SelectModel(SharedSettings.ProviderOr(LlmProviders.Anthropic), SharedSettings.ModelOr(""));
            RefreshList(null);
            ShowEmpty();
        }

        /// <summary>
        /// Set by the host: true while the panel is in its own window. The button
        /// then reads "Put back", and "Keep on top" appears (it belongs to a small
        /// window beside memoQ, not to the editor).
        /// </summary>
        internal bool PoppedOut
        {
            get { return _poppedOut; }
            set
            {
                _poppedOut = value;
                _popOut.Text = value ? "⇲ Put back" : "⧉ Pop out";
                _onTop.Visible = value;
                if (!value) _onTop.Checked = false;
            }
        }

        /// <summary>Puts the cursor in the box, for when the host switches to the chat.</summary>
        internal void FocusInput()
        {
            if (_input.CanFocus) _input.Focus();
        }

        // ───────────────────────────── layout ─────────────────────────────

        private void BuildLayout()
        {
            _split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                FixedPanel = FixedPanel.Panel1,
                BackColor = Ui.Chrome,
                // Hidden until ☰ Chats is clicked: in the narrow layout the list
                // would leave too little room for the conversation itself.
                Panel1Collapsed = true
            };
            Controls.Add(_split);

            // Left: saved conversations.
            _list.Dock = DockStyle.Fill;
            _list.IntegralHeight = false;
            _list.BorderStyle = BorderStyle.None;
            _list.SelectedIndexChanged += (s, e) => OnListSelected();
            var listMenu = new ContextMenuStrip();
            listMenu.Items.Add("Rename…", null, (s, e) => RenameSelected());
            listMenu.Items.Add("Delete (to the Recycle Bin)", null, (s, e) => DeleteSelected());
            listMenu.Items.Add(new ToolStripSeparator());
            listMenu.Items.Add("Open folder", null, (s, e) => OpenSelectedFolder());
            listMenu.Opening += (s, e) => { if (!(_list.SelectedItem is ListRow) || Busy) e.Cancel = true; };
            _list.ContextMenuStrip = listMenu;
            _list.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var i = _list.IndexFromPoint(e.Location);
                if (i >= 0 && !Busy) _list.SelectedIndex = i;
            };
            _split.Panel1.Padding = new Padding(6, 6, 0, 6);
            _split.Panel1.Controls.Add(_list);

            // Right: buttons, model, conversation, input, status.
            var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, BackColor = SystemColors.Window };
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _split.Panel2.Controls.Add(right);

            var top = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Padding = new Padding(6, 6, 6, 0), BackColor = Ui.Chrome };
            _chatsToggle.Text = "☰ Chats";
            _chatsToggle.AutoSize = true;
            _chatsToggle.Click += (s, e) => ToggleList();
            _newChat.Text = "+ New chat";
            _newChat.AutoSize = true;
            _newChat.Click += (s, e) => NewChat();
            _popOut.Text = "⧉ Pop out";
            _popOut.AutoSize = true;
            _popOut.Click += (s, e) => PopOutClicked?.Invoke(this, EventArgs.Empty);
            _onTop.Text = "Keep on top";
            _onTop.AutoSize = true;
            _onTop.Visible = false;
            _onTop.Margin = new Padding(8, 7, 0, 0);
            _onTop.CheckedChanged += (s, e) => { var f = FindForm(); if (f != null && _poppedOut) f.TopMost = _onTop.Checked; };
            top.Controls.AddRange(new Control[] { _chatsToggle, _newChat, _popOut, _onTop });
            right.Controls.Add(top, 0, 0);

            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Padding = new Padding(6, 2, 6, 4), BackColor = Ui.Chrome };
            bar.Controls.Add(new Label { Text = "Model:", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });
            _provider.DropDownStyle = ComboBoxStyle.DropDownList;
            _provider.Width = 130;
            _provider.SelectedIndexChanged += (s, e) => { if (!_fillingModels) OnProviderChanged(); };
            _model.DropDownStyle = ComboBoxStyle.DropDown;
            _model.Width = 230;
            _model.DropDownWidth = 520;
            _model.SelectedIndexChanged += (s, e) => { if (!_fillingModels) SaveModelChoice(); };
            _model.Leave += (s, e) => { if (!_fillingModels) SaveModelChoice(); };
            bar.Controls.AddRange(new Control[] { _provider, _model });
            right.Controls.Add(bar, 0, 1);

            _flow.Dock = DockStyle.Fill;
            _flow.AutoScroll = true;
            _flow.FlowDirection = FlowDirection.TopDown;
            _flow.WrapContents = false;
            _flow.BackColor = SystemColors.Window;
            _flow.Padding = new Padding(8, 8, 8, 8);
            _flow.Resize += (s, e) => FitBlocks();
            right.Controls.Add(_flow, 0, 2);

            var inputRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, AutoSize = true, Padding = new Padding(6, 4, 6, 0), BackColor = Ui.Chrome };
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            inputRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inputRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _attachStrip.AutoSize = true;
            _attachStrip.WrapContents = true;
            _attachStrip.Dock = DockStyle.Fill;
            _attachStrip.Visible = false;
            _attachStrip.Margin = new Padding(0, 0, 0, 4);
            _attachStrip.BackColor = Ui.Chrome;
            _input.Multiline = true;
            _input.AcceptsReturn = true;
            _input.ScrollBars = ScrollBars.Vertical;
            _input.Height = 72;
            _input.Dock = DockStyle.Fill;
            _input.KeyDown += OnInputKeyDown;
            _send.Text = "Send";
            _send.Width = 72;
            _send.Height = 32;
            _send.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _send.Click += (s, e) => { if (Busy) Stop(); else SendTyped(); };
            _attach.Text = "📎 Image";
            _attach.AutoSize = true;
            _attach.Margin = new Padding(3, 4, 0, 0);
            _attach.Click += (s, e) => ChooseImages();
            _tips.SetToolTip(_attach, "Attach pictures. You can also paste one (Ctrl+V) or drop picture files here.");
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Ui.Chrome };
            buttons.Controls.Add(_send);
            buttons.Controls.Add(_attach);
            inputRow.Controls.Add(_attachStrip, 0, 0);
            inputRow.SetColumnSpan(_attachStrip, 2);
            inputRow.Controls.Add(_input, 0, 1);
            inputRow.Controls.Add(buttons, 1, 1);
            right.Controls.Add(inputRow, 0, 3);

            _status.Dock = DockStyle.Fill;
            _status.AutoSize = true;
            _status.Padding = new Padding(8, 4, 8, 6);
            _status.ForeColor = SystemColors.GrayText;
            _status.BackColor = Ui.Chrome;
            _status.Text = Hint;
            right.Controls.Add(_status, 0, 4);

            foreach (var target in new Control[] { _flow, _input, _attachStrip })
            {
                target.AllowDrop = true;
                target.DragEnter += OnDragEnter;
                target.DragDrop += OnDragDrop;
            }
        }

        private void ToggleList()
        {
            _split.Panel1Collapsed = !_split.Panel1Collapsed;
            if (!_split.Panel1Collapsed)
            {
                // A third of the panel, between 160 and 260 logical pixels.
                var scale = DeviceDpi / 96f;
                _split.SplitterDistance = (int)Math.Max(160 * scale, Math.Min(260 * scale, _split.Width / 3f));
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && Busy) { Stop(); return true; }
            if (keyData == (Keys.Control | Keys.N) && !Busy) { NewChat(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void Dispose(bool disposing)
        {
            // A reply still on its way is abandoned when the editor closes; the
            // question stays saved and shows "Not answered" next time.
            if (disposing) { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } }
            base.Dispose(disposing);
        }

        private void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if ((e.Control && e.KeyCode == Keys.V) || (e.Shift && e.KeyCode == Keys.Insert))
            {
                if (PasteImages()) e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                if (!Busy) SendTyped();
            }
        }

        private void Status(string text, bool problem = false)
        {
            _status.Text = text;
            _status.ForeColor = problem ? Ui.Accent : SystemColors.GrayText;
        }

        // ──────────────────────────── models ─────────────────────────────

        private void FillProviders()
        {
            _fillingModels = true;
            try
            {
                _provider.Items.Clear();
                foreach (var p in LlmProviders.All) _provider.Items.Add(p);
            }
            finally { _fillingModels = false; }
        }

        /// <summary>Shows a provider and model; an unknown provider falls back to Anthropic.</summary>
        private void SelectModel(string provider, string model)
        {
            _fillingModels = true;
            try
            {
                var i = Array.FindIndex(LlmProviders.All, p => string.Equals(p, provider, StringComparison.OrdinalIgnoreCase));
                _provider.SelectedIndex = i >= 0 ? i : 0;
                FillModels();
                var id = string.IsNullOrWhiteSpace(model) ? ModelCatalog.DefaultModelId(CurrentProvider) : model.Trim();
                var entry = _model.Items.OfType<ModelCatalog.Entry>().FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                if (entry != null) _model.SelectedItem = entry;
                else _model.Text = id ?? "";
            }
            finally { _fillingModels = false; }
        }

        private void FillModels()
        {
            _model.Items.Clear();
            foreach (var m in ModelCatalog.Entries(CurrentProvider, showAll: false)) _model.Items.Add(m);
        }

        private string CurrentProvider => _provider.SelectedItem as string ?? LlmProviders.Anthropic;

        private string CurrentModel =>
            (_model.SelectedItem as ModelCatalog.Entry)?.Id
            ?? _model.Items.OfType<ModelCatalog.Entry>().FirstOrDefault(m => m.ToString() == _model.Text)?.Id
            ?? (_model.Text ?? "").Trim();

        private void OnProviderChanged()
        {
            SelectModel(CurrentProvider, null);
            SaveModelChoice();
        }

        /// <summary>The model belongs to the conversation: a chat reopened later talks to the same one.</summary>
        private void SaveModelChoice()
        {
            if (_currentDir == null) return;
            try
            {
                var info = ChatStore.ReadInfo(_currentDir);
                if (info.Provider == CurrentProvider && info.Model == CurrentModel) return;
                info.Provider = CurrentProvider;
                info.Model = CurrentModel;
                ChatStore.WriteInfo(_currentDir, info);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Status("The model choice could not be saved: " + ex.Message, problem: true);
            }
        }

        // ───────────────────────── conversation list ─────────────────────────

        private sealed class OlderRow
        {
            public int Skip;
            public override string ToString() => "Show older chats…";
        }

        private bool _fillingList;

        private void RefreshList(string select)
        {
            _fillingList = true;
            try
            {
                _list.BeginUpdate();
                _list.Items.Clear();
                List<ChatSummary> rows;
                try { rows = ChatStore.List(ChatsDir, 0, ListPage); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    rows = new List<ChatSummary>();
                    Status("The saved chats could not be read: " + ex.Message, problem: true);
                }
                AddRows(rows, 0);
                if (select != null)
                    _list.SelectedItem = _list.Items.OfType<ListRow>().FirstOrDefault(r => string.Equals(r.Summary.Folder, select, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                _list.EndUpdate();
                _fillingList = false;
            }
        }

        private void AddRows(List<ChatSummary> rows, int skip)
        {
            foreach (var r in rows) _list.Items.Add(new ListRow(r));
            if (rows.Count == ListPage) _list.Items.Add(new OlderRow { Skip = skip + ListPage });
        }

        /// <summary>A list entry: shows the title, keeps the summary.</summary>
        private sealed class ListRow
        {
            public readonly ChatSummary Summary;
            public ListRow(ChatSummary s) { Summary = s; }
            public override string ToString() => Summary.Title;
        }

        private ChatSummary SelectedSummary => (_list.SelectedItem as ListRow)?.Summary;

        private void OnListSelected()
        {
            if (_fillingList) return;
            if (_list.SelectedItem is OlderRow older)
            {
                _fillingList = true;
                try
                {
                    _list.Items.Remove(older);
                    AddRows(ChatStore.List(ChatsDir, older.Skip, ListPage), older.Skip);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Status("The older chats could not be read: " + ex.Message, problem: true);
                }
                finally { _fillingList = false; }
                return;
            }
            var s = SelectedSummary;
            if (s == null || Busy || string.Equals(s.Folder, _currentDir, StringComparison.OrdinalIgnoreCase)) return;
            OpenConversation(s.Folder);
        }

        private void NewChat()
        {
            if (Busy) return;
            _currentDir = null;
            _messages = new List<ChatMessage>();
            _fillingList = true;
            try { _list.ClearSelected(); } finally { _fillingList = false; }
            SelectModel(SharedSettings.ProviderOr(LlmProviders.Anthropic), SharedSettings.ModelOr(""));
            ShowEmpty();
            _input.Focus();
        }

        private void OpenConversation(string dir)
        {
            int skipped;
            List<ChatMessage> loaded;
            try { loaded = ChatStore.Load(dir, out skipped); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Status("This chat could not be opened: " + ex.Message, problem: true);
                return;
            }
            _currentDir = dir;
            _messages = loaded;
            var info = ChatStore.ReadInfo(dir);
            SelectModel(info.Provider ?? SharedSettings.ProviderOr(LlmProviders.Anthropic), info.Model ?? SharedSettings.ModelOr(""));
            ShowMessages();
            Status(skipped > 0
                ? skipped + (skipped == 1 ? " damaged line was" : " damaged lines were") + " left out of this chat."
                : Hint, problem: skipped > 0);
            _input.Focus();
        }

        private void RenameSelected()
        {
            var s = SelectedSummary;
            if (s == null) return;
            using (var d = new TextInputDialog("Rename chat", "Name:", s.Title))
            {
                if (d.ShowDialog(FindForm()) != DialogResult.OK || string.IsNullOrWhiteSpace(d.Value)) return;
                try
                {
                    var info = ChatStore.ReadInfo(s.Folder);
                    info.Title = d.Value.Trim();
                    ChatStore.WriteInfo(s.Folder, info);
                    RefreshList(s.Folder);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Status("The chat could not be renamed: " + ex.Message, problem: true);
                }
            }
        }

        private void DeleteSelected()
        {
            var s = SelectedSummary;
            if (s == null || Busy) return;
            var answer = MessageBox.Show(FindForm(), "Move the chat “" + s.Title + "” to the Recycle Bin?", "Supervertaler Chat",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(s.Folder,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException)
            {
                Status("The chat could not be deleted: " + ex.Message, problem: true);
                return;
            }
            if (string.Equals(s.Folder, _currentDir, StringComparison.OrdinalIgnoreCase)) NewChat();
            RefreshList(_currentDir);
        }

        private void OpenSelectedFolder()
        {
            var s = SelectedSummary;
            if (s == null) return;
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + s.Folder + "\""); }
            catch (Exception ex) { Status("The folder could not be opened: " + ex.Message, problem: true); }
        }

        // ─────────────────────────── sending ────────────────────────────

        private bool Busy => _cts != null;

        private void SetBusy(bool busy)
        {
            _send.Text = busy ? "Stop" : "Send";
            _newChat.Enabled = !busy;
            _list.Enabled = !busy;
            _provider.Enabled = !busy;
            _model.Enabled = !busy;
        }

        private void Stop()
        {
            _userStopped = true;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        private void SendTyped()
        {
            var text = (_input.Text ?? "").Trim();
            if (text.Length == 0 && _pending.Count == 0) return;
            if (!CanSend(out var problem)) { Status(problem, problem: true); return; }

            // A picture on its own is a question too; the providers want some text with it.
            var content = text.Length > 0 ? text : (_pending.Count == 1 ? "[image]" : "[" + _pending.Count + " images]");
            var question = new ChatMessage
            {
                Role = ChatRole.User,
                Content = content,
                Images = _pending.Count > 0 ? _pending.ToList() : null,
                Timestamp = DateTime.Now
            };
            try
            {
                if (_currentDir == null)
                {
                    _currentDir = ChatStore.Create(ChatsDir,
                        new ChatInfo { Title = text.Length > 0 ? ChatStore.TitleFrom(text) : "Image", Provider = CurrentProvider, Model = CurrentModel },
                        DateTime.Now);
                    RefreshList(_currentDir);
                }
                // Saved before it is sent: a question is never lost to a failed call or a crash.
                ChatStore.Append(_currentDir, question);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Status("Your message could not be saved, so it was not sent: " + ex.Message, problem: true);
                return;
            }

            // Saved as files now: the bytes need not stay in memory for the rest of
            // the session (they are read back from disk when sent again).
            if (question.HasImages)
                foreach (var img in question.Images)
                    if (img.StoredFile != null) img.Data = null;
            _pending.Clear();
            RefreshStrip();

            _input.Clear();
            if (_messages.Count == 0) ClearBlocks();
            RemoveTransientBlocks();
            _messages.Add(question);
            AddBlock(new MessageBlock(question, this));
            ScrollToEnd();
            Answer();
        }

        private void Retry()
        {
            if (Busy || _messages.Count == 0 || _messages[_messages.Count - 1].Role != ChatRole.User) return;
            if (!CanSend(out var problem)) { Status(problem, problem: true); return; }
            RemoveTransientBlocks();
            Answer();
        }

        private bool CanSend(out string problem)
        {
            problem = null;
            if (!Licence.AiAllowed) { problem = Licence.PausedMessage; return false; }
            if (CurrentModel.Length == 0) { problem = "No model is chosen. Pick one above."; return false; }
            var key = ApiKeys.Resolve(CurrentProvider, null);
            if (key.Problem != null) { problem = key.Problem; return false; }
            if (LlmProviders.NeedsKey(CurrentProvider) && !key.HasKey)
            {
                problem = "No API key for " + CurrentProvider + ". Enter one in the prompt editor under Settings > Translation settings.";
                return false;
            }
            return true;
        }

        /// <summary>What came back from one request, handed from the network thread to the window.</summary>
        private sealed class Outcome
        {
            public ChatMessage Answer;
            public PromptLogEntry Entry;
            public string SaveProblem;
            public Exception Error;
        }

        /// <summary>
        /// Sends the conversation and shows the reply. The call and the saving run
        /// off the window's thread; the result always comes back to the window's
        /// thread through <see cref="OnUi"/>, whatever thread the network finished
        /// on (relying on await to come back was what lost the "Not answered" note
        /// in testing). The reply is saved even when the window has been closed
        /// meanwhile.
        /// </summary>
        private void Answer()
        {
            var dir = _currentDir;
            var provider = CurrentProvider;
            var model = CurrentModel;
            var key = ApiKeys.Resolve(provider, null).Key;
            var endpoint = (SharedSettings.EndpointOr("") ?? "").Trim();
            var window = Window(_messages);

            _userStopped = false;
            var cts = new CancellationTokenSource();
            _cts = cts;
            var token = cts.Token;
            SetBusy(true);
            var thinking = new NoteBlock("Thinking…", null, null, this);
            AddBlock(thinking);
            ScrollToEnd();
            Status("Waiting for " + model + "…  (Esc stops)");

            Task.Run(async () =>
            {
                // Nothing in here touches a control.
                // Pictures are on disk; read the ones this request carries.
                var toSend = WithImageData(window, dir);
                PromptLogEntry entry = null;
                EventHandler<PromptLogEntry> onLogged = (s, e) => { if (ReferenceEquals(e.Messages, toSend)) entry = e; };
                LlmClient.PromptCompleted += onLogged;
                try
                {
                    string reply;
                    using (var client = LlmProviders.CreateClient(provider, model, key, endpoint))
                    {
                        reply = await client.SendChatAsync(toSend, SystemPrompt, null, token,
                            PromptLogFeature.Chat, enablePromptCaching: true).ConfigureAwait(false);
                    }
                    if (string.IsNullOrWhiteSpace(reply)) throw new InvalidOperationException("The model sent an empty reply.");

                    var answer = new ChatMessage { Role = ChatRole.Assistant, Content = reply, Timestamp = DateTime.Now };
                    string saveProblem = null;
                    try { ChatStore.Append(dir, answer); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        saveProblem = "The reply is shown but could not be saved: " + ex.Message;
                    }
                    return new Outcome { Answer = answer, Entry = entry, SaveProblem = saveProblem };
                }
                catch (Exception ex)
                {
                    return new Outcome { Error = ex };
                }
                finally
                {
                    LlmClient.PromptCompleted -= onLogged;
                }
            }).ContinueWith(t => OnUi(() => Finish(t.Result, dir, model, thinking, cts)), TaskScheduler.Default);
        }

        /// <summary>Runs on the window's thread; does nothing once the window is closed.</summary>
        private void OnUi(Action action)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated) BeginInvoke(action);
            }
            catch (InvalidOperationException) { } // closed meanwhile: the question, and any reply, are saved
        }

        private void Finish(Outcome o, string dir, string model, NoteBlock thinking, CancellationTokenSource cts)
        {
            try
            {
                RemoveBlock(thinking);
                if (o.Error == null)
                {
                    if (string.Equals(dir, _currentDir, StringComparison.OrdinalIgnoreCase))
                    {
                        _messages.Add(o.Answer);
                        AddBlock(new MessageBlock(o.Answer, this, model));
                        ScrollToEnd();
                    }
                    if (o.SaveProblem != null) Status(o.SaveProblem, problem: true);
                    else Status(CostLine(o.Entry));
                }
                else
                {
                    var stopped = o.Error is OperationCanceledException && _userStopped;
                    var message = stopped ? "Stopped. Your question is saved." : "Not answered: " + Friendly(o.Error);
                    if (string.Equals(dir, _currentDir, StringComparison.OrdinalIgnoreCase))
                    {
                        AddBlock(new NoteBlock(message, "Retry", Retry, this));
                        ScrollToEnd();
                    }
                    Status(stopped ? "Stopped." : Friendly(o.Error), problem: !stopped);
                }
            }
            catch (Exception ex)
            {
                // Never silent: whatever went wrong drawing the result is said.
                Status("The reply could not be shown: " + ex.Message, problem: true);
            }
            finally
            {
                if (ReferenceEquals(_cts, cts)) _cts = null;
                cts.Dispose();
                SetBusy(false);
                _input.Focus();
            }
        }

        private string CostLine(PromptLogEntry entry)
        {
            if (entry == null) return "Reply received.";
            if (!entry.IsCostKnown) return "Cost of this reply: not known for this model.";
            var cost = entry.ActualCost ?? entry.EstimatedCost;
            _sessionCost += cost;
            var cached = entry.ActualCacheReadTokens.GetValueOrDefault() > 0
                ? " (" + entry.ActualCacheReadTokens.Value.ToString("N0", CultureInfo.CurrentCulture) + " tokens from cache)"
                : "";
            return "This reply " + Money(cost) + cached + " · since this window opened " + Money(_sessionCost);
        }

        private static string Money(decimal d) =>
            "$" + (d < 0.01m ? d.ToString("0.0000", CultureInfo.InvariantCulture) : d.ToString("0.00", CultureInfo.InvariantCulture));

        private static string Friendly(Exception ex)
        {
            if (ex is OperationCanceledException) return "the request took too long and was stopped.";
            var m = ex.Message ?? ex.GetType().Name;
            return m.Length > 400 ? m.Substring(0, 400) + "…" : m;
        }

        /// <summary>
        /// What goes to the AI: the last <see cref="WindowSize"/> messages, starting
        /// with a question, with two questions in a row (one left unanswered, then a
        /// new one) joined into one, since some providers refuse two in a row.
        /// </summary>
        internal static List<ChatMessage> Window(IList<ChatMessage> all)
        {
            var start = Math.Max(0, all.Count - WindowSize);
            while (start < all.Count && all[start].Role != ChatRole.User) start++;

            var result = new List<ChatMessage>();
            for (int i = start; i < all.Count; i++)
            {
                var m = all[i];
                if (m.Role == ChatRole.System) continue;
                var last = result.Count > 0 ? result[result.Count - 1] : null;
                if (last != null && last.Role == m.Role)
                {
                    result[result.Count - 1] = new ChatMessage
                    {
                        Role = m.Role,
                        Content = last.Content + "\n\n" + m.Content,
                        Images = Join(last.Images, m.Images),
                        Documents = Join(last.Documents, m.Documents),
                        Timestamp = m.Timestamp
                    };
                }
                else
                {
                    result.Add(m);
                }
            }
            return result;
        }

        /// <summary>
        /// The window as it is sent: messages whose pictures are only on disk get
        /// copies with the bytes read in (the originals stay without, so memory does
        /// not grow with every picture in a long chat). A picture whose file has gone
        /// is left out, and the message says so.
        /// </summary>
        internal static List<ChatMessage> WithImageData(List<ChatMessage> window, string dir)
        {
            var result = new List<ChatMessage>(window.Count);
            foreach (var m in window)
            {
                if (!m.HasImages || m.Images.All(i => i.Data != null)) { result.Add(m); continue; }
                var images = new List<ImageAttachment>();
                var missing = 0;
                foreach (var i in m.Images)
                {
                    var data = i.Data ?? (dir == null ? null : ChatStore.LoadImage(dir, i));
                    if (data == null) { missing++; continue; }
                    images.Add(new ImageAttachment { Data = data, MimeType = i.MimeType, FileName = i.FileName, Width = i.Width, Height = i.Height, StoredFile = i.StoredFile });
                }
                result.Add(new ChatMessage
                {
                    Role = m.Role,
                    Content = missing == 0 ? m.Content
                        : m.Content + "\n\n[" + missing + (missing == 1 ? " attached picture is" : " attached pictures are") + " no longer available]",
                    Images = images.Count > 0 ? images : null,
                    Documents = m.Documents,
                    AskedWhile = m.AskedWhile,
                    Timestamp = m.Timestamp
                });
            }
            return result;
        }

        // ─────────────────────────── pictures ───────────────────────────

        /// <summary>Ctrl+V: a picture, or picture files copied in Explorer. False leaves the key to paste text.</summary>
        internal bool PasteImages()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var files = Clipboard.GetFileDropList().Cast<string>().ToList();
                    if (files.Any(f => ChatImages.IsImageFile(f) || ChatImages.UnreadablePictureReason(f) != null))
                    {
                        AddImageFiles(files);
                        return true;
                    }
                    return false;
                }
                if (Clipboard.ContainsImage())
                {
                    using (var img = Clipboard.GetImage())
                    {
                        if (img == null) return false;
                        AddImage(img, "pasted");
                    }
                    return true;
                }
            }
            catch (ExternalException ex)
            {
                Status("The clipboard is in use by another program: " + ex.Message, problem: true);
                return true;
            }
            return false;
        }

        private void ChooseImages()
        {
            using (var d = new OpenFileDialog
            {
                Title = "Attach pictures",
                Filter = "Pictures|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff|All files|*.*",
                Multiselect = true
            })
            {
                if (d.ShowDialog(FindForm()) == DialogResult.OK) AddImageFiles(d.FileNames);
            }
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Bitmap)
                ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { AddImageFiles(files); return; }
            if (e.Data.GetData(DataFormats.Bitmap) is Image img) AddImage(img, "dropped");
        }

        /// <summary>Adds picture files; says what was left out and why, in one line.</summary>
        internal void AddImageFiles(IEnumerable<string> paths)
        {
            var problems = new List<string>();
            var others = 0;
            foreach (var path in paths)
            {
                var reason = ChatImages.UnreadablePictureReason(path);
                if (reason != null) { problems.Add(reason); continue; }
                if (!ChatImages.IsImageFile(path)) { others++; continue; }
                if (_pending.Count >= ChatImages.MaxPerMessage) { problems.Add("At most " + ChatImages.MaxPerMessage + " pictures per message."); break; }
                var img = ChatImages.FromFile(path, out var problem);
                if (img == null) problems.Add(problem);
                else _pending.Add(img);
            }
            if (others > 0)
                problems.Add(others == 1 ? "One file is not a picture; documents can be attached in a later version."
                                         : others + " files are not pictures; documents can be attached in a later version.");
            RefreshStrip();
            if (problems.Count > 0) Status(string.Join("  ", problems), problem: true);
            else if (_pending.Count > 0) Status(PendingLine());
        }

        private void AddImage(Image source, string name)
        {
            if (_pending.Count >= ChatImages.MaxPerMessage)
            {
                Status("At most " + ChatImages.MaxPerMessage + " pictures per message.", problem: true);
                return;
            }
            var img = ChatImages.From(source, name, out var problem);
            if (img == null) { Status(problem, problem: true); return; }
            _pending.Add(img);
            RefreshStrip();
            Status(PendingLine());
            FocusInput();
        }

        private string PendingLine() =>
            (_pending.Count == 1 ? "1 picture" : _pending.Count + " pictures") + " will go with your next message.";

        /// <summary>The thumbnails under the box, each with ✕ to take it off again.</summary>
        private void RefreshStrip()
        {
            _attachStrip.SuspendLayout();
            foreach (var c in _attachStrip.Controls.Cast<Control>().ToList()) { _attachStrip.Controls.Remove(c); c.Dispose(); }
            foreach (var img in _pending)
            {
                var chip = new Panel { Width = 76, Height = 74, Margin = new Padding(0, 0, 6, 0), BackColor = SystemColors.Window };
                var thumb = ChatImages.Thumbnail(img.Data, 64);
                var pic = new PictureBox { Image = thumb, SizeMode = PictureBoxSizeMode.CenterImage, Bounds = new Rectangle(2, 2, 72, 56) };
                pic.Disposed += (s, e) => thumb?.Dispose();
                var remove = new LinkLabel { Text = "✕ remove", AutoSize = true, Location = new Point(4, 57), LinkColor = SystemColors.HotTrack };
                var captured = img;
                remove.LinkClicked += (s, e) => { _pending.Remove(captured); RefreshStrip(); Status(_pending.Count > 0 ? PendingLine() : Hint); };
                _tips.SetToolTip(pic, img.FileName + " (" + img.Width + " × " + img.Height + ")");
                chip.Controls.Add(pic);
                chip.Controls.Add(remove);
                _attachStrip.Controls.Add(chip);
            }
            _attachStrip.Visible = _pending.Count > 0;
            _attachStrip.ResumeLayout();
        }

        private static List<T> Join<T>(List<T> a, List<T> b)
        {
            if (a == null || a.Count == 0) return b;
            if (b == null || b.Count == 0) return a;
            return a.Concat(b).ToList();
        }

        // ─────────────────────────── drawing ────────────────────────────

        private void ShowEmpty()
        {
            _flow.SuspendLayout();
            ClearBlocks();
            AddBlock(new NoteBlock(
                "Ask anything about your translation work: term choices, wording, style, research.\r\n" +
                "Replies come from the model chosen above, on your own API key.", null, null, this));
            _flow.ResumeLayout();
            Status(Hint);
        }

        private void ShowMessages()
        {
            _flow.SuspendLayout();
            ClearBlocks();
            _shownFrom = Math.Max(0, _messages.Count - PageSize);
            if (_shownFrom > 0)
                AddBlock(new NoteBlock(_shownFrom + " earlier messages", "Show more", ShowEarlier, this));
            for (int i = _shownFrom; i < _messages.Count; i++)
                AddBlock(new MessageBlock(_messages[i], this));
            if (_messages.Count > 0 && _messages[_messages.Count - 1].Role == ChatRole.User)
                AddBlock(new NoteBlock("Not answered.", "Retry", Retry, this));
            if (_messages.Count == 0) ShowEmpty();
            _flow.ResumeLayout();
            ScrollToEnd();
        }

        private void ShowEarlier()
        {
            if (_shownFrom == 0) return;
            var from = Math.Max(0, _shownFrom - PageSize);
            _flow.SuspendLayout();
            // Remove the "earlier messages" row, insert the older ones at the top.
            if (_flow.Controls.Count > 0 && _flow.Controls[0] is NoteBlock) RemoveBlock(_flow.Controls[0]);
            var added = new List<Control>();
            if (from > 0) added.Add(new NoteBlock(from + " earlier messages", "Show more", ShowEarlier, this));
            for (int i = from; i < _shownFrom; i++) added.Add(new MessageBlock(_messages[i], this));
            for (int i = 0; i < added.Count; i++)
            {
                AddBlock(added[i]);
                _flow.Controls.SetChildIndex(added[i], i);
            }
            _shownFrom = from;
            _flow.ResumeLayout();
        }

        private void ClearBlocks()
        {
            var old = _flow.Controls.Cast<Control>().ToList();
            _flow.Controls.Clear();
            foreach (var c in old) c.Dispose();
        }

        private void RemoveBlock(Control c)
        {
            if (c == null || c.IsDisposed) return;
            _flow.Controls.Remove(c);
            c.Dispose();
        }

        /// <summary>The "Not answered / Retry" and empty-chat notes go when a new message is sent.</summary>
        private void RemoveTransientBlocks()
        {
            foreach (var n in _flow.Controls.OfType<NoteBlock>().Where(n => n.Transient).ToList()) RemoveBlock(n);
        }

        private void AddBlock(Control block)
        {
            block.Width = BlockWidth;
            _flow.Controls.Add(block);
        }

        private int BlockWidth => Math.Max(200, _flow.ClientSize.Width - _flow.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 4);

        private void FitBlocks()
        {
            var w = BlockWidth;
            _flow.SuspendLayout();
            foreach (Control c in _flow.Controls) c.Width = w;
            _flow.ResumeLayout();
        }

        private void ScrollToEnd()
        {
            // After the rich text boxes have measured themselves.
            BeginInvoke((Action)(() =>
            {
                if (IsDisposed || _flow.Controls.Count == 0) return;
                _flow.ScrollControlIntoView(_flow.Controls[_flow.Controls.Count - 1]);
                _flow.AutoScrollPosition = new Point(0, _flow.DisplayRectangle.Height);
            }));
        }

        internal void CopyToClipboard(string text, string what)
        {
            try
            {
                Clipboard.SetText(string.IsNullOrEmpty(text) ? " " : text);
                Status(what + " copied.");
            }
            catch (ExternalException ex)
            {
                Status("The clipboard is in use by another program: " + ex.Message, problem: true);
            }
        }

        // ─────────────────────────── blocks ─────────────────────────────

        /// <summary>One message: who said it, the text (Markdown drawn for replies), and Copy links.</summary>
        private sealed class MessageBlock : Panel
        {
            private readonly Label _who;
            private readonly FlowLayoutPanel _pics;
            private readonly ChatTextBox _text;
            private readonly FlowLayoutPanel _links;

            public MessageBlock(ChatMessage m, ChatPanel owner, string modelLabel = null)
            {
                var mine = m.Role == ChatRole.User;
                Margin = new Padding(0, 0, 0, 10);
                Padding = new Padding(10, 6, 10, 6);
                BackColor = mine ? Color.FromArgb(0xEE, 0xF3, 0xFB) : SystemColors.Window;
                if (SystemInformation.HighContrast) BackColor = SystemColors.Window;

                _who = new Label
                {
                    AutoSize = true,
                    Text = (mine ? "You" : "Supervertaler" + (modelLabel != null ? " · " + modelLabel : ""))
                           + "   " + m.Timestamp.ToString("g", CultureInfo.CurrentCulture),
                    ForeColor = SystemColors.GrayText,
                    Location = new Point(Padding.Left, Padding.Top)
                };
                Controls.Add(_who);

                if (m.HasImages)
                {
                    _pics = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = BackColor, Margin = Padding.Empty };
                    var dir = owner._currentDir;
                    foreach (var img in m.Images)
                    {
                        var data = img.Data ?? (dir == null ? null : ChatStore.LoadImage(dir, img));
                        var thumb = ChatImages.Thumbnail(data, 160);
                        if (thumb == null)
                        {
                            _pics.Controls.Add(new Label { Text = "[picture no longer available]", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 8, 4) });
                            continue;
                        }
                        var pic = new PictureBox { Image = thumb, SizeMode = PictureBoxSizeMode.AutoSize, Margin = new Padding(0, 0, 8, 4), Cursor = Cursors.Hand };
                        pic.Disposed += (s, e) => thumb.Dispose();
                        var file = img.StoredFile != null && dir != null ? Path.Combine(dir, ChatStore.FilesFolder, img.StoredFile) : null;
                        if (file != null)
                            pic.Click += (s, e) =>
                            {
                                // Our own saved picture (png/jpg we wrote): open it full size.
                                try { System.Diagnostics.Process.Start(file); } catch { }
                            };
                        owner._tips.SetToolTip(pic, (img.FileName ?? "picture") + " – click to open it full size");
                        _pics.Controls.Add(pic);
                    }
                    Controls.Add(_pics);
                }

                _text = new ChatTextBox { BackColor = BackColor };
                var shown = string.IsNullOrEmpty(m.DisplayContent) ? m.Content : m.DisplayContent;
                if (mine) _text.Text = shown ?? "";
                else _text.Rtf = ChatMarkdown.Convert(shown ?? "");
                _text.ContentsResized += (s, e) =>
                {
                    var h = e.NewRectangle.Height + 6;
                    if (_text.Height != h) { _text.Height = h; LayoutBlock(); }
                };
                Controls.Add(_text);

                _links = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = BackColor, Margin = Padding.Empty };
                var raw = m.Content ?? "";
                AddLink(_links, "Copy", () => owner.CopyToClipboard(raw, mine ? "Your message" : "The reply (as Markdown)"));
                if (!mine)
                    AddLink(_links, "Copy as plain text", () => owner.CopyToClipboard(ChatMarkdown.StripMarkdown(raw), "The reply (plain text)"));
                Controls.Add(_links);
            }

            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                if (_text == null) return;
                _text.Width = Math.Max(50, Width - Padding.Horizontal);
                LayoutBlock();
            }

            private void LayoutBlock()
            {
                var y = _who.Bottom + 2;
                if (_pics != null)
                {
                    _pics.MaximumSize = new Size(Math.Max(50, Width - Padding.Horizontal), 0);
                    _pics.Location = new Point(Padding.Left, y);
                    y = _pics.Bottom + 2;
                }
                _text.Location = new Point(Padding.Left, y);
                _links.Location = new Point(Padding.Left - 3, _text.Bottom);
                var h = _links.Bottom + Padding.Bottom;
                if (Height != h) Height = h;
            }
        }

        /// <summary>A grey line: a hint, "Thinking…", or "Not answered" with an action.</summary>
        private sealed class NoteBlock : Panel
        {
            public readonly bool Transient;

            public NoteBlock(string text, string actionText, Action action, ChatPanel owner)
            {
                Transient = actionText == "Retry" || action == null;
                Margin = new Padding(0, 0, 0, 10);
                Padding = new Padding(10, 6, 10, 6);
                var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
                row.Controls.Add(new Label { Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 3, 8, 3) });
                if (actionText != null) AddLink(row, actionText, action);
                Controls.Add(row);
                Height = 40;
                row.SizeChanged += (s, e) => Height = row.PreferredSize.Height + Padding.Vertical;
            }
        }

        private static void AddLink(FlowLayoutPanel row, string text, Action action)
        {
            var link = new LinkLabel { Text = text, AutoSize = true, Margin = new Padding(3, 3, 12, 3), LinkColor = SystemColors.HotTrack };
            link.LinkClicked += (s, e) => action();
            row.Controls.Add(link);
        }

        /// <summary>
        /// A read-only rich text box that grows to its text and passes the mouse
        /// wheel to the conversation, so scrolling works wherever the pointer is.
        /// </summary>
        private sealed class ChatTextBox : FastRichTextBox
        {
            private const int WM_MOUSEWHEEL = 0x020A;

            [DllImport("user32.dll")]
            private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

            public ChatTextBox()
            {
                ReadOnly = true;
                BorderStyle = BorderStyle.None;
                ScrollBars = RichTextBoxScrollBars.None;
                WordWrap = true;
                DetectUrls = true;
                TabStop = false;
                Height = 20;
                LinkClicked += (s, e) =>
                {
                    // Web links only: a reply is model output, and a file: link
                    // handed to the shell would run whatever it points at.
                    Uri uri;
                    if (!Uri.TryCreate(e.LinkText, UriKind.Absolute, out uri)) return;
                    if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
                    try { System.Diagnostics.Process.Start(uri.AbsoluteUri); } catch { }
                };
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_MOUSEWHEEL)
                {
                    for (var p = Parent; p != null; p = p.Parent)
                    {
                        if (p is FlowLayoutPanel f && f.AutoScroll)
                        {
                            SendMessage(f.Handle, m.Msg, m.WParam, m.LParam);
                            return;
                        }
                    }
                }
                base.WndProc(ref m);
            }
        }
    }
}
