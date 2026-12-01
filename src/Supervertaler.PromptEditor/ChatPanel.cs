using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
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
    internal sealed partial class ChatPanel : UserControl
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
        private readonly ChatFlow _flow = new ChatFlow();
        private readonly TextBox _input = new TextBox();
        private readonly Button _send = new Button();
        private readonly Label _status = new Label();
        private readonly Button _newChat = new Button();
        private readonly Button _chatsToggle = new Button();
        private readonly Button _popOut = new Button();
        private readonly Button _attach = new Button();
        private readonly FlowLayoutPanel _attachStrip = new FlowLayoutPanel();
        private readonly ToolTip _tips = new ToolTip();
        private readonly Button _smaller = new Button();
        private readonly Button _bigger = new Button();
        private readonly LinkLabel _sizeLabel = new LinkLabel();

        // memoQ context: what to send (remembered), and the line saying what was read.
        private ChatContextOptions _context = new ChatContextOptions();
        private readonly CheckBox _ctxSegment = new CheckBox();
        private readonly CheckBox _ctxTerms = new CheckBox();
        private readonly CheckBox _ctxSuperMemory = new CheckBox();
        private readonly CheckBox _ctxDocument = new CheckBox();
        private readonly Label _contextLine = new Label();
        /// <summary>Above the box: the documents the next questions still send (211).</summary>
        private readonly Label _stillSent = new Label();
        private bool _fillingContext;

        /// <summary>Text size in percent (remembered in shared.txt); what the A−/A+ buttons and Ctrl+wheel change.</summary>
        private int _textSize = 100;
        private Font _inputFont;

        internal const int MinTextSize = 70;
        internal const int MaxTextSize = 250;
        private const int TextSizeStep = 10;

        /// <summary>Pictures waiting under the box, sent with the next message.</summary>
        private readonly List<ImageAttachment> _pending = new List<ImageAttachment>();

        /// <summary>Documents waiting under the box: PDFs with their bytes, others as extracted text.</summary>
        private readonly List<DocumentAttachment> _pendingDocs = new List<DocumentAttachment>();

        /// <summary>True while dropped or chosen files are being read (Send waits).</summary>
        private bool _adding;

        /// <summary>The size warning was shown for what is waiting: the next Send sends.</summary>
        private bool _sizeWarned;

        internal const int MaxDocsPerMessage = 5;

        /// <summary>
        /// PDFs per message, together: 20 MB, the most Gemini takes inline in one
        /// request (Claude's request limit is 32 MB, base64 included).
        /// </summary>
        internal const long MaxPdfBytesPerMessage = 20L * 1024 * 1024;
        private const int LargePdfPages = 100;
        private const long LargeTextChars = 400_000;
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

            _textSize = Clamp(SharedSettings.ChatTextSize);
            BuildLayout();
            ApplyTextSize();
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
            var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = SystemColors.Window };
            // The one column is exactly the panel's width. Left unstyled it sized
            // itself to its widest content, which could be wider than the panel,
            // so the right side of the chat was cut off (laptop, 27 Nov 2026).
            right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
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
            _smaller.Text = "A−";
            _smaller.AutoSize = true;
            _smaller.Margin = new Padding(12, 3, 0, 3);
            _smaller.Click += (s, e) => ChangeTextSize(-TextSizeStep);
            _bigger.Text = "A+";
            _bigger.AutoSize = true;
            _bigger.Click += (s, e) => ChangeTextSize(+TextSizeStep);
            _sizeLabel.AutoSize = true;
            _sizeLabel.Margin = new Padding(2, 8, 0, 0);
            _sizeLabel.LinkColor = SystemColors.GrayText;
            _sizeLabel.LinkClicked += (s, e) => SetTextSize(100);
            _tips.SetToolTip(_smaller, "Smaller text (Ctrl+minus, or Ctrl+mouse wheel)");
            _tips.SetToolTip(_bigger, "Larger text (Ctrl+plus, or Ctrl+mouse wheel)");
            _tips.SetToolTip(_sizeLabel, "Text size; click for normal size (Ctrl+0)");
            top.Controls.AddRange(new Control[] { _chatsToggle, _newChat, _popOut, _smaller, _bigger, _sizeLabel, _onTop });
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
            _flow.ZoomWheel = notches => ChangeTextSize(notches * TextSizeStep);
            right.Controls.Add(_flow, 0, 2);

            var inputRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, AutoSize = true, Padding = new Padding(6, 4, 6, 0), BackColor = Ui.Chrome };
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            inputRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inputRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inputRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _stillSent.AutoSize = true;
            _stillSent.Dock = DockStyle.Fill;
            _stillSent.Visible = false;
            _stillSent.ForeColor = SystemColors.GrayText;
            _stillSent.Margin = new Padding(0, 0, 0, 4);
            _stillSent.BackColor = Ui.Chrome;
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
            _input.MouseWheel += (s, e) =>
            {
                if ((ModifierKeys & Keys.Control) == 0) return;
                ChangeTextSize(Math.Sign(e.Delta) * TextSizeStep);
                if (e is HandledMouseEventArgs h) h.Handled = true;
            };
            _send.Text = "Send";
            _send.Width = 72;
            _send.Height = 32;
            _send.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _send.Click += (s, e) => { if (Busy) Stop(); else SendTyped(); };
            _attach.Text = "📎 Attach";
            _attach.AutoSize = true;
            _attach.Margin = new Padding(3, 4, 0, 0);
            _attach.Click += (s, e) => ChooseFiles();
            _tips.SetToolTip(_attach, "Attach pictures or documents (PDF, Word, Excel, PowerPoint, text, TMX, XLIFF). You can also paste (Ctrl+V) or drop files here.");
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = Padding.Empty, BackColor = Ui.Chrome };
            buttons.Controls.Add(_send);
            buttons.Controls.Add(_attach);
            inputRow.Controls.Add(_stillSent, 0, 0);
            inputRow.SetColumnSpan(_stillSent, 2);
            inputRow.Controls.Add(_attachStrip, 0, 1);
            inputRow.SetColumnSpan(_attachStrip, 2);
            inputRow.Controls.Add(_input, 0, 2);
            inputRow.Controls.Add(buttons, 1, 2);
            right.Controls.Add(BuildContextRow(), 0, 3);
            right.Controls.Add(inputRow, 0, 4);

            _status.Dock = DockStyle.Fill;
            _status.AutoSize = true;
            _status.Padding = new Padding(8, 4, 8, 6);
            _status.ForeColor = SystemColors.GrayText;
            _status.BackColor = Ui.Chrome;
            _status.Text = Hint;
            right.Controls.Add(_status, 0, 5);

            foreach (var target in new Control[] { _flow, _input, _attachStrip })
            {
                target.AllowDrop = true;
                target.DragEnter += OnDragEnter;
                target.DragDrop += OnDragDrop;
            }
        }

        /// <summary>
        /// "memoQ: ☑ Segment ☑ Terms ☑ SuperMemory ☐ Whole document", and under it what
        /// the last question was sent with (or why memoQ could not be read).
        /// </summary>
        private Control BuildContextRow()
        {
            var box = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Padding = new Padding(6, 4, 6, 0), BackColor = Ui.Chrome };
            box.Controls.Add(new Label { Text = "memoQ:", AutoSize = true, Margin = new Padding(0, 4, 2, 0) });
            void Tick(CheckBox c, string text, string tip)
            {
                c.Text = text;
                c.AutoSize = true;
                c.Margin = new Padding(6, 2, 0, 0);
                c.CheckedChanged += (s, e) => { if (!_fillingContext) SaveContextChoice(); };
                _tips.SetToolTip(c, tip);
                box.Controls.Add(c);
            }
            Tick(_ctxSegment, "Segment", "Send the segment you are on in memoQ, with the rows around it.");
            Tick(_ctxTerms, "Terms", "Send the terms your Supervertaler termbases find in that segment.");
            Tick(_ctxSuperMemory, "SuperMemory", "Send the memory bank's notes for this project (client, style, terminology).");
            Tick(_ctxDocument, "Whole document", "Send the whole document's source text (up to 500 rows). Costs more per question.");
            _contextLine.AutoSize = true;
            _contextLine.ForeColor = SystemColors.GrayText;
            _contextLine.Margin = new Padding(12, 4, 0, 0);
            box.Controls.Add(_contextLine);
            box.SetFlowBreak(_ctxDocument, false);

            _fillingContext = true;
            try
            {
                _context = ChatContextOptions.Parse(SharedSettings.ChatContext);
                _ctxSegment.Checked = _context.Segment;
                _ctxTerms.Checked = _context.Terms;
                _ctxSuperMemory.Checked = _context.SuperMemory;
                _ctxDocument.Checked = _context.Document;
            }
            finally { _fillingContext = false; }
            return box;
        }

        private void SaveContextChoice()
        {
            _context = new ChatContextOptions
            {
                Segment = _ctxSegment.Checked,
                Terms = _ctxTerms.Checked,
                SuperMemory = _ctxSuperMemory.Checked,
                Document = _ctxDocument.Checked
            };
            try { SharedSettings.ChatContext = _context.ToSetting(); } catch { } // not remembered is no reason to stop
        }

        private void ToggleList()
        {
            _split.Panel1Collapsed = !_split.Panel1Collapsed;
            if (!_split.Panel1Collapsed)
            {
                // A third of the panel, between 160 and 260 logical pixels.
                var scale = Dpi.System / 96f;
                _split.SplitterDistance = (int)Math.Max(160 * scale, Math.Min(260 * scale, _split.Width / 3f));
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && Busy) { Stop(); return true; }
            if (keyData == (Keys.Control | Keys.N) && !Busy) { NewChat(); return true; }
            switch (keyData)
            {
                case Keys.Control | Keys.Oemplus:
                case Keys.Control | Keys.Shift | Keys.Oemplus:
                case Keys.Control | Keys.Add:
                    ChangeTextSize(+TextSizeStep); return true;
                case Keys.Control | Keys.OemMinus:
                case Keys.Control | Keys.Subtract:
                    ChangeTextSize(-TextSizeStep); return true;
                case Keys.Control | Keys.D0:
                case Keys.Control | Keys.NumPad0:
                    SetTextSize(100); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void Dispose(bool disposing)
        {
            // A reply still on its way is abandoned when the editor closes; the
            // question stays saved and shows "Not answered" next time.
            if (disposing)
            {
                try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
                _inputFont?.Dispose();
                _tips.Dispose();
            }
            base.Dispose(disposing);
        }

        private void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if ((e.Control && e.KeyCode == Keys.V) || (e.Shift && e.KeyCode == Keys.Insert))
            {
                if (PasteAttachments()) e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                if (!Busy) SendTyped();
            }
        }

        // ─────────────────────────── text size ───────────────────────────

        private static int Clamp(int percent) => Math.Max(MinTextSize, Math.Min(MaxTextSize, percent));

        internal int TextSize => _textSize;

        /// <summary>The conversation's zoom, for each message as it is drawn.</summary>
        private float Zoom => _textSize / 100f;

        internal void ChangeTextSize(int byPercent) => SetTextSize(_textSize + byPercent);

        /// <summary>
        /// Sets the text size of the conversation and the box, remembers it, and
        /// redraws only what is on screen (at most the newest 50 messages).
        /// </summary>
        internal void SetTextSize(int percent)
        {
            percent = Clamp(percent);
            if (percent == _textSize) return;
            _textSize = percent;
            try { SharedSettings.ChatTextSize = percent; } catch { } // a size that is not remembered is no reason to stop
            ApplyTextSize();
        }

        private void ApplyTextSize()
        {
            _sizeLabel.Text = _textSize + "%";
            _smaller.Enabled = _textSize > MinTextSize;
            _bigger.Enabled = _textSize < MaxTextSize;

            var old = _inputFont;
            _inputFont = new Font(Ui.Default.FontFamily, Ui.Default.Size * Zoom, Ui.Default.Style);
            _input.Font = _inputFont;
            old?.Dispose();

            var atEnd = _flow.VerticalScroll.Value + _flow.ClientSize.Height >= _flow.DisplayRectangle.Height - 4;
            _flow.SuspendLayout();
            foreach (var block in _flow.Controls.OfType<MessageBlock>()) block.SetZoom(Zoom);
            _flow.ResumeLayout();
            if (atEnd && _flow.Controls.Count > 0) ScrollToEnd();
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
            if (_pdf.Count > 0) { _sizeWarned = false; RefreshStrip(); }
            SelectModel(CurrentProvider, null);
            SaveModelChoice();
        }

        /// <summary>The model belongs to the conversation: a chat reopened later talks to the same one.</summary>
        private void SaveModelChoice()
        {
            if (_pdf.Count > 0) { _sizeWarned = false; RefreshStrip(); }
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
            ShowStillSent();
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
            ShowStillSent();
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
            if (text.Length == 0 && _pending.Count == 0 && _pendingDocs.Count == 0) return;
            if (_adding) { Status("Still reading the attached files…"); return; }
            if (!CanSend(out var problem)) { Status(problem, problem: true); return; }

            // Big attachments: say what they cost once, and send on the second click.
            var size = AttachmentSizeWarning();
            if (size != null && !_sizeWarned)
            {
                _sizeWarned = true;
                Status(size + " Click Send again to send it.", problem: true);
                return;
            }

            // An attachment on its own is a question too; the providers want some text with it.
            var content = text.Length > 0 ? text : AttachmentOnlyText();
            var question = new ChatMessage
            {
                Role = ChatRole.User,
                Content = content,
                Images = _pending.Count > 0 ? _pending.ToList() : null,
                Documents = _pendingDocs.Count > 0 ? PreparedDocuments() : null,
                Timestamp = DateTime.Now
            };
            var title = text.Length > 0 ? ChatStore.TitleFrom(text)
                : _pendingDocs.Count > 0 ? ChatStore.TitleFrom(_pendingDocs[0].FileName) : "Image";
            StartTurn(question, title);
        }

        /// <summary>
        /// One turn: read memoQ (off the window's thread, a few seconds at most), then
        /// save the question tagged with the segment it was asked on, then send. The
        /// question stays in the box until it is saved, so nothing typed is lost if
        /// saving fails or the turn is stopped while memoQ is read. A Retry passes no
        /// question: the saved one is answered again, with memoQ read afresh.
        /// </summary>
        private void StartTurn(ChatMessage question, string title)
        {
            var options = _context;
            _userStopped = false;
            var cts = new CancellationTokenSource();
            _cts = cts;
            SetBusy(true);
            _input.ReadOnly = question != null;
            Status(options.Any ? "Reading memoQ…  (Esc stops)" : "Sending…");

            Task.Run(() => MemoQChatContext.Fetch(options, cts.Token)).ContinueWith(t => OnUi(() =>
            {
                _input.ReadOnly = false;
                if (cts.IsCancellationRequested)
                {
                    EndTurn(cts);
                    Status("Stopped." + (question != null ? " Your message is still in the box." : ""));
                    return;
                }
                var ctx = t.Status == TaskStatus.RanToCompletion ? t.Result
                    : new MemoQChatContext { Problem = "memoQ could not be read: " + (t.Exception?.InnerException?.Message ?? "unknown error") };
                _contextLine.Text = ctx.StatusLine(options);

                if (question != null)
                {
                    question.AskedWhile = ctx.Position;
                    if (!SaveQuestion(question, title)) { EndTurn(cts); return; }
                }
                Answer(ctx, options, cts);
            }), TaskScheduler.Default);
        }

        private void EndTurn(CancellationTokenSource cts)
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
            SetBusy(false);
            FocusInput();
        }

        /// <summary>Saves the question and shows it; false (with the reason shown) when it could not be saved.</summary>
        private bool SaveQuestion(ChatMessage question, string title)
        {
            try
            {
                if (_currentDir == null)
                {
                    _currentDir = ChatStore.Create(ChatsDir,
                        new ChatInfo { Title = title, Provider = CurrentProvider, Model = CurrentModel },
                        DateTime.Now);
                    RefreshList(_currentDir);
                }
                // Saved before it is sent: a question is never lost to a failed call or a crash.
                ChatStore.Append(_currentDir, question);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Status("Your message could not be saved, so it was not sent: " + ex.Message, problem: true);
                return false;
            }

            // Saved as files now: the bytes need not stay in memory for the rest of
            // the session (they are read back from disk when sent again).
            if (question.HasImages)
                foreach (var img in question.Images)
                    if (img.StoredFile != null) img.Data = null;
            if (question.HasDocuments)
                foreach (var doc in question.Documents)
                    if (doc.StoredFile != null) doc.Data = null;
            _pending.Clear();
            _pendingDocs.Clear();
            _pdf.Clear();
            RefreshStrip();

            _input.Clear();
            if (_messages.Count == 0) ClearBlocks();
            RemoveTransientBlocks();
            _messages.Add(question);
            ShowStillSent();
            AddBlock(new MessageBlock(question, this));
            ScrollToEnd();
            return true;
        }

        private string AttachmentOnlyText()
        {
            var parts = new List<string>();
            if (_pending.Count > 0) parts.Add(_pending.Count == 1 ? "image" : _pending.Count + " images");
            if (_pendingDocs.Count > 0) parts.Add(_pendingDocs.Count == 1 ? "document" : _pendingDocs.Count + " documents");
            return "[" + string.Join(", ", parts) + "]";
        }

        private void Retry()
        {
            if (Busy || _messages.Count == 0 || _messages[_messages.Count - 1].Role != ChatRole.User) return;
            if (!CanSend(out var problem)) { Status(problem, problem: true); return; }
            RemoveTransientBlocks();
            StartTurn(null, null);
        }

        /// <summary>Claude, OpenAI and Gemini read PDFs as files; Ollama and other servers generally cannot.</summary>
        internal static bool ProviderReadsPdf(string provider)
        {
            var core = LlmProviders.CoreKey(provider);
            return core == LlmModels.ProviderClaude || core == LlmModels.ProviderOpenAi || core == LlmModels.ProviderGemini;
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
            problem = UnsendablePdfProblem();
            if (problem != null) return false;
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
        private void Answer(MemoQChatContext context, ChatContextOptions options, CancellationTokenSource cts)
        {
            var dir = _currentDir;
            var provider = CurrentProvider;
            var model = CurrentModel;
            var key = ApiKeys.Resolve(provider, null).Key;
            var endpoint = (SharedSettings.EndpointOr("") ?? "").Trim();
            // A document goes with its question and the next two, then a note
            // stands in for it (ChatAttachmentCost): a long chat does not pay for
            // a 100-page PDF with every question.
            var window = ChatAttachmentCost.RetireOldDocuments(Window(_messages));

            var token = cts.Token;
            var systemPrompt = ChatContextPrompt.Build(SystemPrompt, context, options, out var stableLength);
            var thinking = new NoteBlock("Thinking…", null, null, this);
            AddBlock(thinking);
            ScrollToEnd();
            Status("Waiting for " + model + "…  (Esc stops)");

            Task.Run(async () =>
            {
                // Nothing in here touches a control.
                // Attachments are on disk; read the ones this request carries.
                var toSend = WithAttachmentData(window, dir, ProviderReadsPdf(provider));
                PromptLogEntry entry = null;
                EventHandler<PromptLogEntry> onLogged = (s, e) => { if (ReferenceEquals(e.Messages, toSend)) entry = e; };
                LlmClient.PromptCompleted += onLogged;
                try
                {
                    string reply;
                    using (var client = LlmProviders.CreateClient(provider, model, key, endpoint))
                    {
                        reply = await client.SendChatAsync(toSend, systemPrompt, null, token,
                            PromptLogFeature.Chat, enablePromptCaching: true, stableSystemPromptLength: stableLength).ConfigureAwait(false);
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

        /// <summary>Runs on the window's thread; does nothing (and says false) once the window is closed.</summary>
        private bool OnUi(Action action)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return false;
                BeginInvoke(action);
                return true;
            }
            catch (InvalidOperationException) { return false; } // closed meanwhile: the question, and any reply, are saved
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
        /// The window as it is sent. Messages whose attachments are only on disk get
        /// copies with the bytes read in (the originals stay without, so memory does
        /// not grow with every picture and PDF in a long chat). A document read as
        /// text goes into the copy's text, ahead of the question. A picture or PDF
        /// whose file has gone is left out, and so is a PDF when the model cannot
        /// read PDFs; the message tells the AI so.
        /// </summary>
        internal static List<ChatMessage> WithAttachmentData(List<ChatMessage> window, string dir, bool readsPdf)
        {
            var result = new List<ChatMessage>(window.Count);
            foreach (var m in window)
            {
                if (m.Role != ChatRole.User) { result.Add(m); continue; }
                var tag = string.IsNullOrEmpty(m.AskedWhile) ? "" : "[Asked while " + m.AskedWhile + " was active]\n";
                if (!m.HasImages && !m.HasDocuments)
                {
                    result.Add(tag.Length == 0 ? m : new ChatMessage { Role = m.Role, Content = tag + m.Content, AskedWhile = m.AskedWhile, Timestamp = m.Timestamp });
                    continue;
                }

                var notes = new List<string>();
                List<ImageAttachment> images = null;
                if (m.HasImages)
                {
                    images = new List<ImageAttachment>();
                    var missing = 0;
                    foreach (var i in m.Images)
                    {
                        var data = i.Data ?? (dir == null ? null : ChatStore.LoadImage(dir, i));
                        if (data == null) { missing++; continue; }
                        images.Add(new ImageAttachment { Data = data, MimeType = i.MimeType, FileName = i.FileName, Width = i.Width, Height = i.Height, StoredFile = i.StoredFile });
                    }
                    if (missing > 0) notes.Add(missing + (missing == 1 ? " attached picture is" : " attached pictures are") + " no longer available");
                }

                var text = new StringBuilder(tag);
                List<DocumentAttachment> docs = null;
                if (m.HasDocuments)
                {
                    docs = new List<DocumentAttachment>();
                    foreach (var d in m.Documents)
                    {
                        if (d.ExtractedText != null)
                        {
                            text.Append("--- Attached document: ").Append(d.FileName).Append(" ---\n")
                                .Append(d.ExtractedText).Append("\n--- End of ").Append(d.FileName).Append(" ---\n\n");
                            continue;
                        }
                        if (!readsPdf) { notes.Add(d.FileName + " was left out: this model cannot read PDFs"); continue; }
                        var data = d.Data ?? (dir == null ? null : ChatStore.LoadDocument(dir, d));
                        if (data == null) { notes.Add(d.FileName + " is no longer available"); continue; }
                        docs.Add(new DocumentAttachment { FileName = d.FileName, Data = data, MimeType = d.MimeType, FileSize = d.FileSize, Pages = d.Pages, StoredFile = d.StoredFile });
                    }
                }

                text.Append(m.Content);
                foreach (var n in notes) text.Append("\n\n[").Append(n).Append(']');
                result.Add(new ChatMessage
                {
                    Role = m.Role,
                    Content = text.ToString(),
                    Images = images != null && images.Count > 0 ? images : null,
                    Documents = docs != null && docs.Count > 0 ? docs : null,
                    AskedWhile = m.AskedWhile,
                    Timestamp = m.Timestamp
                });
            }
            return result;
        }

        // ─────────────────────────── attachments ───────────────────────────

        /// <summary>
        /// Ctrl+V: a picture, or files copied in Explorer (pictures and documents).
        /// False leaves the key to paste text.
        /// </summary>
        internal bool PasteAttachments()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var files = Clipboard.GetFileDropList().Cast<string>().ToList();
                    if (files.Count == 0) return false;
                    _ = AddFilesAsync(files);
                    return true;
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

        private void ChooseFiles()
        {
            using (var d = new OpenFileDialog
            {
                Title = "Attach pictures or documents",
                Filter = "Pictures and documents|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff;*.pdf;*.docx;*.doc;*.rtf;*.xlsx;*.xls;*.csv;*.tsv;*.pptx;*.ppt;*.txt;*.md;*.html;*.htm;*.xml;*.json;*.tmx;*.xliff;*.xlf;*.sdlxliff;*.mqxliff;*.tbx"
                       + "|Pictures|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff"
                       + "|Documents|*.pdf;*.docx;*.doc;*.rtf;*.xlsx;*.xls;*.csv;*.tsv;*.pptx;*.ppt;*.txt;*.md;*.html;*.htm;*.xml;*.json;*.tmx;*.xliff;*.xlf;*.sdlxliff;*.mqxliff;*.tbx"
                       + "|All files|*.*",
                Multiselect = true
            })
            {
                if (d.ShowDialog(FindForm()) == DialogResult.OK) _ = AddFilesAsync(d.FileNames);
            }
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Bitmap)
                ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { _ = AddFilesAsync(files); return; }
            if (e.Data.GetData(DataFormats.Bitmap) is Image img) AddImage(img, "dropped");
        }

        /// <summary>One file read off the window's thread: a picture, a PDF, a text document, or why not.</summary>
        private sealed class Read
        {
            public ImageAttachment Image;
            public DocumentAttachment Document;
            /// <summary>For a PDF: its text, read by PdfPig, for "Send as text only".</summary>
            public PdfChoice Pdf;
            public string Problem;
            public bool NotSupported;
        }

        /// <summary>
        /// Adds pictures and documents. The files are read off the window's thread
        /// (a 20 MB spreadsheet takes a while), then added here, within the limits;
        /// one line says what was left out and why. Returns when they are added.
        /// </summary>
        internal Task AddFilesAsync(IEnumerable<string> paths)
        {
            var list = paths.ToList();
            if (list.Count == 0) return Task.CompletedTask;
            _adding = true;
            Status("Reading " + (list.Count == 1 ? Path.GetFileName(list[0]) : list.Count + " files") + "…");

            // As with a reply: the result is handed back to the window's thread
            // explicitly. Relying on await to come back put the thumbnails on a
            // worker thread in testing, and Windows then refused later windows.
            var done = new TaskCompletionSource<bool>();
            Task.Run(() => list.Select(ReadFile).ToList()).ContinueWith(t =>
            {
                var posted = OnUi(() =>
                {
                    try
                    {
                        _adding = false;
                        if (t.Status == TaskStatus.RanToCompletion) AddReads(t.Result);
                        else Status("The files could not be read: " + (t.Exception?.InnerException?.Message ?? "unknown error"), problem: true);
                    }
                    catch (Exception ex)
                    {
                        Status("The files could not be added: " + ex.Message, problem: true);
                    }
                    finally
                    {
                        done.TrySetResult(true);
                    }
                });
                if (!posted) done.TrySetResult(false); // the window was closed meanwhile
            }, TaskScheduler.Default);
            return done.Task;
        }

        private void AddReads(List<Read> reads)
        {
            var problems = new List<string>();
            var unsupported = 0;
            foreach (var r in reads)
            {
                if (r.NotSupported) { unsupported++; continue; }
                if (r.Problem != null) { problems.Add(r.Problem); continue; }
                if (r.Image != null)
                {
                    if (_pending.Count >= ChatImages.MaxPerMessage) { problems.Add("At most " + ChatImages.MaxPerMessage + " pictures per message."); continue; }
                    _pending.Add(r.Image);
                }
                else if (r.Document != null)
                {
                    if (_pendingDocs.Count >= MaxDocsPerMessage) { problems.Add("At most " + MaxDocsPerMessage + " documents per message."); continue; }
                    var pdfBytes = _pendingDocs.Where(d => d.Data != null).Sum(d => (long)d.Data.Length) + (r.Document.Data?.Length ?? 0);
                    if (pdfBytes > MaxPdfBytesPerMessage)
                    {
                        problems.Add(r.Document.FileName + " left out: the PDFs in one message can be " + (MaxPdfBytesPerMessage / (1024 * 1024)) + " MB together.");
                        continue;
                    }
                    _pendingDocs.Add(r.Document);
                    if (r.Pdf != null) _pdf[r.Document] = r.Pdf;
                }
            }
            if (unsupported > 0)
                problems.Add(unsupported == 1 ? "One file is of a kind that cannot be attached." : unsupported + " files are of a kind that cannot be attached.");
            var unsendable = UnsendablePdfProblem();
            if (unsendable != null) problems.Add(unsendable);

            _sizeWarned = false;
            RefreshStrip();
            if (problems.Count > 0) Status(string.Join("  ", problems.Distinct()), problem: true);
            else if (_pending.Count + _pendingDocs.Count > 0) Status(PendingLine());
            FocusInput();
        }

        /// <summary>Reads one file. Runs off the window's thread: touches no control and no field.</summary>
        private static Read ReadFile(string path)
        {
            try
            {
                var reason = ChatImages.UnreadablePictureReason(path);
                if (reason != null) return new Read { Problem = reason };

                if (ChatImages.IsImageFile(path))
                {
                    var img = ChatImages.FromFile(path, out var problem);
                    return img != null ? new Read { Image = img } : new Read { Problem = problem };
                }

                var name = Path.GetFileName(path);
                if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var info = new FileInfo(path);
                    if (info.Length > MaxPdfBytesPerMessage)
                        return new Read { Problem = name + " is larger than " + (MaxPdfBytesPerMessage / (1024 * 1024)) + " MB." };
                    var bytes = File.ReadAllBytes(path);
                    if (!ChatDocumentText.LooksLikePdf(bytes)) return new Read { Problem = name + " is not a PDF file." };
                    var pdf = PdfChoice.Read(bytes);
                    return new Read
                    {
                        Document = new DocumentAttachment
                        {
                            FileName = name, Data = bytes, MimeType = "application/pdf",
                            FileSize = bytes.Length, Pages = pdf.Pages > 0 ? pdf.Pages : ChatDocumentText.CountPdfPages(bytes)
                        },
                        Pdf = pdf
                    };
                }

                // memoQ's own bilingual files are XLIFF inside.
                var asText = string.Equals(Path.GetExtension(path), ".mqxliff", StringComparison.OrdinalIgnoreCase)
                    ? CopyAs(path, ".xliff") : null;
                try
                {
                    var source = asText ?? path;
                    if (!ChatDocumentText.IsDocumentFile(source)) return new Read { NotSupported = true };
                    var text = ChatDocumentText.ExtractText(source);
                    return new Read { Document = new DocumentAttachment { FileName = name, ExtractedText = text, FileSize = new FileInfo(path).Length } };
                }
                finally
                {
                    if (asText != null) try { File.Delete(asText); } catch { }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException
                                       || ex is NotSupportedException || ex is System.Xml.XmlException || ex is InvalidDataException)
            {
                return new Read { Problem = Path.GetFileName(path) + ": " + ex.Message };
            }
        }

        private static string CopyAs(string path, string extension)
        {
            var temp = Path.Combine(Path.GetTempPath(), "sv-chat-" + Guid.NewGuid().ToString("N") + extension);
            File.Copy(path, temp);
            return temp;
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
            _sizeWarned = false;
            RefreshStrip();
            Status(PendingLine());
            FocusInput();
        }

        private string PendingLine()
        {
            var parts = new List<string>();
            if (_pending.Count > 0) parts.Add(_pending.Count == 1 ? "1 picture" : _pending.Count + " pictures");
            if (_pendingDocs.Count > 0) parts.Add(_pendingDocs.Count == 1 ? "1 document" : _pendingDocs.Count + " documents");
            return string.Join(" and ", parts) + " will go with your next message.";
        }

        /// <summary>
        /// Name the documents the next questions still send, each with how many
        /// more questions it goes with (211): the chip leaves the strip on Send,
        /// but its document goes with the next two questions too. Read from the
        /// window as it is sent, where a question left unanswered is joined to
        /// the next one, so the count matches what goes.
        /// </summary>
        internal void ShowStillSent()
        {
            var line = ChatAttachmentCost.StillSentLine(ChatAttachmentCost.StillSent(Window(_messages)));
            _stillSent.Text = line ?? "";
            _stillSent.Visible = line != null;
            _tips.SetToolTip(_stillSent, line == null ? null : line + Environment.NewLine + Environment.NewLine + ChatAttachmentCost.StillSentExplained);
        }

        /// <summary>What a document chip says under its name.</summary>
        internal static string DocumentDetail(DocumentAttachment d)
        {
            var size = ChatDocumentText.FormatFileSize(d.FileSize);
            if (d.Data != null || d.StoredFile != null)
                return d.Pages > 0 ? d.Pages + (d.Pages == 1 ? " page · " : " pages · ") + size : "PDF · " + size;
            var words = (d.ExtractedText?.Length ?? 0) / 6;
            return "≈ " + words.ToString("N0", CultureInfo.CurrentCulture) + " words";
        }

        /// <summary>The attachments under the box, each with ✕ to take it off again.</summary>
        private void RefreshStrip()
        {
            _attachStrip.SuspendLayout();
            foreach (var c in _attachStrip.Controls.Cast<Control>().ToList()) { _attachStrip.Controls.Remove(c); c.Dispose(); }
            foreach (var img in _pending)
            {
                var chip = new Panel { Width = Dpi.Scale(76), Height = Dpi.Scale(74), Margin = new Padding(0, 0, Dpi.Scale(6), 0), BackColor = SystemColors.Window };
                var thumb = ChatImages.Thumbnail(img.Data, Dpi.Scale(64));
                var pic = new PictureBox { Image = thumb, SizeMode = PictureBoxSizeMode.CenterImage, Bounds = new Rectangle(Dpi.Scale(2), Dpi.Scale(2), Dpi.Scale(72), Dpi.Scale(56)) };
                pic.Disposed += (s, e) => thumb?.Dispose();
                var remove = new LinkLabel { Text = "✕ remove", AutoSize = true, Location = new Point(Dpi.Scale(4), Dpi.Scale(57)), LinkColor = SystemColors.HotTrack };
                var captured = img;
                remove.LinkClicked += (s, e) => { _pending.Remove(captured); _sizeWarned = false; RefreshStrip(); Status(_pending.Count + _pendingDocs.Count > 0 ? PendingLine() : Hint); };
                _tips.SetToolTip(pic, img.FileName + " (" + img.Width + " × " + img.Height + ")");
                _tips.SetToolTip(remove, "Remove this attachment");
                chip.Controls.Add(pic);
                chip.Controls.Add(remove);
                _attachStrip.Controls.Add(chip);
            }
            foreach (var doc in _pendingDocs)
            {
                var chip = new Panel { Width = Dpi.Scale(190), Height = Dpi.Scale(74), Margin = new Padding(0, 0, Dpi.Scale(6), 0), BackColor = SystemColors.Window };
                var title = new Label { Text = "📄 " + doc.FileName, AutoEllipsis = true, Bounds = new Rectangle(Dpi.Scale(4), Dpi.Scale(6), Dpi.Scale(182), Dpi.Scale(20)) };
                var detail = new Label { Text = DocumentDetail(doc), ForeColor = SystemColors.GrayText, Bounds = new Rectangle(Dpi.Scale(4), Dpi.Scale(28), Dpi.Scale(182), Dpi.Scale(20)) };
                var captured = doc;
                var isPdf = _pdf.TryGetValue(doc, out var choice);
                var remove = new LinkLabel { Text = isPdf ? "✕" : "✕ remove", AutoSize = true, LinkColor = SystemColors.HotTrack };
                remove.Location = new Point(Dpi.Scale(isPdf ? 168 : 4), Dpi.Scale(52));
                remove.LinkClicked += (s, e) => { _pendingDocs.Remove(captured); _pdf.Remove(captured); _sizeWarned = false; RefreshStrip(); Status(_pending.Count + _pendingDocs.Count > 0 ? PendingLine() : Hint); };
                _tips.SetToolTip(remove, "Remove this attachment (" + doc.FileName + ")");
                _tips.SetToolTip(title, isPdf ? doc.FileName + Environment.NewLine + PdfTip(doc, choice) : doc.FileName);
                if (isPdf) chip.Controls.Add(PdfModeLink(doc, choice));
                chip.Controls.Add(title);
                chip.Controls.Add(detail);
                chip.Controls.Add(remove);
                _attachStrip.Controls.Add(chip);
            }
            _attachStrip.Visible = _pending.Count + _pendingDocs.Count > 0;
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
            private readonly FlowLayoutPanel _docs;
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

                if (m.HasDocuments)
                {
                    _docs = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = BackColor, Margin = Padding.Empty };
                    var dir = owner._currentDir;
                    foreach (var d in m.Documents)
                    {
                        // A PDF says how it went, as PDF or as text (211); worked out from
                        // the document itself, so chats saved before say it too.
                        var how = ChatAttachmentCost.SentAs(d);
                        var label = "📄 " + d.FileName + "  (" + DocumentDetail(d) + (how != null ? ", " + how : "") + ")";
                        var file = d.StoredFile != null && dir != null ? Path.Combine(dir, ChatStore.FilesFolder, d.StoredFile) : null;
                        if (file != null && File.Exists(file))
                        {
                            var link = new LinkLabel { Text = label, AutoSize = true, Margin = new Padding(0, 0, 12, 4), LinkColor = SystemColors.HotTrack };
                            // Our own saved copy (a .pdf we wrote): open it in the PDF reader.
                            link.LinkClicked += (s, e) => { try { System.Diagnostics.Process.Start(file); } catch { } };
                            _docs.Controls.Add(link);
                        }
                        else
                        {
                            _docs.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 0, 12, 4) });
                        }
                    }
                    Controls.Add(_docs);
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

                // Last: at any size but 100% this resizes the text at once, and the
                // layout that follows needs every part above (27 Nov: a reply at 120%
                // crashed here when it came before the links).
                SetZoom(owner.Zoom);
            }

            /// <summary>Draws the text at this zoom and lets the message grow or shrink to fit it.</summary>
            public void SetZoom(float zoom)
            {
                if (Math.Abs(_text.ZoomFactor - zoom) < 0.001f) return;
                _text.ZoomFactor = zoom;
                _text.RequestResize();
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
                if (_links == null) return; // still being built
                var y = _who.Bottom + 2;
                if (_pics != null)
                {
                    _pics.MaximumSize = new Size(Math.Max(50, Width - Padding.Horizontal), 0);
                    _pics.Location = new Point(Padding.Left, y);
                    y = _pics.Bottom + 2;
                }
                if (_docs != null)
                {
                    _docs.MaximumSize = new Size(Math.Max(50, Width - Padding.Horizontal), 0);
                    _docs.Location = new Point(Padding.Left, y);
                    y = _docs.Bottom + 2;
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
        /// The conversation: scrolls with the mouse wheel, and with Ctrl held changes
        /// the text size instead (the messages pass their wheel to it, so this works
        /// wherever the pointer is).
        /// </summary>
        private sealed class ChatFlow : FlowLayoutPanel
        {
            /// <summary>Called with +1 / -1 per notch while Ctrl is held.</summary>
            public Action<int> ZoomWheel;

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                if ((ModifierKeys & Keys.Control) != 0 && ZoomWheel != null)
                {
                    ZoomWheel(Math.Sign(e.Delta));
                    if (e is HandledMouseEventArgs h) h.Handled = true;
                    return;
                }
                base.OnMouseWheel(e);
            }
        }

        /// <summary>
        /// A read-only rich text box that grows to its text and passes the mouse
        /// wheel to the conversation, so scrolling (and Ctrl+wheel for text size)
        /// works wherever the pointer is; the box never zooms itself.
        /// </summary>
        private sealed class ChatTextBox : FastRichTextBox
        {
            private const int WM_MOUSEWHEEL = 0x020A;
            private const int EM_REQUESTRESIZE = 0x0400 + 65;

            /// <summary>Asks the box to report its content height again (ContentsResized), after a zoom.</summary>
            public void RequestResize()
            {
                if (IsHandleCreated) SendMessage(Handle, EM_REQUESTRESIZE, IntPtr.Zero, IntPtr.Zero);
            }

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
