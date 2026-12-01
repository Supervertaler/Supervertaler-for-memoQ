using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Supervertaler.MemoQ.Core;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// Where Supervertaler Chat sits in the editor window, by the window's width
    /// (Michael, 26 Nov 2026: a big office screen and a laptop, the same window):
    ///
    ///   - Wide: the chat is a column on the right, beside the prompt; both are in
    ///     view. The divider can be dragged, and its width is remembered.
    ///   - Narrow: the chat and the prompt share the space as two tabs, Prompt and
    ///     Chat. Choosing a prompt in the tree shows Prompt; choosing a folder, or
    ///     nothing, shows Chat.
    ///   - Popped out (either width): the chat is in a small window of its own
    ///     (<see cref="ChatPopout"/>), for beside the memoQ grid; closing that
    ///     window puts it back.
    ///
    /// The switch is by the width of the area right of the tree, in logical pixels,
    /// so a laptop at 150% Windows scaling counts as narrow however many pixels it
    /// has. It has a gap between the two thresholds, so a window sitting on the
    /// boundary does not flip back and forth. Switching moves nothing but panel
    /// visibility: the conversation, a reply on its way and the text being typed
    /// stay as they are.
    /// </summary>
    internal sealed partial class MainForm
    {
        /// <summary>Wide from this width (logical px of the area right of the tree)...</summary>
        internal const int WideFrom = 1000;

        /// <summary>...and narrow again below this one.</summary>
        internal const int NarrowBelow = 920;

        private const int MinChatWidth = 340;
        private const int MinPromptWidth = 420;

        /// <summary>Set by Program for <c>--chat</c>: open on the chat.</summary>
        internal bool OpenChatOnStart { get; set; }

        private ChatPanel _chat;
        private SplitContainer _promptChat;
        private ToolStrip _viewTabs;
        private ToolStripButton _tabPrompt;
        private ToolStripButton _tabChat;
        private ChatPopout _popout;

        // The layout's state: which mode, and in the narrow mode which pane. Each is
        // needed to keep the choice stable between resizes.
        private bool _wide = true;
        private bool _layoutKnown;
        private bool _narrowShowsChat = true;
        private bool _promptPaneEmpty = true;
        private bool _arranging;

        /// <summary>
        /// The chat column's width in the wide layout, logical px, once the user has
        /// dragged the divider (saved in window.txt). Until then the chat and the
        /// prompt share the space evenly (Michael, 27 Nov 2026: the chat was narrow
        /// beside a wide prompt).
        /// </summary>
        internal int ChatWidthLogical { get; set; }

        /// <summary>True once the user has dragged the divider: then <see cref="ChatWidthLogical"/> holds.</summary>
        internal bool ChatWidthChosen { get; set; }

        /// <summary>True when the chat is beside the prompt (for tests and the menu).</summary>
        internal bool ChatIsWide => _wide;

        private Control BuildChatArea(Control promptPane)
        {
            var host = new Panel { Dock = DockStyle.Fill };

            _promptChat = new SplitContainer
            {
                Dock = DockStyle.Fill,
                FixedPanel = FixedPanel.Panel2,
                BackColor = Ui.Chrome
            };
            _promptChat.Panel1.Controls.Add(promptPane);

            _chat = new ChatPanel { Dock = DockStyle.Fill };
            _chat.PopOutClicked += (s, e) => { if (_popout == null) PopOutChat(); else PutChatBack(closeWindow: true); };
            _promptChat.Panel2.Controls.Add(_chat);
            _promptChat.SplitterMoved += (s, e) =>
            {
                // Only a drag by the user is a width to remember: the splitter also
                // moves whenever the window is resized or the layout is arranged.
                if (Control.MouseButtons != MouseButtons.Left) return;
                if (_arranging || !_wide || _popout != null || _promptChat.Panel2Collapsed || _promptChat.Panel1Collapsed) return;
                ChatWidthLogical = ToLogical(_promptChat.Panel2.Width);
                ChatWidthChosen = true;
            };

            _viewTabs = new ToolStrip
            {
                Dock = DockStyle.Top,
                GripStyle = ToolStripGripStyle.Hidden,
                RenderMode = ToolStripRenderMode.System,
                BackColor = Ui.Chrome,
                Visible = false,
                Padding = new Padding(6, 2, 6, 2)
            };
            _tabPrompt = new ToolStripButton("Prompt");
            _tabChat = new ToolStripButton("Chat");
            _tabPrompt.Click += (s, e) => { _narrowShowsChat = false; ArrangeChat(); };
            _tabChat.Click += (s, e) => ShowChat();
            _viewTabs.Items.Add(_tabPrompt);
            _viewTabs.Items.Add(_tabChat);

            host.Controls.Add(_promptChat);
            host.Controls.Add(_viewTabs);
            host.Resize += (s, e) => ApplyChatLayout();

            // A prompt chosen in the tree is the prompt to look at; a folder (or
            // nothing) leaves the space to the chat. After TreeAfterSelect, which
            // decides whether the prompt pane is empty.
            _tree.AfterSelect += (s, e) =>
            {
                _narrowShowsChat = _promptPaneEmpty;
                ArrangeChat();
            };

            return host;
        }

        // Dpi, not DeviceDpi, which answers 96 here whatever the screen.
        private static int ToLogical(int px) => Dpi.ToLogical(px);
        private static int ToPixels(int logical) => Dpi.Scale(logical);

        /// <summary>Chooses wide or narrow from the space available, then arranges.</summary>
        internal void ApplyChatLayout()
        {
            if (_promptChat == null) return;
            var width = ToLogical(_promptChat.Parent?.ClientSize.Width ?? 0);
            if (width <= 0) return;

            bool wide;
            if (!_layoutKnown) wide = width >= (WideFrom + NarrowBelow) / 2;
            else wide = _wide ? width >= NarrowBelow : width >= WideFrom;

            if (!_layoutKnown)
            {
                // Opening narrow: the chat if no prompt is open, else the prompt.
                _narrowShowsChat = _promptPaneEmpty;
            }
            _layoutKnown = true;
            _wide = wide;
            ArrangeChat();
        }

        private void ArrangeChat()
        {
            if (_promptChat == null) return;
            _arranging = true;
            try
            {
                // Un-collapse first: a SplitContainer cannot have both panels collapsed,
                // and collapsing one while the other is collapsed un-collapses that one.
                _promptChat.Panel1Collapsed = false;
                _promptChat.Panel2Collapsed = false;

                if (_popout != null)
                {
                    _viewTabs.Visible = false;
                    _promptChat.Panel2Collapsed = true;
                    return;
                }

                if (_wide)
                {
                    _viewTabs.Visible = false;
                    var total = _promptChat.Width;
                    var chat = ChatWidthChosen
                        ? ToPixels(Math.Max(MinChatWidth, ChatWidthLogical))
                        : Math.Max(ToPixels(MinChatWidth), (total - _promptChat.SplitterWidth) / 2);
                    chat = Math.Min(chat, total - ToPixels(MinPromptWidth) - _promptChat.SplitterWidth);
                    if (chat > 0)
                        _promptChat.SplitterDistance = Math.Max(1, total - chat - _promptChat.SplitterWidth);
                    return;
                }

                _viewTabs.Visible = true;
                _tabChat.Checked = _narrowShowsChat;
                _tabPrompt.Checked = !_narrowShowsChat;
                if (_narrowShowsChat) _promptChat.Panel1Collapsed = true;
                else _promptChat.Panel2Collapsed = true;
            }
            finally
            {
                _arranging = false;
            }
        }

        /// <summary>
        /// Brings the chat into view and puts the cursor in its box: the menu item,
        /// the Chat tab, <c>--chat</c>, and a second start with <c>--chat</c>.
        /// </summary>
        internal void ShowChat()
        {
            if (_popout != null)
            {
                if (_popout.WindowState == FormWindowState.Minimized) _popout.WindowState = FormWindowState.Normal;
                _popout.Activate();
                _chat.FocusInput();
                return;
            }
            _narrowShowsChat = true;
            ArrangeChat();
            _chat.FocusInput();
        }

        /// <summary>Moves the chat into a small window of its own, to the right of the editor where there is room.</summary>
        private void PopOutChat()
        {
            if (_popout != null) return;
            var popout = new ChatPopout(() => PutChatBack(closeWindow: false));

            var screen = Screen.FromControl(this).WorkingArea;
            var size = new Size(ToPixels(520), Math.Min(screen.Height, Math.Max(ToPixels(560), Height)));
            var x = Right + size.Width <= screen.Right ? Right : Math.Max(screen.Left, screen.Right - size.Width);
            var y = Math.Max(screen.Top, Math.Min(Top, screen.Bottom - size.Height));
            popout.Bounds = new Rectangle(new Point(x, y), size);

            _promptChat.Panel2.Controls.Remove(_chat);
            popout.Controls.Add(_chat);
            _chat.PoppedOut = true;
            _popout = popout;
            ArrangeChat();
            popout.Show();
            _chat.FocusInput();
        }

        /// <summary>
        /// Puts the chat back beside (or under the Chat tab of) the prompt. From the
        /// ⇲ button and from the editor closing, with <paramref name="closeWindow"/>;
        /// from the small window being closed, without (it is closing already).
        /// </summary>
        private void PutChatBack(bool closeWindow)
        {
            var popout = _popout;
            if (popout == null) return;
            _popout = null;

            popout.Controls.Remove(_chat);
            _chat.PoppedOut = false;
            if (!_chat.IsDisposed) _promptChat.Panel2.Controls.Add(_chat);
            if (closeWindow && !popout.IsDisposed) popout.Close();

            if (IsDisposed || Disposing) return;
            _narrowShowsChat = true;
            ArrangeChat();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg != 0 && m.Msg == EditorWindow.ShowChatMessage)
            {
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                ShowChat();
                return;
            }
            base.WndProc(ref m);
        }
    }
}
