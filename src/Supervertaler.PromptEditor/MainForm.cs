using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Supervertaler.Core;
using Supervertaler.MemoQ.Core;
using Supervertaler.MemoQ.Settings;
using Supervertaler.Core.Models;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// The editor window.
    ///
    /// Every read and write goes through <see cref="PromptLibrary"/> from Core —
    /// the same parser and writer both plugins use. Nothing here knows what a
    /// frontmatter block looks like, which is the entire design: a second
    /// implementation of the format is how keys got silently deleted before.
    /// </summary>
    internal sealed partial class MainForm : Form
    {
        private readonly PromptLibrary _library = new PromptLibrary();

        /// <summary>
        /// Whether the library tree draws the dotted connector lines.
        ///
        /// <para>Tentatively false. They are clear about what contains what,
        /// which is worth something in a tree this deep, and they are also the
        /// single most dated thing in the window. Flip to true to have them
        /// back: the indent and the full-row selection follow this, so nothing
        /// else has to change.</para>
        /// </summary>
        private const bool TreeLines = false;

        private TreeView _tree;
        private TextBox _name;
        private TextBox _description;
        private ComboBox _app;
        private NumericUpDown _sortOrder;
        private Label _category;
        private Label _preserved;
        private RichTextBox _editor;
        private TableLayoutPanel _promptFields;

        /// <summary>Shown in the editing pane when nothing is open in it.</summary>
        private Label _empty;

        /// <summary>
        /// The bank article open in the editor, or null when a prompt is. Only one
        /// of the three can be open, and which one decides what Save writes -
        /// so it is one field each rather than a flag saying which to believe.
        /// </summary>
        private string _articlePath;

        /// <summary>
        /// Set beside <see cref="_articlePath"/> when the open article is one of the
        /// project's own files (the tree's "This project" section), with the version
        /// it was read at: those are saved with a version check and a backup, since
        /// a project manager or another program may change them meanwhile.
        /// </summary>
        private ProjectFiles.Entry _articleEntry;
        private string _articleVersion;

        private ListBox _warnings;
        private ToolStripButton _save;
        private ToolStripDropDownButton _insert;
        private ToolStripStatusLabel _status;
        private JobPanel.Field _project;
        private ToolStripButton _mcpMode;
        private int _iconSize = 16;

        private JobPanel _job;
        private JobPanel.Field _prompt;
        private JobPanel.Field _memoryBank;
        private JobPanel.Field _termbases;
        private JobPanel.Field _model;
        private ToolStripStatusLabel _dirtyLabel;
        private SplitContainer _split;

        private readonly Timer _highlightTimer = new Timer { Interval = 350 };
        private Font _editorFont;

        private PromptTemplate _current;
        private bool _loading;

        /// <summary>
        /// Set while the syntax highlighter is repainting.
        ///
        /// A RichTextBox raises TextChanged for SelectionColor and SelectionFont,
        /// so the highlighter's own repaint arrived as if the user had typed. That
        /// marked an untouched prompt as modified within 350ms of opening it, and
        /// it restarted the debounce timer, which fired the highlighter, which
        /// raised TextChanged again - a loop that re-highlighted the whole
        /// document three times a second for as long as the editor was open, and
        /// made "Save changes?" unanswerable: discarding cleared the flag and the
        /// next tick set it again.
        /// </summary>
        private bool _highlighting;
        private bool _dirty;

        private string _openAtRelativePath;

        /// <summary>What the last retag moved, so a reload can follow the file it had open.</summary>
        private List<Supervertaler.Core.PromptLibrary.Retagged> _lastRetag =
            new List<Supervertaler.Core.PromptLibrary.Retagged>();

        public MainForm(string openAtRelativePath)
        {
            // The shell's own dialog font, before anything else is built: every
            // control created below inherits it. See Ui.Default.
            Font = Ui.Default;

            // The ground behind the strips and in every gap between panels. The
            // tree and the editor paint themselves white on top of it.
            BackColor = Ui.Chrome;
            _openAtRelativePath = openAtRelativePath;
            BuildUi();
            RetagPromptFiles();
            LoadTree();
            SelectStartPrompt();
        }

        /// <summary>
        /// What the window opens on: the prompt it was asked to open, else the
        /// active prompt, else the Default Translation Prompt; never an empty pane
        /// (Michael, 27 Nov 2026).
        /// </summary>
        private void SelectStartPrompt()
        {
            if (!string.IsNullOrWhiteSpace(_openAtRelativePath)) SelectPrompt(_openAtRelativePath);
            if (_tree.SelectedNode?.Tag is PromptTemplate) return;
            SelectPrompt(SharedSettings.PromptPath);
            if (_tree.SelectedNode?.Tag is PromptTemplate) return;
            var shipped = AllNodes(_tree.Nodes).FirstOrDefault(n => n.Tag is PromptTemplate p
                && string.Equals(p.Name, "Default Translation Prompt", StringComparison.OrdinalIgnoreCase)
                && (p.RelativePath ?? "").StartsWith("Translate", StringComparison.OrdinalIgnoreCase));
            if (shipped != null) { _tree.SelectedNode = shipped; shipped.EnsureVisible(); }
        }

        /// <summary>
        /// Gives every prompt file the marker its app field says it should have,
        /// and repairs the active-prompt setting for anything that moved.
        ///
        /// Cheap and idempotent, so it runs at every start rather than once behind
        /// a flag: a prompt whose product changed in another session, or a file
        /// renamed by hand in Explorer, is corrected the next time the editor
        /// opens. Nothing is renamed unless the marker is actually wrong.
        ///
        /// One thing this cannot repair is the Trados plugin's own record of its
        /// selected prompt, which lives in its settings and is not ours to write.
        /// A Trados-only prompt that gets its marker for the first time therefore
        /// has to be re-selected there once.
        /// </summary>
        private void RetagPromptFiles()
        {
            try
            {
                // The built-in prompts are not RetagFiles' to rename - their names
                // belong to the definitions - so they are brought into line first,
                // by the definitions themselves.
                _library.SyncDefaultPromptApps();

                var moved = _library.RetagFiles();
                _lastRetag = moved;
                if (moved.Count == 0) return;

                var active = SharedSettings.PromptPath;
                foreach (var m in moved)
                {
                    if (string.Equals(m.OldRelativePath, active, StringComparison.OrdinalIgnoreCase))
                    {
                        SharedSettings.PromptPath = m.NewRelativePath;
                        break;
                    }
                }

                // Anything opened by path from the command line moved too.
                if (_openAtRelativePath != null)
                {
                    foreach (var m in moved)
                    {
                        if (string.Equals(m.OldRelativePath, _openAtRelativePath, StringComparison.OrdinalIgnoreCase))
                        {
                            _openAtRelativePath = m.NewRelativePath;
                            break;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // A library that cannot be tidied is still a library worth opening.
            }
        }

        // -- construction --------------------------------------------------

        private void BuildUi()
        {
            // Scale from an explicit 96 DPI baseline. The manifest declares the
            // process DPI-aware, which stops Windows stretching the window into
            // blur — but it also means nothing scales the layout for us any
            // more. A designer-generated form would carry AutoScaleDimensions
            // from its .Designer.cs; this one is built in code, so it says so
            // here. Without both halves the window is crisp and half-size on a
            // 150% display.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            // The version in the title bar, so "which version am I on" has an answer
            // at a glance - after an update, and when a customer asks for support.
            Text = "Supervertaler for memoQ – v" + UpdateCheck.CurrentVersion();
            Width = 1180;
            Height = 760;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(820, 520);

            AppIcon.Apply(this);

            // Flat chrome instead of the Office 2003 gradients WinForms defaults
            // to. Set on the manager rather than per strip so that drop-downs,
            // which are created by the framework rather than by us, match.
            ToolStripManager.Renderer = new FlatStrips();

            _editorFont = new Font("Consolas", 10.5f);
            // The real DPI: DeviceDpi says 96 here whatever the screen (see Dpi).
            _iconSize = Glyphs.SizeFor(Dpi.System);

            // A menu bar rather than one strip of eleven buttons. The strip had
            // come to hold file operations, editing helpers, memoQ integration and
            // settings side by side with nothing to say which was which, and the
            // settings end of it is still growing. Menus group by purpose and cost
            // no width; the toolbar keeps only what is reached for constantly.
            var menu = new MenuStrip();

            var fileMenu = new ToolStripMenuItem("&File");
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("&New prompt", null, (s, e) => NewPrompt())
            {
                ShortcutKeys = Keys.Control | Keys.N
            });
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("New &folder", null, (s, e) => NewFolder()));
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("&Delete", null, (s, e) => DeleteSelected()));
            fileMenu.DropDownItems.Add(new ToolStripSeparator());

            // Ctrl+S is already handled in the form's KeyDown. Declaring it as a
            // real shortcut here too would save twice on one keystroke, so this
            // only advertises it.
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("&Save", null, (s, e) => Save())
            {
                ShortcutKeyDisplayString = "Ctrl+S"
            });
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("&Reload from disk", null, (s, e) => Reload())
            {
                ShortcutKeys = Keys.F5
            });
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("Open library f&older", null, (s, e) => OpenLibraryFolder()));
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, (s, e) => Close()));

            var memoqMenu = new ToolStripMenuItem("&memoQ");
            // Named for the feature, not for what it does. AutoPrompt is what the
            // Trados plugin calls it in every string it shows, and what the docs
            // and the website call it, so a user who has read about AutoPrompt
            // finds a button called AutoPrompt. The tooltip carries the
            // explanation the name drops.
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&Chat with the AI", null, (s, e) => ShowChat())
            {
                ToolTipText = "Shows Supervertaler Chat in this window"
            });
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&Sync with memoQ now", null, (s, e) => SyncProject()));
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&FigureLens…", null, (s, e) => ShowImages()));
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&AutoPrompt…", null, (s, e) => DraftForProject())
            {
                ToolTipText = "AutoPrompt: have the AI write a prompt tailored to the document open in memoQ"
            });
            _sendItem = new ToolStripMenuItem("Send staged translations to &memoQ…", null, async (s, e) => await SendToMemoQAsync())
            {
                ToolTipText = "Puts the staged translations into the document open in memoQ: resets every row's status "
                            + "to Not started and runs memoQ's Pre-translate for you"
            };
            memoqMenu.DropDownItems.Add(_sendItem);
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&Remove MT marks from an exported file…", null, async (s, e) => await RemoveMtMarksAsync())
            {
                ToolTipText = "Clean a memoQ XLIFF you exported, so that its rows no longer say they came from machine translation"
            });
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("Remove MT marks from a &Trados return package…", null, async (s, e) => await RemoveTradosMtMarksAsync())
            {
                ToolTipText = "Clean the return package (.sdlrpx) memoQ made for a Trados package, so that Trados "
                            + "no longer shows AT on its rows. Nothing in memoQ needs to change"
            });
            memoqMenu.DropDownItems.Add(new ToolStripSeparator());
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&Termbases…", null, (s, e) => ShowTermbases())
            {
                ToolTipText = "The termbases shared with Supervertaler for Trados: which ones memoQ "
                            + "consults in this project, their rank, and which reach the model"
            });
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&Termbase from this prompt's terms…", null, (s, e) => ExportToTermbase()));
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("Choose the active &prompt…", null, (s, e) => ChoosePrompt()));
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("Choose the active memory &bank…", null, (s, e) => ChooseMemoryBank()));
            memoqMenu.DropDownItems.Add(new ToolStripSeparator());
            memoqMenu.DropDownItems.Add(new ToolStripMenuItem("&Activity…", null, (s, e) => ShowActivity())
            {
                ShortcutKeys = Keys.Control | Keys.L,
                ToolTipText = "What the plugin is doing, live. memoQ's own progress dialog says only \"Processing\"."
            });

            // The first setting to move out of memoQ's dialog. It says how you are
            // working at this moment, chat-driven or key-driven, which is not a
            // property of any one project.
            var bridgeMode = new ToolStripMenuItem("&Pre-translate via Claude Desktop (MCP)")
            {
                CheckOnClick = true,
                Checked = SharedSettings.BridgeMode,
                ToolTipText = "On: Pre-translate hands the segments to the chat and inserts what it stages back. "
                    + "Off: Pre-translate calls the model with the API key set in memoQ."
            };
            bridgeMode.CheckedChanged += (s, e) =>
            {
                if (SharedSettings.BridgeMode == bridgeMode.Checked) return;
                SharedSettings.BridgeMode = bridgeMode.Checked;
                _status.Text = bridgeMode.Checked
                    ? "Pre-translate will hand segments to Claude Desktop."
                    : "Pre-translate will call the model directly.";

                // The same setting now has two controls. Neither owns it - the
                // file does - so each follows the other rather than trying to be
                // the source of truth. The guards above and in the toolbar's
                // handler are what stops the two bouncing.
                if (_mcpMode != null && _mcpMode.Checked != bridgeMode.Checked)
                    _mcpMode.Checked = bridgeMode.Checked;
            };

            var settingsMenu = new ToolStripMenuItem("&Settings");
            settingsMenu.DropDownItems.Add(new ToolStripMenuItem("&Translation settings…", null, (s, e) => ShowSettings()));
            settingsMenu.DropDownItems.Add(new ToolStripSeparator());

            // Also on the menu itself, not only inside the dialog: this is the one
            // that gets flipped between jobs rather than set once.
            settingsMenu.DropDownItems.Add(bridgeMode);

            // The shortcut's off switch, here as well as in memoQ's own settings
            // dialog, because this window is where terminology is managed and
            // that dialog is four clicks inside Project home.
            var quickTerm = new ToolStripMenuItem("Alt+Up adds a &term in memoQ") { CheckOnClick = true };
            quickTerm.ToolTipText =
                "Select a word in memoQ's grid, press Alt+Up, select its translation, press Alt+Up again."
                + Environment.NewLine + Environment.NewLine
                + "The shortcut is live only while memoQ is in front; everywhere else Alt+Up is unchanged.";
            quickTerm.CheckedChanged += (s, e) =>
            {
                if (SharedSettings.QuickTermHotkey == quickTerm.Checked) return;
                SharedSettings.QuickTermHotkey = quickTerm.Checked;
                _status.Text = quickTerm.Checked
                    ? "Alt+Up in memoQ collects a term for the project termbase."
                    : "Alt+Up in memoQ does nothing; add terms from Translation results instead.";
            };
            settingsMenu.DropDownItems.Add(quickTerm);

            settingsMenu.DropDownItems.Add(new ToolStripSeparator());

            // Claude Desktop installs its own bundle and needs nothing from us.
            // ChatGPT has no equivalent, so this is where that gap is filled -
            // and it belongs on the same menu as the bridge switch, since the two
            // are the same subject: which assistant is driving memoQ.
            settingsMenu.DropDownItems.Add(new ToolStripMenuItem("&Connect AI assistant…", null, (s, e) => ConnectAiAssistant())
            {
                ToolTipText = "Let ChatGPT desktop or Claude Desktop work with the project open in memoQ."
            });



            // memoQ's dialog writes the same file, so re-read on opening rather
            // than trust what this menu was last showing.
            settingsMenu.DropDownOpening += (s, e) =>
            {
                bridgeMode.Checked = SharedSettings.BridgeMode;
                quickTerm.Checked = SharedSettings.QuickTermHotkey;
            };

            // memoQ's own dialog writes this file too, so the toolbar has to be
            // re-read when the window comes back to the front rather than trusted
            // to still be showing what it showed an hour ago.
            Activated += (s, e) =>
            {
                if (_mcpMode != null && _mcpMode.Checked != SharedSettings.BridgeMode)
                    _mcpMode.Checked = SharedSettings.BridgeMode;

                // memoQ can switch projects while this window sits behind it, and
                // the whole point of showing the name is that it is right.
                RefreshProject();
                RefreshMemoryBank();
                RefreshTermbases();
            };

            var helpMenu = new ToolStripMenuItem("&Help");
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("&Documentation", null, (s, e) => OpenDocumentation()));

            // Under Help and only there: it is where people look for a licence,
            // and it is the same licence as Supervertaler for Trados. It was under
            // Settings first, and the first person to look for it opened the
            // toolbar's Settings button instead - Translation settings, since
            // removed from the toolbar - and found no sign of it.
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("&Licence…", null, (s, e) => ShowLicence())
            {
                ToolTipText = "The Supervertaler licence on this computer, shared with Supervertaler for Trados."
            });
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("Check for &updates…", null, async (s, e) => await CheckForUpdatesAsync(userAsked: true))
            {
                ToolTipText = "Whether a newer Supervertaler for memoQ has been released."
            });

            menu.Items.AddRange(new ToolStripItem[] { fileMenu, memoqMenu, settingsMenu, helpMenu });

            // Two groups. On the left, what is used while writing a prompt; on
            // the right, the two things that were reachable only through a menu
            // and that you want to SEE rather than go and look up - most of all
            // the MCP toggle, which decides whether Pre-translate spends API
            // credit or the chat subscription, and whose state was invisible.
            var toolbar = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden,
                ImageScalingSize = new Size(_iconSize, _iconSize),
                Padding = new Padding(4, 2, 4, 2)
            };

            var newPromptButton = Button("New", Glyphs.NewPrompt, "Start a new prompt (Ctrl+N)",
                (s, e) => NewPrompt());

            _save = Button("Save", Glyphs.Save, "Save this prompt (Ctrl+S)", (s, e) => Save());
            _save.Enabled = false;

            _insert = new ToolStripDropDownButton("Placeholder")
            {
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                Image = Glyphs.Render(Glyphs.Placeholder, SystemColors.ControlText, _iconSize),
                ToolTipText = "Insert a placeholder memoQ can fill",
                AutoToolTip = false
            };
            BuildInsertMenu();

            // Monochrome, like the rest of the strip. These two were the coloured
            // ones while the accent meant "spends money"; it now means "in force"
            // in the library, and one colour cannot mean two things in one window.
            // The ellipsis in the label is what says they go away and do something.
            var draft = Button("AutoPrompt…", Glyphs.AutoPrompt,
                "AutoPrompt: have the AI write a prompt tailored to the document open in memoQ",
                (s, e) => DraftForProject());
            var images = Button("FigureLens\u2026", Glyphs.Images,
                "FigureLens: get the pictures out of the documents and have them described, so the AI knows what each figure shows",
                (s, e) => ShowImages());

            // Right-aligned items are laid out from the right edge inwards, so
            // this list reads right to left on screen: activity, MCP. Labelled,
            // both. They were icon-only to keep the corner quiet, and the result
            // was buttons nobody could identify - including the person who asked
            // for them to be put there. An icon earns silence only when everyone
            // already knows it; a plug does not.
            //
            // No Translation settings button here any more. It duplicated
            // Settings, Translation settings on the menu, and one command in two
            // places read as two different things. Provider, model and key are set
            // once, not per job, so the menu is where they belong; the toolbar is
            // for what changes while you work.

            var activityButton = Button("Activity", Glyphs.Activity,
                "What the plugin is doing, live (Ctrl+L). memoQ's own progress dialog says only \"Processing\".",
                (s, e) => ShowActivity());
            activityButton.Alignment = ToolStripItemAlignment.Right;

            // A checked button rather than a menu tick, because this is a MODE:
            // it decides whether Pre-translate calls the model with your API key
            // or hands the segments to the chat. Which of those is happening was
            // previously knowable only by opening a menu and looking.
            // Null on purpose: CheckOnClick flips the state and CheckedChanged
            // below does the work, so a Click handler would run alongside it.
            _mcpMode = Button("", Glyphs.Mcp, "", null);
            _mcpMode.Alignment = ToolStripItemAlignment.Right;
            _mcpMode.CheckOnClick = true;
            _mcpMode.Checked = SharedSettings.BridgeMode;
            _mcpMode.CheckedChanged += (s, e) =>
            {
                if (SharedSettings.BridgeMode != _mcpMode.Checked)
                {
                    SharedSettings.BridgeMode = _mcpMode.Checked;
                    _status.Text = _mcpMode.Checked
                        ? "Pre-translate will hand segments to Claude Desktop."
                        : "Pre-translate will call the model directly.";
                }
                RefreshMcpMode();
            };
            RefreshMcpMode();

            toolbar.Items.AddRange(new ToolStripItem[]
            {
                newPromptButton, _save, new ToolStripSeparator(),
                _insert, new ToolStripSeparator(),
                draft,
                images,
                activityButton, _mcpMode
            });

            // What memoQ will actually use, in the one place you cannot miss it.
            // These three decide every translation between them, and each used to
            // be findable only by opening a dialog: the glossary sat in the far
            // bottom-right corner of the status bar with nothing to say it could
            // be clicked, the prompt was visible only inside memoQ's own options
            // dialog six clicks deep, and the memory bank was a field in
            // Translation settings - filed with provider and model because that is
            // how it is stored, which was the wrong test. What belongs here is what
            // changes per JOB, and all three answer the same question: what does
            // the model know before it is shown a segment.
            //
            // A panel above the library rather than a bar across the window. The
            // bar put four names end to end on one line - and because AutoPrompt
            // names the prompt after the project, Export glossary names itself
            // after the prompt, and banks are named after projects, those four
            // names were usually the same words four times over. The labels that
            // said which was which were the greyed-out part.
            _job = new JobPanel(ChooseModel, ChoosePrompt, ChooseMemoryBank, ShowTermbases, SyncProject);
            _prompt = _job.Prompt;
            _memoryBank = _job.Bank;
            _termbases = _job.Termbases;
            _model = _job.Model;
            _project = _job.Project;

            RefreshProject();
            StartSettingsWatch();
            RefreshModel();
            RefreshPrompt();
            RefreshMemoryBank();
            RefreshTermbases();

            _tree = new TreeView
            {
                Dock = DockStyle.Fill,
                HideSelection = false,
                PathSeparator = "/",

                // The dotted connectors are the oldest-looking thing in the
                // window, but they are also how the nesting reads, so this is
                // deliberately one switch rather than a scattering of
                // properties: set TreeLines back to true and the control
                // returns exactly to what it was.
                ShowLines = TreeLines,

                // NOT tied to TreeLines, though it reads as if it should be:
                // ShowRootLines governs the expander buttons at root level as
                // well as the lines, so switching it off took the +/- boxes off
                // Proofread, QuickLauncher and Translate - the three groups a
                // library this long most wants to fold away. With ShowLines
                // off, no line is drawn here either way.
                ShowRootLines = true,

                // Ignored by the control while ShowLines is on, which is why
                // it is tied to the same switch rather than set outright.
                FullRowSelect = !TreeLines,
                HotTracking = true,
            };

            // What the lines were doing has to come from somewhere. Without
            // them the indent carries the nesting alone, so it is widened; and
            // the rows are given room to breathe, measured off the font rather
            // than fixed, because this window has to hold up at 150% DPI.
            if (!TreeLines) _tree.Indent = (int)Math.Round(_tree.Font.Height * 1.15);
            _tree.ItemHeight = (int)Math.Round(_tree.Font.Height * 1.45);
            _tree.BeforeSelect += TreeBeforeSelect;
            _tree.AfterSelect += TreeAfterSelect;

            // The tree is what you could choose and the panel above it is what is
            // chosen, so the shortest path between them belongs on the tree (#1).
            var treeMenu = new ContextMenuStrip();
            var setActive = new ToolStripMenuItem("Set as active prompt", null, (s, e) => SetSelectedActive());
            var moveTo = new ToolStripMenuItem("Move to folder…", null, (s, e) => MoveSelected());
            var delete = new ToolStripMenuItem("Delete", null, (s, e) => DeleteSelected());

            treeMenu.Items.Add(setActive);
            treeMenu.Items.Add(new ToolStripSeparator());
            treeMenu.Items.Add(moveTo);
            treeMenu.Items.Add(delete);

            // Offered only for prompts memoQ can actually run. A Proofreading or
            // QuickLauncher prompt set as the active translation prompt would be
            // accepted here and then silently ignored by the plugin, which is a
            // worse answer than not offering it.
            treeMenu.Opening += (s, e) =>
            {
                var tag = _tree.SelectedNode?.Tag;

                // One command, named for whatever was right-clicked. Three
                // separate entries greyed out two at a time would be a menu that
                // is mostly unusable whatever you click.
                switch (tag)
                {
                    case PromptTemplate prompt:
                        setActive.Visible = true;
                        setActive.Enabled = Runnable(prompt) && !IsActivePrompt(prompt);
                        setActive.Text = IsActivePrompt(prompt) ? "Already the active prompt" : "Set as active prompt";
                        break;

                    case BankNode bank:
                        setActive.Visible = true;
                        setActive.Enabled = bank.Dir != null && !IsActiveBank(bank.Name)
                                            && !Supervertaler.Core.MemoryBanks.IsSharedName(bank.Name);
                        setActive.Text = Supervertaler.Core.MemoryBanks.IsSharedName(bank.Name)
                            ? "Always sent, whatever is chosen"
                            : IsActiveBank(bank.Name) ? "Already the active memory bank" : "Set as active memory bank";
                        break;

                    case BankArticleNode article:
                        // The article is not a thing that can be active; its bank is.
                        setActive.Visible = true;
                        setActive.Enabled = !IsActiveBank(article.Bank)
                                            && !Supervertaler.Core.MemoryBanks.IsSharedName(article.Bank);
                        setActive.Text = IsActiveBank(article.Bank)
                            ? "Already the active memory bank"
                            : "Set " + article.Bank + " as the active memory bank";
                        break;

                    default:
                        setActive.Visible = false;
                        break;
                }

                // Moving and deleting are prompt-library operations. On a bank they
                // would either do nothing or do something surprising.
                var isPrompt = tag is PromptTemplate;
                foreach (var item in new[] { moveTo, delete }) item.Visible = isPrompt;
            };

            // A right-click selects the row before the menu opens; without this
            // the menu acts on whatever was selected before, which is the wrong
            // prompt and looks like the right one.
            _tree.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var hit = _tree.GetNodeAt(e.X, e.Y);
                if (hit != null) _tree.SelectedNode = hit;
            };

            _tree.ContextMenuStrip = treeMenu;

            // -- right-hand pane

            var fields = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 4,
                RowCount = 3,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(8, 8, 8, 4)
            };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _name = new TextBox { Dock = DockStyle.Fill };
            _description = new TextBox { Dock = DockStyle.Fill };

            _app = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
            _app.Items.AddRange(new object[] { "both", "trados", "memoq" });

            _sortOrder = new NumericUpDown { Minimum = 0, Maximum = 9999, Value = 100, Width = 70 };

            _category = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(0, 4, 0, 0) };
            _preserved = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(0, 4, 0, 0) };

            fields.Controls.Add(new Label { Text = "Name", AutoSize = true, Padding = new Padding(0, 4, 8, 0) }, 0, 0);
            fields.Controls.Add(_name, 1, 0);
            fields.Controls.Add(new Label { Text = "Available in", AutoSize = true, Padding = new Padding(12, 4, 6, 0) }, 2, 0);
            fields.Controls.Add(_app, 3, 0);

            fields.Controls.Add(new Label { Text = "Description", AutoSize = true, Padding = new Padding(0, 4, 8, 0) }, 0, 1);
            fields.Controls.Add(_description, 1, 1);
            fields.Controls.Add(new Label { Text = "Sort order", AutoSize = true, Padding = new Padding(12, 4, 6, 0) }, 2, 1);
            fields.Controls.Add(_sortOrder, 3, 1);

            var meta = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0) };
            meta.Controls.Add(_category);
            meta.Controls.Add(_preserved);
            fields.Controls.Add(meta, 1, 2);

            // FastRichTextBox: RichEdit 4.1 instead of 2.0 — see that class for
            // why a long highlighted prompt stuttered on mouse-wheel scroll.
            _editor = new FastRichTextBox
            {
                Dock = DockStyle.Fill,
                Font = _editorFont,
                AcceptsTab = true,
                WordWrap = true,
                DetectUrls = false,
                HideSelection = false,
                BorderStyle = BorderStyle.FixedSingle,
                ScrollBars = RichTextBoxScrollBars.Vertical
            };
            _editor.TextChanged += EditorTextChanged;

            _warnings = new ListBox
            {
                Dock = DockStyle.Bottom,
                Height = 74,
                IntegralHeight = false,
                BorderStyle = BorderStyle.FixedSingle,
                ForeColor = Color.FromArgb(0x8A, 0x50, 0x00)
            };

            _promptFields = fields;

            // Nothing open: the pane says so rather than showing an empty editor
            // under an empty Name box. The window opens on a folder, so this is
            // the first thing most sessions see.
            _empty = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = SystemColors.GrayText,
                Visible = false,
                Text = "Select a prompt or an article on the left."
                     + Environment.NewLine + Environment.NewLine
                     + "Or press New to write one."
            };

            var right = new Panel { Dock = DockStyle.Fill };
            right.Controls.Add(_empty);
            right.Controls.Add(_editor);
            right.Controls.Add(_warnings);
            right.Controls.Add(fields);
            _editor.BringToFront();

            // SplitterDistance is NOT set here. In the initializer the container
            // still has its default size, so the value is clamped and then
            // re-scaled by DPI autoscaling — which is why the tree opened at a
            // third of its intended width. It is applied in OnShown, when the
            // layout is real, from the saved geometry or the default.
            _split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                FixedPanel = FixedPanel.Panel1
            };
            _split.Panel1.Controls.Add(_tree);
            _split.Panel1.Controls.Add(_job);
            _split.Panel2.Controls.Add(BuildChatArea(BuildMiddle(right)));

            var strip = new StatusStrip();
            _status = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

            _dirtyLabel = new ToolStripStatusLabel { Text = "" };
            strip.Items.Add(_status);
            strip.Items.Add(_dirtyLabel);

            Controls.Add(_split);

            // Added before the toolbar so it sits below it: docked children are
            // laid out from the back of the collection forwards, so the last Top
            // control added claims the top of the window.
            Controls.Add(toolbar);

            // Added after the toolbar on purpose: docked children are laid out
            // from the back of the collection forwards, so the last Top control
            // added claims the very top of the window.
            Controls.Add(menu);
            Controls.Add(strip);
            MainMenuStrip = menu;

            _name.TextChanged += (s, e) => MarkDirty();
            _description.TextChanged += (s, e) => MarkDirty();
            _app.SelectedIndexChanged += (s, e) => MarkDirty();
            _sortOrder.ValueChanged += (s, e) => MarkDirty();

            _highlightTimer.Tick += (s, e) => { _highlightTimer.Stop(); Highlight(); };

            KeyPreview = true;
            KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.S) { Save(); e.Handled = true; }
            };

            FormClosing += (s, e) =>
            {
                if (!ConfirmDiscard()) { e.Cancel = true; return; }
                // A send under way stops at its next step; memoQ is left as it is.
                _sending?.Cancel();
                SaveWindowGeometry();
                PutChatBack(closeWindow: true);
            };

            Shown += (s, e) =>
            {
                ApplyWindowGeometry();
                ApplyChatLayout();
                if (OpenChatOnStart) ShowChat();

                // Again here, and this is the call that does the work: the tree is
                // built in the constructor, before the window has a handle, and
                // ScrollTreeHome cannot send a message to a control that has none.
                // The splitter also moves in ApplyWindowGeometry, which changes the
                // tree's width and with it what "scrolled right" means.
                ScrollTreeHome();

                ShowLicenceNotices();
                ShowTeamFolderNotices();
                AskUsageStatsOnce();
                _ = CheckForUpdatesAsync(userAsked: false);
            };

            SetEditingEnabled(false);
            _status.Text = SupervertalerPaths.PromptLibraryDir;
        }

        // -- updates -------------------------------------------------------------

        /// <summary>
        /// Offers a newer release (see UpdateCheck). On opening it is quiet about
        /// everything but an update - no "you are up to date", nothing when GitHub
        /// cannot be reached - and respects a skipped version; asked from the Help
        /// menu it always answers, and offers even a skipped one.
        /// </summary>
        private async System.Threading.Tasks.Task CheckForUpdatesAsync(bool userAsked)
        {
            if (SharedSettings.InHarness) return;

            var latest = await UpdateCheck.LatestAsync(force: userAsked);
            if (IsDisposed) return;

            var current = UpdateCheck.CurrentVersion();
            var offer = UpdateCheck.Offer(latest, current, userAsked ? null : SharedSettings.UpdateSkipped);
            if (offer == null)
            {
                if (!userAsked) return;
                MessageBox.Show(this,
                    latest == null
                        ? "Supervertaler could not reach GitHub to check for updates. Check your internet connection and try again."
                        : "You have the latest version of Supervertaler for memoQ (" + current + ").",
                    "Check for updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (var dialog = new UpdateDialog(offer, current))
            {
                dialog.ShowDialog(this);
                // The installer replaces this program's own file.
                if (dialog.InstallerStarted) Close();
            }
        }

        // -- usage statistics ------------------------------------------------

        /// <summary>
        /// Asks once whether memoQ may send the anonymous usage ping (see
        /// Stats in the plugin). A real yes or no - the dialog has no way to be
        /// closed without an answer - and either can be changed in Settings.
        /// </summary>
        private void AskUsageStatsOnce()
        {
            if (SharedSettings.InHarness || SharedSettings.UsageStatsAsked) return;

            var answer = MessageBox.Show(this,
                "May Supervertaler for memoQ send anonymous usage statistics?\r\n\r\n" +
                "If you agree, it sends one small message each time memoQ starts: a random ID, " +
                "the plugin version, the Windows and memoQ versions, your system language, the " +
                "processor type and whether Windows runs in a virtual machine (as with Parallels " +
                "on a Mac). " +
                "Never your documents, translations, terminology or file names.\r\n\r\n" +
                "It shows me how many people use the memoQ plugin, and on which versions of memoQ. " +
                "You can change your answer at any time under Settings, Translation settings. " +
                "Details: supervertaler.com/privacy",
                "Supervertaler for memoQ", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            SharedSettings.SetUsageStats(answer == DialogResult.Yes);
        }

        // -- licence -------------------------------------------------------

        /// <summary>
        /// Opens the licence window, and again after each action it takes, on the
        /// state that action left behind. The window closes with Retry rather than
        /// rearranging itself in place.
        /// </summary>
        private void ShowLicence()
        {
            DialogResult result;
            do
            {
                using (var dialog = new LicenceDialog(LicenceView.Current()))
                    result = dialog.ShowDialog(this);
            }
            while (result == DialogResult.Retry);

            ShowLicenceNotices(announceDamage: false);
        }

        /// <summary>
        /// What the translator should know at start-up. A trial's remaining days
        /// or a pause go on the status bar, where they are seen without being in
        /// the way. A damaged licence file gets a message box at every start
        /// until a key is entered again, because a warning shown once is a warning
        /// missed - and the customer is then just told the AI has paused, with no
        /// idea why.
        /// </summary>
        private void ShowLicenceNotices(bool announceDamage = true)
        {
            var view = LicenceView.Current();

            var line = view.StatusLine();
            if (line != null) _status.Text = line;

            if (announceDamage && view.DamagedFileFound && view.State != Supervertaler.Core.LicenceState.Licensed)
            {
                MessageBox.Show(this,
                    "The Supervertaler licence file on this computer was damaged and has been replaced." +
                    Environment.NewLine + Environment.NewLine +
                    "Everything keeps working for now. To restore your licence, choose Help, Licence " +
                    "and enter your licence key again – it is in the email you received when you " +
                    "bought Supervertaler.",
                    "Supervertaler licence", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // Only once it matters: during the person's own trial the licence
            // window's note is enough. Every start while it lasts, as above.
            if (announceDamage && view.ForeignActivationFound
                && (view.State == Supervertaler.Core.LicenceState.Unknown || view.State == Supervertaler.Core.LicenceState.Expired))
            {
                MessageBox.Show(this,
                    "The licence in your data folder was activated for another computer or Windows account. " +
                    "A licence counts only for the computer and account that activated it." +
                    Environment.NewLine + Environment.NewLine +
                    (view.State == Supervertaler.Core.LicenceState.Unknown
                        ? "Everything stays available today, so you can finish what you are working on first. "
                        : "AI translation is paused on this computer. ") +
                    "If the licence is yours – for example this computer under an earlier name, or before Windows " +
                    "was reinstalled – choose Help, Licence and enter its key to activate it here.",
                    "Supervertaler licence", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // -- team folder ---------------------------------------------------

        /// <summary>
        /// Says so when the team folder - the shared memory banks and prompts set
        /// in Supervertaler for Trados - is not what this session is using. A
        /// message box at every start while it lasts, as for a damaged licence:
        /// the AI is otherwise given the translator's own banks while they believe
        /// it has the team's. Then, if memoQ is running, checks that its plugin
        /// decided the same way; the two processes check the folder separately.
        /// </summary>
        private void ShowTeamFolderNotices()
        {
            if (SharedSettings.InHarness) return;

            if (TeamFolderStatus.FellBack)
                MessageBox.Show(this, TeamFolderStatus.Line() + Environment.NewLine + Environment.NewLine
                    + "Until then, the memory banks and prompts you see here are your own, not the team's.",
                    "Supervertaler team folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            _ = CompareTeamFolderWithMemoQAsync();
        }

        private async System.Threading.Tasks.Task CompareTeamFolderWithMemoQAsync()
        {
            // Only worth asking when a team folder is set: with none, both
            // processes use the data folder and cannot disagree.
            if (SupervertalerPaths.TeamFolder == null) return;

            string mismatch;
            try
            {
                var client = MemoQBridgeClient.TryConnect(out _);
                if (client == null) return;   // memoQ not running: nothing to disagree with
                using (client)
                {
                    var project = await client.GetProjectAsync();
                    mismatch = TeamFolderStatus.Mismatch(project?.ContentRoot);
                }
            }
            catch (Exception) { return; }     // an unanswered check is not a finding

            if (mismatch == null || IsDisposed) return;
            MessageBox.Show(this, mismatch, "Supervertaler team folder",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // -- window geometry -----------------------------------------------

        /// <summary>
        /// %LocalAppData%\Supervertaler.PromptEditor\window.txt — five integers:
        /// left, top, width, height, splitter, plus 1/0 for maximised, plus the
        /// chat's width beside the prompt (logical pixels) and 1 when the user
        /// chose that width by dragging (0: the chat and the prompt share the
        /// space evenly). Both added for the chat; older files have neither, or
        /// only the width, and get the even split.
        /// A plain line of numbers rather than JSON: there is nothing here worth
        /// a parser, and a corrupt file must only ever cost the default layout.
        /// </summary>
        private static string GeometryFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Supervertaler.PromptEditor", "window.txt");

        /// <summary>
        /// Applies the saved size, position and splitter — or the defaults on a
        /// first run. Runs from Shown, after layout and DPI scaling are real;
        /// setting SplitterDistance any earlier is what made the tree open at a
        /// third of its width.
        /// </summary>
        private void ApplyWindowGeometry()
        {
            var applied = false;

            // Enough for the prompt list to be usable at any scale, so a width
            // saved while the default was unscaled (a sliver at 250%) recovers.
            // Set here, not when the split is built: before it has its real width
            // a minimum this large is out of range and throws.
            try
            {
                var min = Dpi.Scale(200);
                if (min + _split.Panel2MinSize + _split.SplitterWidth < _split.Width)
                    _split.Panel1MinSize = min;
            }
            catch
            {
                // Keep WinForms' default minimum.
            }

            try
            {
                if (File.Exists(GeometryFile))
                {
                    var parts = File.ReadAllText(GeometryFile).Split(',');
                    if (parts.Length >= 6)
                    {
                        var v = new int[6];
                        for (var i = 0; i < 6; i++) v[i] = int.Parse(parts[i].Trim());

                        var bounds = new Rectangle(v[0], v[1], v[2], v[3]);

                        // A monitor that has since been unplugged must not leave
                        // the window stranded somewhere unreachable.
                        if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(bounds)))
                        {
                            StartPosition = FormStartPosition.Manual;
                            Bounds = bounds;
                        }

                        if (v[5] == 1) WindowState = FormWindowState.Maximized;

                        // The chat's width counts only once the divider has been dragged
                        // (the 8th number); files written before 27 Nov always held the
                        // old default there, so they get the even split.
                        if (parts.Length >= 8 && int.TryParse(parts[6].Trim(), out var chatWidth)
                            && parts[7].Trim() == "1")
                        {
                            ChatWidthLogical = chatWidth;
                            ChatWidthChosen = true;
                        }

                        _split.SplitterDistance = Math.Max(
                            _split.Panel1MinSize,
                            Math.Min(v[4], _split.Width - _split.Panel2MinSize - _split.SplitterWidth));

                        applied = true;
                    }
                }
            }
            catch
            {
                // Fall through to the default below.
            }

            if (!applied)
            {
                // Wide enough for the longest prompt names in a real library
                // ("Explain selection (within context of surrounding segments)")
                // without giving up the editor's share of a 1180px window.
                // 360 at 100%, scaled: unscaled it was a sliver at 250%.
                _split.SplitterDistance = Math.Max(_split.Panel1MinSize,
                    Math.Min(Dpi.Scale(360), _split.Width / 3));
            }
        }

        private void SaveWindowGeometry()
        {
            try
            {
                var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                var maximized = WindowState == FormWindowState.Maximized ? 1 : 0;

                Directory.CreateDirectory(Path.GetDirectoryName(GeometryFile));
                File.WriteAllText(GeometryFile, string.Join(",", new[]
                {
                    bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                    _split.SplitterDistance, maximized, ChatWidthLogical, ChatWidthChosen ? 1 : 0
                }));
            }
            catch
            {
                // Losing the geometry costs one resize next launch; failing the
                // close would cost unsaved work.
            }
        }

        private void BuildInsertMenu()
        {
            _insert.DropDownItems.Clear();

            foreach (var p in Placeholders.All)
            {
                var label = p.Legacy
                    ? p.Token + "   – " + p.Meaning + " (legacy)"
                    : p.Token + "   – " + p.Meaning;

                var item = new ToolStripMenuItem(label);
                var token = p.Token;
                item.Click += (s, e) => InsertAtCaret(token);
                if (p.Legacy) item.ForeColor = SystemColors.GrayText;
                if (!p.FilledByMemoQ) item.ToolTipText = "memoQ leaves this empty – see the warnings pane.";
                _insert.DropDownItems.Add(item);
            }
        }

        // -- tree ----------------------------------------------------------

        private void LoadTree()
        {
            _tree.BeginUpdate();
            try
            {
                _tree.Nodes.Clear();
                var root = _library.GetFolderStructure();
                if (root == null) return;

                foreach (var child in root.Children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
                    _tree.Nodes.Add(BuildNode(child));

                foreach (var p in root.Prompts.OrderBy(p => p.SortOrder).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                    _tree.Nodes.Add(BuildLeaf(p));

                _tree.ExpandAll();

                // What belongs to the project memoQ has open: a handful of files at
                // most, so it is shown opened out, above the banks.
                var project = BuildProjectSection();
                _tree.Nodes.Add(project);
                project.Expand();

                // Added after the expand, and left collapsed. Twenty-three banks
                // with their articles opened out would bury the prompt library
                // that the window is mostly for.
                _tree.Nodes.Add(BuildBanks());

                if (_tree.Nodes.Count > 0) _tree.Nodes[0].EnsureVisible();
                ScrollTreeHome();
            }
            finally
            {
                _tree.EndUpdate();
            }
        }

        /// <summary>
        /// Every memory bank, with its articles under it. The shared bank is
        /// included and named as what it is: it travels with every request whether
        /// or not a client bank is chosen, so leaving it out of a list of what
        /// reaches the model would be a plain untruth.
        /// </summary>
        private const int WM_HSCROLL = 0x0114;
        private const int SB_LEFT = 6;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        /// <summary>
        /// Puts the tree back against its left edge.
        ///
        /// <para>ExpandAll leaves the view scrolled right - far enough that the
        /// root nodes’ own expander boxes sit off the left edge, so "Memory banks"
        /// and "Glossaries" looked like leaves rather than sections and the window
        /// had to be scrolled by hand on every start.</para>
        ///
        /// <para>EnsureVisible does not undo it: it scrolls only far enough to show
        /// the node it is given, and the first node is already visible. A TreeView
        /// exposes no horizontal scroll position, so this is the message the
        /// scrollbar itself would send.</para>
        /// </summary>
        private void ScrollTreeHome()
        {
            if (_tree == null || !_tree.IsHandleCreated) return;

            try { SendMessage(_tree.Handle, WM_HSCROLL, (IntPtr)SB_LEFT, IntPtr.Zero); }
            catch { /* cosmetic: a tree one notch to the right is not worth an error */ }
        }

        /// <summary>
        /// The open project's own files: its instructions (supervertaler-instructions.md
        /// in the memoQ project folder, with any language files) and its notes in the
        /// active bank (projects/&lt;project&gt;.md). One that does not exist yet is shown
        /// greyed out, and selecting it offers to make it. When memoQ has not said
        /// which project is open, or its folder is not on this computer, the section
        /// says so instead.
        /// </summary>
        private TreeNode BuildProjectSection()
        {
            var name = (SharedSettings.MemoryBankProjectName ?? "").Trim();
            var section = new TreeNode(name.Length > 0 ? "This project: " + name : "This project")
            {
                Tag = new SectionNode { Name = "This project" },
                ToolTipText = "The project memoQ has open, as the panel above says."
            };

            try
            {
                Guid.TryParse(SharedSettings.MemoryBankProject ?? "", out var id);
                var entries = ProjectFiles.For(id, name, SharedSettings.MemoryBank, out var why);
                foreach (var entry in entries)
                    section.Nodes.Add(new TreeNode(entry.Exists ? entry.Label : entry.Label + "   (not created yet)")
                    {
                        Tag = entry,
                        ForeColor = entry.Exists ? SystemColors.WindowText : SystemColors.GrayText,
                        ToolTipText = entry.Tip
                    });
                if (why != null)
                    section.Nodes.Add(new TreeNode(why) { ForeColor = SystemColors.GrayText, ToolTipText = why });
            }
            catch (Exception ex)
            {
                section.Nodes.Add(new TreeNode("(could not be read: " + ex.Message + ")") { ForeColor = Color.Firebrick });
            }

            return section;
        }

        /// <summary>
        /// Opens one of the project's files in the editor, making it first when it
        /// does not exist yet and the person says so.
        /// </summary>
        private void OpenProjectFile(ProjectFiles.Entry entry)
        {
            if (!entry.Exists)
            {
                var what = entry.Kind == ProjectFiles.Kind.Instructions
                    ? "Create " + Path.GetFileName(entry.Path) + " in the memoQ project folder?\r\n\r\n"
                      + Path.GetDirectoryName(entry.Path) + "\r\n\r\n"
                      + "Write the client's instructions, the purpose and audience of the text and anything "
                      + "sensitive into it. Supervertaler sends it with every translation in this project."
                    : "Create this project's notes in memory bank " + entry.Bank + "?\r\n\r\n" + entry.Path + "\r\n\r\n"
                      + "They are read with this project's jobs only, and win over the rest of the bank.";
                if (MessageBox.Show(this, what, "Supervertaler", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    _current = null;
                    _articlePath = null;
                    _articleEntry = null;
                    SetEditingEnabled(false);
                    Clear();
                    ShowEmptyPane(true);
                    return;
                }

                var made = ProjectFiles.Create(entry);
                if (!made.Ok && !made.Conflict)   // a conflict: it appeared meanwhile, so open that
                {
                    MessageBox.Show(this, "The file could not be created.\r\n\r\n" + made.Error,
                        "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                entry.Exists = true;
                if (_tree.SelectedNode?.Tag == entry)
                {
                    _tree.SelectedNode.Text = entry.Label;
                    _tree.SelectedNode.ForeColor = SystemColors.WindowText;
                }
            }

            var read = ProjectFiles.Load(entry);
            if (!read.Ok)
            {
                MessageBox.Show(this, "Could not read the file.\r\n\r\n" + (read.Error ?? entry.Path + " no longer exists."),
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            _loading = true;
            try
            {
                ShowEmptyPane(false);
                _current = null;
                _articlePath = entry.Path;
                _articleEntry = entry;
                _articleVersion = read.Version;
                _editor.Text = read.Content ?? "";
                _warnings.Items.Clear();
                _status.Text = entry.Path;
                SetEditingEnabled(true);
                ShowPromptFields(false);
            }
            finally
            {
                _loading = false;
                _dirty = false;
                UpdateDirtyUi();
            }
        }

        private bool SaveProjectFile()
        {
            var saved = ProjectFiles.Save(_articleEntry, _editor.Text, _articleVersion);
            if (saved.Conflict)
            {
                MessageBox.Show(this, Path.GetFileName(_articleEntry.Path) + " was changed outside this window since "
                    + "you opened it, so it was not saved over.\r\n\r\nCopy what you wrote, open the file again "
                    + "from the tree to see the other change, and put yours back in.",
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (!saved.Ok)
            {
                MessageBox.Show(this, "Could not save the file.\r\n\r\n" + saved.Error,
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            _articleVersion = saved.Version ?? _articleVersion;
            _status.Text = "Saved " + _articleEntry.Path + (saved.Backup != null ? " (the previous version is in " + saved.Backup + ")" : "");
            return Saved();
        }

        private TreeNode BuildBanks()
        {
            var section = new TreeNode("Memory banks") { Tag = new SectionNode { Name = "Memory banks" } };

            try
            {
                var names = Supervertaler.Core.MemoryBanks.List()
                    .OrderBy(n => Supervertaler.Core.MemoryBanks.IsSharedName(n) ? 0 : 1)
                    .ThenBy(n => n, StringComparer.OrdinalIgnoreCase);

                foreach (var name in names)
                {
                    var dir = Supervertaler.Core.MemoryBanks.DirFor(name);
                    var articles = ArticleFiles(dir);

                    var isShared = Supervertaler.Core.MemoryBanks.IsSharedName(name);
                    var approved = !isShared && dir != null && Supervertaler.Core.MemoryBanks.IsApproved(dir);
                    var label = name + (isShared ? "   \u00b7 always sent" : approved ? "   \u00b7 approved" : "");

                    var node = new TreeNode(label)
                    {
                        Tag = new BankNode { Name = name, Dir = dir, Articles = articles.Count },
                        NodeFont = IsActiveBank(name) ? ActiveFont : null,
                        ForeColor = dir == null ? Color.Firebrick
                            : IsActiveBank(name) ? Ui.Accent : SystemColors.WindowText,
                        ToolTipText = dir == null
                            ? "There is no folder of this name under " + Supervertaler.Core.MemoryBanks.Root
                            : dir
                    };

                    foreach (var path in articles)
                        node.Nodes.Add(new TreeNode(Path.GetFileNameWithoutExtension(path))
                        {
                            Tag = new BankArticleNode { Bank = name, Path = path, Title = Path.GetFileNameWithoutExtension(path) },
                            ToolTipText = path
                        });

                    // Each project's own notes, read with that project's jobs only.
                    foreach (var path in ArticleFiles(dir == null ? null : Path.Combine(dir, Supervertaler.Core.MemoryBanks.ProjectsFolder)))
                        node.Nodes.Add(new TreeNode(Supervertaler.Core.MemoryBanks.ProjectsFolder + "/" + Path.GetFileNameWithoutExtension(path))
                        {
                            Tag = new BankArticleNode { Bank = name, Path = path, Title = Path.GetFileNameWithoutExtension(path) },
                            ToolTipText = path + "\r\nRead with the jobs of that project only."
                        });

                    section.Nodes.Add(node);
                }
            }
            catch (Exception ex)
            {
                section.Nodes.Add(new TreeNode("(could not be read: " + ex.Message + ")") { ForeColor = Color.Firebrick });
            }

            return section;
        }

        private static List<string> ArticleFiles(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return new List<string>();

            try
            {
                return Directory.GetFiles(dir, "*.md", SearchOption.TopDirectoryOnly)
                    .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        private static bool IsActiveBank(string name)
        {
            var active = SharedSettings.MemoryBank;
            return !string.IsNullOrWhiteSpace(active)
                && string.Equals(active, name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The active item’s label. The mark leads rather than trails: the tree is
        /// a narrow column and these names are long, so a suffix sits past the right
        /// edge where nobody sees it - which is exactly what the first version did.
        ///
        /// <para>Bold as well as the bullet, and no background colour. Colour would
        /// collide with the selection bar - blue on blue when the active item is
        /// also the selected one - and the tree already spends grey on "not for this
        /// product". Bold survives greyscale and a screenshot; the bullet survives
        /// any column width.</para>
        /// </summary>
        private TreeNode BuildNode(PromptFolderNode folder)
        {
            var node = new TreeNode(folder.Name) { Tag = folder };

            foreach (var child in folder.Children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
                node.Nodes.Add(BuildNode(child));

            foreach (var p in folder.Prompts.OrderBy(p => p.SortOrder).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                node.Nodes.Add(BuildLeaf(p));

            return node;
        }

        /// <summary>
        /// The product this editor belongs to. The library is shared with
        /// Supervertaler for Trados, and the two need different prompts: memoQ
        /// delivers single unnumbered segments as well as batches, its tags arrive
        /// in a different notation, and the translator-comment delimiters had to
        /// change because memoQ's default font cannot render the Trados ones. A
        /// prompt written for one is wrong in the other, and until now the only
        /// way to see which was which was to open it.
        /// </summary>
        private const string ThisApp = "memoq";

        /// <summary>
        /// Bold, for the active prompt’s node. Built once and never disposed: a
        /// TreeNode keeps a reference to whatever font it is given, so disposing it
        /// on the next rebuild would draw the tree with a dead handle.
        /// </summary>
        private static Font _activeFont;

        private static Font ActiveFont =>
            _activeFont ?? (_activeFont = new Font(SystemFonts.DefaultFont, FontStyle.Bold));

        private static TreeNode BuildLeaf(PromptTemplate p)
        {
            var label = p.Name;
            if (p.IsReadOnly) label += "  (read-only)";
            if (p.IsTransform) label += "  [transform]";

            // Named only when it is not for both, so the common case stays quiet
            // and a suffix always means something.
            // Quotes because at least one prompt in the live library writes the
            // value as "memoq" with them; the flag means the same either way.
            var app = (p.App ?? "both").Trim().Trim(QuoteChars);
            var forThisApp = app.Length == 0
                || app.Equals("both", StringComparison.OrdinalIgnoreCase)
                || app.Equals(ThisApp, StringComparison.OrdinalIgnoreCase);

            if (!app.Equals("both", StringComparison.OrdinalIgnoreCase) && app.Length > 0)
                label += "   · " + Describe(app);

            // Dimmed rather than coloured: this is one binary fact, and dimming
            // already carries "does not apply here" without asking anyone to learn
            // a colour code or to be able to tell two colours apart.
            return new TreeNode(label)
            {
                Tag = p,
                NodeFont = IsActivePrompt(p) ? ActiveFont : null,
                // The accent marks the live one. It is a third signal on top of the
                // bullet and the bold, which would be too many if this list were
                // short - in a library of three hundred rows it is the only one
                // that answers "where is it?" without reading.
                ForeColor = IsActivePrompt(p) ? Ui.Accent
                    : p.IsReadOnly || !forThisApp ? SystemColors.GrayText : SystemColors.WindowText,
                ToolTipText = forThisApp ? null
                    : "This prompt is marked for " + Describe(app) + ". memoQ will not offer it, "
                      + "and will fall back to the instructions in its own settings if it is somehow selected."
            };
        }

        /// <summary>At least one prompt in the live library writes the flag as
        /// "memoq" with quotes; it means the same either way.</summary>
        private static readonly char[] QuoteChars = { (char)34, (char)39 };

        private static string Describe(string app)
        {
            if (app.Equals("memoq", StringComparison.OrdinalIgnoreCase)) return "memoQ only";
            if (app.Equals("trados", StringComparison.OrdinalIgnoreCase)) return "Trados only";
            if (app.Equals("workbench", StringComparison.OrdinalIgnoreCase)) return "Workbench only";
            return app;
        }

        private void TreeBeforeSelect(object sender, TreeViewCancelEventArgs e)
        {
            if (!ConfirmDiscard()) e.Cancel = true;
        }

        private void TreeAfterSelect(object sender, TreeViewEventArgs e)
        {
            switch (e.Node?.Tag)
            {
                case BankArticleNode article:
                    LoadArticle(article);
                    return;

                case ProjectFiles.Entry entry:
                    OpenProjectFile(entry);
                    return;

            }

            var prompt = e.Node?.Tag as PromptTemplate;
            if (prompt == null)
            {
                _current = null;
                SetEditingEnabled(false);
                Clear();
                ShowEmptyPane(true);
                _status.Text = (e.Node?.Tag as PromptFolderNode)?.RelativePath ?? SupervertalerPaths.PromptLibraryDir;
                return;
            }

            LoadPrompt(prompt);
        }

        private void SelectPrompt(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return;

            foreach (var node in AllNodes(_tree.Nodes))
            {
                var p = node.Tag as PromptTemplate;
                if (p != null && string.Equals(p.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
                {
                    _tree.SelectedNode = node;
                    node.EnsureVisible();
                    return;
                }
            }
        }

        private static IEnumerable<TreeNode> AllNodes(TreeNodeCollection nodes)
        {
            foreach (TreeNode n in nodes)
            {
                yield return n;
                foreach (var c in AllNodes(n.Nodes)) yield return c;
            }
        }

        // -- load / save ---------------------------------------------------

        private void LoadPrompt(PromptTemplate p)
        {
            _loading = true;
            try
            {
                _current = p;
                ShowEmptyPane(false);

                // Coming back from an article: the prompt fields have to return,
                // or the pane keeps the shape the last selection left it in.
                _articlePath = null;
                _articleEntry = null;
                ShowPromptFields(true);

                _name.Text = p.Name ?? "";
                _description.Text = p.Description ?? "";
                _app.SelectedItem = NormaliseApp(p.App);
                _sortOrder.Value = Math.Max(_sortOrder.Minimum, Math.Min(_sortOrder.Maximum, p.SortOrder));
                _category.Text = "Folder: " + (string.IsNullOrEmpty(p.Category) ? "(root)" : p.Category);

                // Showing what the parser did not recognise is reassurance, not
                // decoration: these keys used to disappear on save, and an author
                // who put them there should be able to see they are still there.
                var kept = p.UnrecognizedFrontmatter;
                _preserved.Text = (kept != null && kept.Count > 0)
                    ? "     Also kept: " + string.Join(", ", kept.Select(KeyOf).Where(k => k != null))
                    : "";

                _editor.Text = p.Content ?? "";
                _status.Text = p.FilePath ?? "";

                SetEditingEnabled(!p.IsReadOnly);
            }
            finally
            {
                _loading = false;
            }

            _dirty = false;
            UpdateDirtyUi();

            Highlight();

            _dirty = false;
            UpdateDirtyUi();
        }

        private static string KeyOf(string frontmatterLine)
        {
            if (string.IsNullOrWhiteSpace(frontmatterLine)) return null;
            var i = frontmatterLine.IndexOf(':');
            return i > 0 ? frontmatterLine.Substring(0, i).Trim() : null;
        }

        private static string NormaliseApp(string app)
        {
            if (string.IsNullOrWhiteSpace(app)) return "both";
            app = app.Trim().ToLowerInvariant();
            return (app == "trados" || app == "memoq") ? app : "both";
        }

        /// <summary>
        /// A memory-bank article, in the same editor a prompt uses - it is
        /// Markdown either way. The prompt fields are hidden rather than blanked:
        /// an article has no name, description, product or sort order, and showing
        /// four empty boxes invites someone to fill them in.
        /// </summary>
        private void LoadArticle(BankArticleNode article)
        {
            if (!ConfirmDiscard()) return;

            _loading = true;
            try
            {
                ShowEmptyPane(false);
                _current = null;
                _articlePath = article.Path;
                _articleEntry = null;

                string text;
                try
                {
                    text = File.ReadAllText(article.Path, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not read the article.\r\n\r\n" + ex.Message,
                        "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                _editor.Text = text;
                _warnings.Items.Clear();
                _status.Text = article.Path;

                SetEditingEnabled(true);
                ShowPromptFields(false);
            }
            finally
            {
                _loading = false;
                _dirty = false;
                UpdateDirtyUi();
            }
        }

        /// <summary>
        /// The name, description, product and sort order belong to prompts alone -
        /// an article and a glossary have none of them. The whole row panel is
        /// hidden rather than the four boxes: their captions are separate labels
        /// with no link back, so hiding the boxes alone would leave "Name",
        /// "Description", "Available in" and "Sort order" pointing at nothing.
        /// </summary>
        private void ShowPromptFields(bool on)
        {
            if (_promptFields != null) _promptFields.Visible = on;
        }

        private bool Saved()
        {
            _dirty = false;
            UpdateDirtyUi();
            return true;
        }

        private bool SaveArticle()
        {
            if (_articleEntry != null) return SaveProjectFile();

            try
            {
                // Written back as it was read: UTF-8 with no byte order mark, which
                // is what MemoryBankReader expects. A BOM survives into the prompt
                // as three characters at the top of the article.
                File.WriteAllText(_articlePath, _editor.Text, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not save the article.\r\n\r\n" + ex.Message,
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            return Saved();
        }

        /// <summary>
        /// Show, or stop showing, the "nothing open" line.
        ///
        /// <para>The fields and the editor are hidden rather than left empty: an
        /// empty Name box invites typing, and typing into it does nothing when no
        /// prompt is loaded.</para>
        /// </summary>
        private void ShowEmptyPane(bool on)
        {
            if (_empty == null) return;

            _empty.Visible = on;
            if (on) _empty.BringToFront();

            if (_promptFields != null) _promptFields.Visible = !on;
            _editor.Visible = !on;
            _warnings.Visible = !on;
            _promptPaneEmpty = on;
        }

        private void Clear()
        {
            _loading = true;
            try
            {
                _name.Text = "";
                _description.Text = "";
                _app.SelectedItem = "both";
                _sortOrder.Value = 100;
                _category.Text = "";
                _preserved.Text = "";
                _editor.Text = "";
                _warnings.Items.Clear();
            }
            finally
            {
                _loading = false;
            }
        }

        /// <summary>
        /// Writes the current prompt. Returns false when it did not, so a caller
        /// that was about to close a window or move away on the strength of a save
        /// can stop instead. Answering "Save changes?" with Yes and having the save
        /// quietly fail is how an unanswerable dialog gets built.
        /// </summary>
        private bool Save()
        {
            if (!_dirty) return true;

            // Two things can be open, and only one of them is a prompt. This
            // guard was "_current == null" alone, so an article returned here as
            // if there were nothing to save - and the branch below, which does the
            // saving, was unreachable. Ctrl+S appeared to do nothing at all.
            if (_current == null && _articlePath == null) return true;

            if (_current != null && _current.IsReadOnly)
            {
                MessageBox.Show(this, "This prompt is read-only.", "Supervertaler",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            if (_articlePath != null) return SaveArticle();

            var name = _name.Text.Trim();
            if (name.Length == 0)
            {
                MessageBox.Show(this, "A prompt needs a name.", "Supervertaler",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _name.Focus();
                return false;
            }

            var originalName = _current.Name;
            var builtIn = _current.IsDefault;
            var wasActive = builtIn && IsActivePrompt(_current);

            _current.Name = name;
            _current.Description = _description.Text.Trim();
            _current.App = (string)_app.SelectedItem ?? "both";
            _current.SortOrder = (int)_sortOrder.Value;
            _current.Content = _editor.Text;

            // A built-in prompt is never saved over: the edit becomes a copy of
            // its own, and the shipped file stays as Supervertaler wrote it.
            //
            // Core refreshes a shipped default when a new version replaces it,
            // and it recognises one by the "default: true" flag - which a save
            // in place keeps, because the prompt is still the built-in one. So an
            // edit saved over the Default Translation Prompt would have been
            // deleted by the next refresh without a word. Trados avoids this by
            // making built-in text read-only; here the edit is kept instead, as a
            // copy that is not marked default, and it becomes the active prompt
            // if the original was, so memoQ uses what was just written.
            if (builtIn)
            {
                var category = OutOfDefaultFolder(_current.Category);
                var copyName = string.Equals(name, originalName, StringComparison.OrdinalIgnoreCase)
                    ? name + " (my version)"
                    : name;

                _current.Name = UniqueName(copyName, category);
                _current.Category = category;
                _current.IsDefault = false;
                _current.FilePath = null;
            }

            try
            {
                _library.SavePrompt(_current);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not save.\r\n\r\n" + ex.Message, "Supervertaler",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            _dirty = false;
            UpdateDirtyUi();

            // SavePrompt renames the file when the name changed and refreshes the
            // library, so the tree is rebuilt and the prompt reselected by its
            // new relative path rather than by object identity.
            var relative = _current.RelativePath;

            if (builtIn)
            {
                if (wasActive) SharedSettings.PromptPath = relative;
                RefreshPrompt();
            }

            LoadTree();
            SelectPrompt(relative);

            if (builtIn)
            {
                MessageBox.Show(this,
                    "\"" + originalName + "\" is built into Supervertaler and is kept as it shipped, so your "
                    + "changes were saved as a prompt of your own: \"" + _current.Name + "\"."
                    + (wasActive ? " memoQ now uses it." : ""),
                    "Saved as a copy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            return true;
        }

        /// <summary>
        /// "Translate/Default" becomes "Translate": a copy of a built-in prompt
        /// lives beside the defaults, not among them, where the library would
        /// take it for one of Supervertaler's own.
        /// </summary>
        private static string OutOfDefaultFolder(string category)
        {
            var parts = (category ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.Equals("Default", StringComparison.OrdinalIgnoreCase)
                         && !p.Equals("Built-in", StringComparison.OrdinalIgnoreCase));
            return string.Join("/", parts);
        }

        /// <summary>
        /// <paramref name="name"/>, or with a number after it when that folder
        /// already has a prompt by that name - a second edit of a built-in prompt
        /// must not overwrite the first copy.
        /// </summary>
        private string UniqueName(string name, string category)
        {
            var taken = new HashSet<string>(
                _library.GetAllPrompts()
                    .Where(p => string.Equals(OutOfDefaultFolder(p.Category), category, StringComparison.OrdinalIgnoreCase)
                             && !p.IsDefault)
                    .Select(p => p.Name ?? ""),
                StringComparer.OrdinalIgnoreCase);

            if (!taken.Contains(name)) return name;
            for (var n = 2; ; n++)
                if (!taken.Contains(name + " " + n)) return name + " " + n;
        }

        /// <summary>
        /// Shows the activity window, or brings the open one forward.
        ///
        /// Modeless and single-instance: it is meant to sit beside memoQ while a
        /// job runs, so opening it must never block this window, and pressing
        /// Ctrl+L twice should not give you two of them drifting apart.
        /// </summary>
        private ActivityForm _activity;

        /// <summary>
        /// The shared termbases, and what memoQ does with each.
        ///
        /// <para>Modal: the plugin reads the selection while translating, so a
        /// half-made change should not be visible to it. It is written once, on
        /// OK.</para>
        /// </summary>
        /// <summary>
        /// Connecting an AI assistant. Only ChatGPT needs anything done to it;
        /// the dialog says so rather than leaving someone hunting for a Claude
        /// button that does not exist.
        /// </summary>
        private void ConnectAiAssistant()
        {
            using (var dialog = new ChatGptSetupDialog())
                dialog.ShowDialog(this);
        }

        private void ShowTermbases()
        {
            using (var dialog = new TermbasesDialog())
                dialog.ShowDialog(this);

            RefreshTermbases();
        }

        /// <summary>
        /// The termbases in force for the memoQ project, as one line: which, which
        /// of them is the project's, and how many reach the model. The one row in
        /// the panel that summarises a set rather than naming a value, because
        /// that is what terminology is.
        /// </summary>
        private void RefreshTermbases()
        {
            if (_termbases == null) return;

            var project = TermbaseSelection.CurrentProject;
            var ids = project == Guid.Empty ? new List<long>() : new List<long>(TermbaseSelection.ReadFor(project));

            if (ids.Count == 0)
            {
                _termbases.Text = "none";
                _termbases.ForeColor = SystemColors.GrayText;
                _termbases.ToolTipText = Tip(project == Guid.Empty
                    ? "No memoQ project yet. Translate a segment, and the termbases ticked for that project show here."
                    : "No termbase is ticked Read for this project, so terminology is off: nothing in the grid, "
                      + "nothing in the pane, nothing to the model.\r\n\r\nClick to choose.");
                return;
            }

            var flags = TermbaseSelection.All();
            Func<long, TermbaseSelection.Flags> of = id => { TermbaseSelection.Flags f; return flags.TryGetValue(id, out f) ? f : null; };
            Func<long, string> name = id => of(id) != null && !string.IsNullOrEmpty(of(id).Name) ? of(id).Name : "#" + id;

            var projectId = ids.FirstOrDefault(id => of(id) != null && of(id).IsProject);
            var others = ids.Where(id => id != projectId).Select(name).ToList();
            var toModel = ids.Count(id => of(id) != null && of(id).Ai);

            var model = toModel == 0 ? "none to the model"
                      : toModel == ids.Count ? (ids.Count == 1 ? "to the model" : "all to the model")
                      : toModel + " of " + ids.Count + " to the model";

            // Three wordings, longest first; the row shows the longest that fits.
            // The name is the last thing to go: the fitter's rule for the other
            // rows - drop the project's name, since it is written just above -
            // turns a project termbase named after the project into "… (project)",
            // which reads as broken rather than shortened. So this row is given
            // words it can lose first.
            Func<bool, bool, string> line = (projectWord, background) =>
            {
                var parts = new List<string>();
                if (projectId != 0) parts.Add(name(projectId) + (projectWord ? " (project)" : ""));
                if (others.Count == 1) parts.Add(others[0]);
                else if (others.Count > 1) parts.Add(others.Count + (background ? " background" : " more"));
                return string.Join(" + ", parts) + "   \u00b7   " + model;
            };

            _termbases.Set(line(true, true), line(true, false), line(false, false),
                           line(false, false).Replace("   \u00b7   ", " \u00b7 ").Replace(" to the model", " AI"));
            _termbases.ForeColor = SystemColors.ControlText;
            _termbases.ToolTipText = Tip(string.Join("\r\n", ids.Select(id =>
                    "\u2022 " + name(id)
                    + (of(id) != null && of(id).IsProject ? "  \u2013 project termbase" : "")
                    + (of(id) != null && of(id).Ai ? "  \u2013 reaches the model" : "")))
                + "\r\n\r\nRead in memoQ's grid and terminology pane. Click to change.");
        }

        private void ShowActivity()
        {
            if (_activity != null && !_activity.IsDisposed)
            {
                if (_activity.WindowState == FormWindowState.Minimized)
                    _activity.WindowState = FormWindowState.Normal;
                _activity.BringToFront();
                _activity.Activate();
                return;
            }

            _activity = new ActivityForm { Owner = this };
            _activity.FormClosed += (s, e) => _activity = null;
            _activity.Show(this);
        }

        private void Reload()
        {
            if (!ConfirmDiscard()) return;

            var relative = _current?.RelativePath;

            _library.Refresh();

            // Reconcile the markers too. F5 is what someone presses after editing
            // frontmatter in a text editor, and changing "app:" there should have
            // the same effect as changing it in the dropdown - otherwise the
            // filename and the field sit disagreeing until the next restart.
            RetagPromptFiles();

            if (relative != null)
            {
                var moved = _lastRetag.FirstOrDefault(m =>
                    string.Equals(m.OldRelativePath, relative, StringComparison.OrdinalIgnoreCase));
                if (moved != null) relative = moved.NewRelativePath;
            }

            LoadTree();
            SelectPrompt(relative);
        }

        // -- commands ------------------------------------------------------

        private void NewPrompt()
        {
            if (!ConfirmDiscard()) return;

            var folder = SelectedFolderRelativePath();

            var name = Prompt("New prompt", "Name:", "New prompt");
            if (string.IsNullOrWhiteSpace(name)) return;

            var template = new PromptTemplate
            {
                Name = name.Trim(),
                Category = folder,
                App = "both",
                Content = "You are a professional {{SOURCE_LANGUAGE}} to {{TARGET_LANGUAGE}} translator.\r\n\r\n"
            };

            try
            {
                _library.SavePrompt(template);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not create the prompt.\r\n\r\n" + ex.Message,
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            LoadTree();
            SelectPrompt(template.RelativePath);
        }

        /// <summary>
        /// AutoPrompt. The drafting happens inside memoQ's process over the
        /// bridge — that is where the captured document, the confirmed pairs,
        /// the glossary and the API key all are. The result is saved into the
        /// library under Translate and opened here for review, exactly as a
        /// hand-written prompt would be.
        /// </summary>
        private static string FirstNonEmpty(string preferred, string fallback)
        {
            return string.IsNullOrWhiteSpace(preferred) ? (fallback ?? string.Empty) : preferred;
        }

        private void DraftForProject()
        {
            if (!ConfirmDiscard()) return;

            var bridge = MemoQBridgeClient.TryConnect(out var reason);
            if (bridge == null)
            {
                MessageBox.Show(this, reason, "AutoPrompt", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            MemoQBridgeClient.AutoPromptResult result;
            using (bridge)
            using (var dlg = new AutoPromptDialog(bridge))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result == null) return;
                result = dlg.Result;
            }

            // Same naming rule as the Trados plugin: suggested name, "v2", "v3"…
            // when it already exists, so a re-draft never overwrites the last one.
            var existing = new HashSet<string>(
                _library.GetAllPrompts().Select(p => p.Name ?? ""), StringComparer.OrdinalIgnoreCase);
            var name = string.IsNullOrWhiteSpace(result.SuggestedName) ? "AutoPrompt" : result.SuggestedName.Trim();
            if (existing.Contains(name))
            {
                var v = 2;
                while (existing.Contains(name + " v" + v)) v++;
                name = name + " v" + v;
            }

            // Stamped with the pair it was drafted against, so selecting it in a
            // project running the other way is caught rather than producing a
            // confident translation against instructions for the opposite job.
            // The response is authoritative — it comes from the engine that did
            // the drafting — and the recorded project pair is the fallback for an
            // older plugin that does not send it.
            var template = new PromptTemplate
            {
                Name = name,
                Category = "Translate",
                App = "memoq",

                // What makes the runtime stop sending the glossary alongside
                // this prompt: it already carries a locked-terms table chosen
                // for this document.
                DraftedBy = "autoprompt",
                Description = result.Description ?? "Generated by AutoPrompt from the memoQ project",
                Content = result.Content ?? "",
                SourceLang = FirstNonEmpty(result.SourceLang, SharedSettings.SourceLang),
                TargetLang = FirstNonEmpty(result.TargetLang, SharedSettings.TargetLang)
            };

            try
            {
                _library.SavePrompt(template);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The prompt was drafted but could not be saved.\r\n\r\n" + ex.Message,
                    "AutoPrompt", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            LoadTree();
            SelectPrompt(template.RelativePath);

            _status.Text = "Drafted from " + result.TermCount + " glossary term(s) and "
                + result.ConfirmedPairCount + " confirmed segment(s)"
                + (string.IsNullOrWhiteSpace(result.Domain) ? "" : " · domain: " + result.Domain)
                + " – review, then select it in memoQ under Prompt.";
        }

        /// <summary>
        /// The prompt's locked-terms table becomes a termbase - the project's,
        /// ticked Read and Project for the memoQ project in force - so that the
        /// dozen terms chosen for this job are what the terminology pane, the
        /// terminology check and Supervertaler for Trados work from.
        ///
        /// <para>Named after the prompt. Run again after editing the prompt and
        /// the new rows are added and the rest skipped: pairs already present,
        /// either way round, are never written twice. Rows the prompt no longer
        /// has are not removed, since they may have been corrected by hand in the
        /// meantime; the Terms window is where that decision belongs.</para>
        ///
        /// <para>This replaced "Export glossary", which wrote a text file that a
        /// second, parallel system read. One system now.</para>
        /// </summary>
        private void ExportToTermbase()
        {
            if (_current == null) return;

            var entries = PromptGlossaryExtractor.Extract(_editor.Text);
            if (entries.Count == 0)
            {
                MessageBox.Show(this,
                    "No glossary table found in this prompt.\r\n\r\nThe export looks for a Markdown table whose header names a source and a target column \u2013 the PROJECT-SPECIFIC GLOSSARY that AutoPrompt writes, or any table laid out the same way.",
                    "Termbase from prompt", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var source = (SharedSettings.SourceLang ?? "").Trim();
            var target = (SharedSettings.TargetLang ?? "").Trim();
            if (source.Length == 0 || target.Length == 0)
            {
                MessageBox.Show(this,
                    "The project's languages are not known yet. Translate one segment in memoQ, then try again.",
                    "Termbase from prompt", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var name = (_current.Name ?? "prompt").Trim();
            var existing = TermbaseDb.All().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            var forbidden = entries.Count(e => e.Forbidden);

            var summary = entries.Count + " term(s)" + (forbidden > 0 ? " including " + forbidden + " forbidden" : "")
                + "\r\n\r\n"
                + (existing != null
                    ? "Add them to the existing termbase \u201c" + name + "\u201d? Pairs already there are skipped."
                    : "Create the termbase \u201c" + name + "\u201d (" + source + " \u2192 " + target + ") from them?")
                + "\r\n\r\nIt becomes this project's termbase: ticked Read and Project.";

            if (MessageBox.Show(this, summary, "Termbase from prompt", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;

            try
            {
                var id = existing != null
                    ? existing.Id
                    : TermbaseWriter.Create(name, source, target, "From the prompt \u201c" + name + "\u201d");

                var rows = SplitAlternates(entries);
                var result = TermbaseWriter.Import(id, rows, source, target);

                MakeProjectTermbase(id, name);

                _status.Text = string.Format("{0:N0} term{1} added to \u201c{2}\u201d{3}.",
                    result.Added, result.Added == 1 ? "" : "s", name,
                    result.Duplicates > 0 ? ", " + result.Duplicates + " already there" : "");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Termbase from prompt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // The cleaning runs off the UI thread; this stops a second click from
        // cleaning the same files again while the first run is writing them.
        private bool _removingMtMarks;

        private async Task RemoveMtMarksAsync()
        {
            if (_removingMtMarks) return;

            string[] paths;
            using (var dialog = new OpenFileDialog
            {
                Title = "Remove MT marks",
                Filter = "memoQ XLIFF (*.mqxlz;*.mqxliff)|*.mqxlz;*.mqxliff",
                Multiselect = true,
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                paths = dialog.FileNames;
            }

            _removingMtMarks = true;
            UseWaitCursor = true;
            _status.Text = "Removing MT marks…";
            try
            {
                // A large document is ten megabytes of XML or more, read,
                // searched and zipped again: not work for the thread that
                // paints the window.
                var outcomes = await Task.Run(() => paths.Select(CleanMtMarks).ToList());
                ReportMtMarks(outcomes);
            }
            finally
            {
                UseWaitCursor = false;
                _removingMtMarks = false;
            }
        }

        /// <summary>One file. A failure is reported with the others rather than ending the run.</summary>
        private static (string Path, MtMarks.Result Result, string Error) CleanMtMarks(string path)
        {
            try
            {
                return (path, MtMarks.Clean(path), null);
            }
            catch (Exception ex)
            {
                return (path, null, ex.Message);
            }
        }

        /// <summary>The documentation page behind the report's "?": the steps, with the reasons for them.</summary>
        internal const string MtMarksDocsUrl = "https://docs.supervertaler.com/memoq/remove-mt-marks/";

        private void ReportMtMarks(List<(string Path, MtMarks.Result Result, string Error)> outcomes)
        {
            var written = outcomes.Count(o => o.Result?.WrittenTo != null);
            _status.Text = written == 0
                ? "No MT marks removed."
                : "MT marks removed: " + written + " clean cop" + (written == 1 ? "y" : "ies") + " written.";

            using (var dialog = new ReportDialog("Remove MT marks", MtMarksReport(outcomes), MtMarksDocsUrl))
                dialog.ShowDialog(this);
        }

        /// <summary>What was cleaned, where the copies went, and how to take them back into memoQ.</summary>
        internal static string MtMarksReport(IList<(string Path, MtMarks.Result Result, string Error)> outcomes)
        {
            var text = new StringBuilder();
            foreach (var o in outcomes)
            {
                var name = Path.GetFileName(o.Path);
                if (o.Error != null)
                {
                    text.AppendLine(name + ": not cleaned. " + o.Error);
                }
                else if (o.Result.WrittenTo == null)
                {
                    text.AppendLine(name + ": no MT marks in it, so nothing was written.");
                }
                else
                {
                    var engines = string.Join(", ", o.Result.Engines.Select(e => MtMarks.EngineLabel(e.Key) + ": " + e.Value));
                    text.AppendLine(name + ": " + o.Result.Removed + " MT mark" + (o.Result.Removed == 1 ? "" : "s")
                        + " removed (" + engines + ").");
                }
            }

            var written = outcomes.Where(o => o.Result?.WrittenTo != null).ToList();
            if (written.Count == 0)
                return text.ToString().TrimEnd();

            // Full paths: the next step is finding this folder in memoQ's Open
            // dialog. Normally one, but files picked from several folders each
            // get a Clean folder of their own.
            var folders = written.Select(o => Path.GetDirectoryName(o.Result.WrittenTo))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            text.AppendLine();
            text.AppendLine((written.Count == 1 ? "The clean copy is in " : "The clean copies are in ")
                + string.Join(" and ", folders) + ".");

            // The step that makes it work, and the one nobody would guess:
            // imported over the existing document, memoQ keeps the old marks.
            var packaged = written.Count(o => o.Result.Packaged);
            if (packaged > 0)
            {
                var one = packaged == 1;
                text.AppendLine();
                text.AppendLine("To put the clean " + (one ? "document" : "documents") + " back into memoQ, straight after exporting:");
                text.AppendLine("1. In Project home > Translations, select the " + (one ? "document and remove it" : "documents and remove them")
                    + " from the project.");
                text.AppendLine("2. On the Documents ribbon, choose Import > Import with options, open the Clean folder and select "
                    + (one ? "the file" : "the files (Ctrl+A)") + ". The action must say Import as new.");
                text.AppendLine("3. Open " + (one ? "the" : "a") + " document and click a row: the Review tab no longer shows an inserted match.");
                text.AppendLine();
                text.AppendLine("Importing over the existing " + (one ? "document" : "documents")
                    + " does not work: memoQ keeps the old marks. "
                    + "Anything changed in memoQ between the export and the import is lost. "
                    + "Keep the original " + (one ? "export" : "exports") + ": imported as new, "
                    + (one ? "it brings the document" : "they bring the documents") + " back as before. "
                    + "A memoQ server (online) project does not let you remove documents.");
            }

            if (written.Count > packaged)
            {
                text.AppendLine();
                text.AppendLine("A clean .mqxliff is for delivering as it is. To put a clean document back into memoQ, "
                    + "export it with Include skeleton and preview ticked, which saves an .mqxlz, and clean that.");
            }

            text.AppendLine();
            text.AppendLine("The ? in the title bar opens the full instructions.");
            return text.ToString().TrimEnd();
        }

        private async Task RemoveTradosMtMarksAsync()
        {
            if (_removingMtMarks) return;

            string[] paths;
            using (var dialog = new OpenFileDialog
            {
                Title = "Remove MT marks from a Trados return package",
                Filter = "Trados return package or SDLXLIFF (*.sdlrpx;*.sdlxliff)|*.sdlrpx;*.sdlxliff",
                Multiselect = true,
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                paths = dialog.FileNames;
            }

            _removingMtMarks = true;
            UseWaitCursor = true;
            _status.Text = "Removing MT marks…";
            try
            {
                var outcomes = await Task.Run(() => paths.Select(CleanTradosMtMarks).ToList());
                var written = outcomes.Count(o => o.Result?.WrittenTo != null);
                _status.Text = written == 0
                    ? "No MT marks removed."
                    : "MT marks removed: " + written + " clean cop" + (written == 1 ? "y" : "ies") + " written.";
                using (var report = new ReportDialog("Remove MT marks", TradosMtMarksReport(outcomes), TradosMtMarksDocsUrl))
                    report.ShowDialog(this);
            }
            finally
            {
                UseWaitCursor = false;
                _removingMtMarks = false;
            }
        }

        private static (string Path, MtMarks.Result Result, string Error) CleanTradosMtMarks(string path)
        {
            try
            {
                return (path, TradosMtMarks.Clean(path), null);
            }
            catch (Exception ex)
            {
                return (path, null, ex.Message);
            }
        }

        internal const string TradosMtMarksDocsUrl = MtMarksDocsUrl + "#trados-return-packages";

        /// <summary>What was cleaned, where the copies went, and that the copy is what to deliver.</summary>
        internal static string TradosMtMarksReport(IList<(string Path, MtMarks.Result Result, string Error)> outcomes)
        {
            var text = new StringBuilder();
            foreach (var o in outcomes)
            {
                var name = Path.GetFileName(o.Path);
                if (o.Error != null)
                {
                    text.AppendLine(name + ": not cleaned. " + o.Error);
                }
                else if (o.Result.WrittenTo == null)
                {
                    text.AppendLine(name + ": no MT marks in it, so nothing was written.");
                }
                else
                {
                    // No breakdown by engine, unlike the memoQ XLIFF report: memoQ
                    // names the engine only on rows edited after MT, so a count
                    // per engine would split one engine's rows into two lines.
                    text.AppendLine(name + ": " + o.Result.Removed + " MT mark" + (o.Result.Removed == 1 ? "" : "s") + " removed.");
                }
            }

            var written = outcomes.Where(o => o.Result?.WrittenTo != null).ToList();
            if (written.Count == 0)
                return text.ToString().TrimEnd();

            var folders = written.Select(o => Path.GetDirectoryName(o.Result.WrittenTo))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var one = written.Count == 1;
            text.AppendLine();
            text.AppendLine((one ? "The clean copy is in " : "The clean copies are in ") + string.Join(" and ", folders) + ".");
            text.AppendLine();
            text.AppendLine("Deliver the clean " + (one ? "copy" : "copies") + " instead of the original"
                + (one ? "" : "s") + ". Every row now reads as your own translation: Trados shows no AT on it. "
                + "Your translations, statuses and everything else are unchanged, and nothing in memoQ needs to change.");
            text.AppendLine();
            text.AppendLine("memoQ itself still shows the marks. If you export the return package again, clean the new one too.");
            text.AppendLine();
            text.AppendLine("The ? in the title bar opens the full instructions.");
            return text.ToString().TrimEnd();
        }

        /// <summary>
        /// A glossary row with alternates on both sides becomes one pair per
        /// alternate, matched by position: "regenereren / regeneratie |
        /// regenerate / regeneration" is two terms, not one term whose source is
        /// the string "regenereren / regeneratie" - which no segment will ever
        /// contain, so a row stored that way can never match in the grid.
        /// AutoPrompt writes such rows when a source word has two forms. A row
        /// whose sides do not split into the same number of parts is kept whole,
        /// because guessing the pairing would be worse than one unmatched row.
        /// </summary>
        private static List<TermbaseFiles.Row> SplitAlternates(IEnumerable<PromptGlossaryExtractor.Entry> entries)
        {
            var rows = new List<TermbaseFiles.Row>();
            var separator = new[] { " / " };

            foreach (var e in entries)
            {
                var sources = (e.Source ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries);
                var targets = (e.Target ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries);

                // The note travels with every row a pair splits into. It is the
                // only part of a prompt's term table that says WHY - "only in the
                // claims", "never in this sense" - and a termbase built without it
                // loses the reasoning while keeping the decision, which is the
                // half that ages worst.
                if (sources.Length > 1 && sources.Length == targets.Length)
                {
                    for (var i = 0; i < sources.Length; i++)
                        rows.Add(new TermbaseFiles.Row
                        {
                            Source = sources[i].Trim(),
                            Target = targets[i].Trim(),
                            Forbidden = e.Forbidden,
                            Notes = e.Note
                        });
                }
                else
                {
                    rows.Add(new TermbaseFiles.Row
                    {
                        Source = e.Source,
                        Target = e.Target,
                        Forbidden = e.Forbidden,
                        Notes = e.Note
                    });
                }
            }

            return rows;
        }

        /// <summary>
        /// Tick Read and Project for this termbase in the current memoQ project,
        /// releasing the Project tick from whichever termbase held it - the same
        /// single-project rule the Termbases window enforces.
        /// </summary>
        private static void MakeProjectTermbase(long id, string name)
        {
            var project = TermbaseSelection.CurrentProject;
            if (project == Guid.Empty) return;

            var ids = new List<long>(TermbaseSelection.ReadFor(project));
            if (!ids.Contains(id)) ids.Add(id);

            var flags = TermbaseSelection.All().Values.ToList();
            foreach (var f in flags) f.IsProject = f.Id == id;
            if (!flags.Any(f => f.Id == id))
                flags.Add(new TermbaseSelection.Flags { Id = id, IsProject = true, Name = name });

            TermbaseSelection.Save(project, ids, flags);
        }

        /// <summary>
        /// Names the prompt memoQ will use. It governs more of a translation than
        /// anything else here and, until now, could only be seen inside memoQ's
        /// own options dialog.
        /// </summary>
        private void RefreshPrompt()
        {
            var path = SharedSettings.PromptPath;

            if (string.IsNullOrWhiteSpace(path))
            {
                _prompt.Text = "the instructions in memoQ's settings";
                _prompt.ForeColor = SystemColors.GrayText;
                _prompt.ToolTipText = Tip("No library prompt is selected, so memoQ uses the Instructions box "
                    + "in its own Supervertaler settings. Click to choose a prompt.");
                return;
            }

            // The marker belongs to the FILE, not to the prompt: the tree and the
            // chooser both strip it, and the bar showing "... [memoQ]" beside
            // them made one prompt look like two things.
            var name = PromptLibrary.StripAppTag(Path.GetFileNameWithoutExtension(path));
            var prompt = FindPrompt(path);

            _prompt.Text = name;

            if (prompt == null)
            {
                _prompt.ForeColor = Color.Firebrick;
                _prompt.ToolTipText = Tip("memoQ has this prompt selected, but it is not in the "
                    + "library or is marked for another product. memoQ will fall back to the "
                    + "Instructions box in its own settings.");
                return;
            }

            // A prompt that declares a pair is checked against the project memoQ
            // last worked in, the same test the glossary gets.
            var declared = string.IsNullOrWhiteSpace(prompt.SourceLang) || string.IsNullOrWhiteSpace(prompt.TargetLang)
                ? null
                : prompt.SourceLang + " to " + prompt.TargetLang;

            var project = string.IsNullOrWhiteSpace(SharedSettings.SourceLang) || string.IsNullOrWhiteSpace(SharedSettings.TargetLang)
                ? null
                : SharedSettings.SourceLang + " to " + SharedSettings.TargetLang;

            var mismatched = declared != null && project != null
                && GlossaryDirection.Compare(SharedSettings.SourceLang, SharedSettings.TargetLang,
                        prompt.SourceLang, prompt.TargetLang) != GlossaryDirection.Relation.Aligned;

            _prompt.ForeColor = mismatched ? Color.Firebrick : SystemColors.ControlText;
            _prompt.ToolTipText = mismatched
                ? $"This prompt was written for {declared}, but the project is {project}. Its "
                  + "instructions and locked terminology are for the other direction."
                : (declared == null ? path : path + "   (" + declared + ")");
        }

        private static Supervertaler.Core.Models.PromptTemplate FindPrompt(string relativePath)
        {
            try
            {
                return new Supervertaler.Core.PromptLibrary().GetAllPrompts()
                    .FirstOrDefault(p => p != null && ForThisApp(p)
                        && string.Equals(p.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        private static bool ForThisApp(Supervertaler.Core.Models.PromptTemplate p)
        {
            var app = (p.App ?? "both").Trim().Trim(QuoteChars);
            return app.Length == 0
                || app.Equals("both", StringComparison.OrdinalIgnoreCase)
                || app.Equals(ThisApp, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Picks the prompt memoQ will use, writing it to the shared settings the
        /// plugin reads. Works with memoQ closed, like the glossary chooser.
        /// Prompts belonging to the other product are not offered: memoQ cannot
        /// run them and would fall back silently.
        /// </summary>
        private void ChoosePrompt()
        {
            List<Supervertaler.Core.Models.PromptTemplate> prompts;
            try
            {
                prompts = new Supervertaler.Core.PromptLibrary().GetAllPrompts()
                    .Where(p => p != null && !p.IsQuickLauncher && ForThisApp(p))
                    .OrderBy(p => p.Category ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not read the prompt library.\r\n\r\n" + ex.Message,
                    "Choose a prompt", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var chosen = PromptChooserForm.ChoosePrompt(this, prompts, SharedSettings.PromptPath);
            if (chosen == null) return;

            SharedSettings.PromptPath = chosen;
            RefreshPrompt();
            _status.Text = chosen.Length == 0
                ? "memoQ will use the instructions in its own settings."
                : "Active prompt: " + chosen;
        }

        /// <summary>
        /// Breaks a tooltip into lines a tooltip window can actually show.
        ///
        /// <para>A ToolStrip tooltip does no wrapping of its own: whatever it is
        /// given becomes one line, however long. A sentence of explanation
        /// therefore renders as a band stretching the width of the screen,
        /// drawn over the form underneath it, which is what three of these were
        /// doing.</para>
        ///
        /// <para>Break at spaces so a word is never split, and take the line
        /// length from what reads comfortably rather than from what fits: a
        /// tooltip wider than about sixty characters is being read as a
        /// paragraph, and belongs in the status bar instead.</para>
        /// </summary>
        private static string Tip(string text, int width = 58)
        {
            if (string.IsNullOrEmpty(text)) return text;

            var lines = new List<string>();
            foreach (var paragraph in text.Split(new[] { "\r\n" }, StringSplitOptions.None))
            {
                var line = new StringBuilder();
                foreach (var word in paragraph.Split(' '))
                {
                    if (line.Length > 0 && line.Length + 1 + word.Length > width)
                    {
                        lines.Add(line.ToString());
                        line.Clear();
                    }
                    if (line.Length > 0) line.Append(' ');
                    line.Append(word);
                }
                lines.Add(line.ToString());
            }

            return string.Join("\r\n", lines);
        }

        /// <summary>
        /// A toolbar button with an icon, falling back to text alone when the
        /// icon font has no such glyph. An empty label makes it icon-only, in
        /// which case the tooltip is the only name it has and must not be empty.
        ///
        /// <para><paramref name="onClick"/> has no default, deliberately. The
        /// AutoPrompt button shipped inert for an afternoon because a rewrite of
        /// this toolbar dropped its Click subscription: the button rendered,
        /// looked right, and did nothing, and only the menu route worked. A
        /// missing handler is invisible to everything except a person pressing
        /// it, so the way not to lose one again is to make the compiler ask.
        /// Pass null - visibly, and with a reason - for a button that acts
        /// through some other event.</para>
        /// </summary>
        private ToolStripButton Button(string text, string glyph, string tip,
                                       EventHandler onClick, Color? colour = null)
        {
            var image = Glyphs.Render(glyph, colour ?? SystemColors.ControlText, _iconSize);
            var iconOnly = string.IsNullOrEmpty(text) && image != null;

            var button = new ToolStripButton(text)
            {
                Image = image,
                DisplayStyle = image == null
                    ? ToolStripItemDisplayStyle.Text
                    : (iconOnly ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText),
                ForeColor = colour ?? SystemColors.ControlText,
                ToolTipText = Tip(tip),
                AutoToolTip = false
            };

            if (onClick != null) button.Click += onClick;
            return button;
        }

        /// <summary>
        /// The MCP toggle's caption and tooltip, which say which mode is ON
        /// rather than what pressing it would do. A toggle that reads as an
        /// instruction is ambiguous in exactly the situation it exists for:
        /// glancing at it to find out where Pre-translate is about to send the
        /// job.
        /// </summary>
        private void RefreshMcpMode()
        {
            if (_mcpMode == null) return;

            // The caption says which mode is ON, not what pressing it would do -
            // this is a switch, and the useful fact is the current state. It used
            // to go blank when off, which left an unlabelled icon in the corner
            // for the mode that is on almost all the time.
            _mcpMode.Text = _mcpMode.Checked ? "Claude Desktop" : "Claude Desktop: off";
            _mcpMode.DisplayStyle = _mcpMode.Image != null
                ? ToolStripItemDisplayStyle.ImageAndText
                : ToolStripItemDisplayStyle.Text;

            _mcpMode.ToolTipText = Tip(_mcpMode.Checked
                ? "Pre-translate hands the segments to Claude Desktop and inserts what it stages "
                  + "back. Nothing is charged to your API key.\r\n\r\nClick to switch back to the API."
                : "Pre-translate calls the model with your API key.\r\n\r\n"
                  + "Click to hand the segments to Claude Desktop instead.");
        }

        /// <summary>
        /// The memoQ project the plugin is working in, or a plain statement that
        /// it has not been told yet.
        ///
        /// <para>"Not told yet" is the state worth showing loudly: everything on
        /// this bar is recorded against a project, so choosing a memory bank
        /// before memoQ has sent a single request files it against whatever
        /// project came before - silently, and the usual cause is the MT engine
        /// not being selected in a newly created project.</para>
        /// </summary>
        /// <summary>
        /// The model memoQ will use. Read from the same shared settings the plugin
        /// reads, so this is what will actually run rather than what this program
        /// would have chosen.
        /// </summary>
        /// <summary>
        /// Whether memoQ would run this prompt if it were selected - the same three
        /// tests the plugin’s PromptResolver applies, repeated here because that
        /// class belongs to the plugin and pulling it in would drag the plugin’s
        /// logging with it. A prompt failing any of them is offered by neither.
        /// </summary>
        private static bool Runnable(PromptTemplate prompt)
        {
            if (prompt == null || string.IsNullOrWhiteSpace(prompt.RelativePath)) return false;
            if (prompt.IsQuickLauncher || !ForThisApp(prompt)) return false;

            var category = prompt.Category;
            if (string.IsNullOrWhiteSpace(category))
            {
                var rel = prompt.RelativePath ?? string.Empty;
                var slash = rel.IndexOfAny(new[] { '/', '\\' });
                category = slash > 0 ? rel.Substring(0, slash) : rel;
            }

            return category.Equals("Translate", StringComparison.OrdinalIgnoreCase)
                || category.StartsWith("Translate/", StringComparison.OrdinalIgnoreCase)
                || category.StartsWith("Translate\\", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsActivePrompt(PromptTemplate prompt)
        {
            var active = SharedSettings.PromptPath;
            return !string.IsNullOrWhiteSpace(active)
                && prompt != null
                && string.Equals(active, prompt.RelativePath, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Makes whichever kind of thing was right-clicked the active one. All
        /// three write the same settings the panel above the tree writes, so the
        /// two views cannot disagree.
        /// </summary>
        private void SetSelectedActive()
        {
            switch (_tree.SelectedNode?.Tag)
            {
                case BankNode bank:
                    ActivateBank(bank.Name);
                    return;

                case BankArticleNode article:
                    ActivateBank(article.Bank);
                    return;

            }

            var prompt = _tree.SelectedNode?.Tag as PromptTemplate;
            if (prompt == null) return;

            if (!Runnable(prompt))
            {
                MessageBox.Show(this,
                    "memoQ only runs prompts from the Translate folder that are marked for memoQ, "
                    + "so this one cannot be the active translation prompt.",
                    "Set as active prompt", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            SharedSettings.PromptPath = prompt.RelativePath;
            RefreshPrompt();
            MarkActiveNode();
            _status.Text = "Active prompt: " + prompt.Name + ". memoQ uses it on the next segment.";
        }

        /// <summary>
        /// Moves the bold mark to whichever node is active now, without rebuilding
        /// the tree - a rebuild collapses every folder and loses the selection,
        /// which is a lot to spend on one word changing.
        /// </summary>
        private void MarkActiveNode()
        {
            _tree.BeginUpdate();
            try
            {
                foreach (var node in AllNodes(_tree.Nodes))
                {
                    if (!(node.Tag is PromptTemplate p)) continue;

                    var active = IsActivePrompt(p);
                    var marked = node.NodeFont != null;
                    if (active == marked) continue;

                    // Only how it is drawn, never the text. The bullet this added
                    // and stripped was a third marker beside the bold and the
                    // colour, and editing a label to record state is a poor way to
                    // hold it - a prompt whose own name began with that character
                    // would have lost it.
                    node.NodeFont = active ? ActiveFont : null;
                    node.ForeColor = active ? Ui.Accent
                        : p.IsReadOnly ? SystemColors.GrayText : SystemColors.WindowText;
                }
            }
            finally { _tree.EndUpdate(); }
        }

        /// <summary>
        /// Records the bank against the project memoQ last worked in, exactly as
        /// the panel’s Bank row does - so a bank chosen here is remembered for the
        /// job in the same way.
        /// </summary>
        private void ActivateBank(string name)
        {
            MemoryBankPicker.Save(name);
            RefreshMemoryBank();
            RefreshProject();
            LoadTree();
            _status.Text = "Active memory bank: " + name + ". " + MemoryBankPicker.ProjectNote();
        }

        private void RefreshModel()
        {
            var provider = SharedSettings.ProviderOr(LlmProviders.Anthropic);
            var id = (SharedSettings.ModelOr("") ?? "").Trim();

            if (id.Length == 0)
            {
                _model.Text = "not set";
                _model.ForeColor = Color.Firebrick;
                _model.ToolTipText = Tip("No model is configured, so memoQ cannot translate. "
                    + "Click to choose one.");
                return;
            }

            var known = ModelCatalog.Entries(provider, showAll: true)
                .FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

            _model.Text = known == null || string.IsNullOrWhiteSpace(known.DisplayName) ? id : known.DisplayName;
            _model.ForeColor = SystemColors.ControlText;

            // A model in neither list is normal - a gateway, or one released after
            // this build - so it is stated rather than flagged.
            _model.ToolTipText = Tip(provider + " \u00b7 " + id
                + (known?.Description is string verdict && verdict.Length > 0 ? "\r\n\r\n" + verdict : "")
                + (known == null ? "\r\n\r\nNot in " + provider + "\u2019s list, which is normal for a gateway "
                                   + "or a model released after this build." : "")
                + "\r\n\r\nClick to choose a different one.");
        }

        /// <summary>
        /// Picks the model. The same short list the two settings dialogs show,
        /// because a recommendation that differs between windows is not one.
        /// </summary>
        private void ChooseModel()
        {
            var provider = SharedSettings.ProviderOr(LlmProviders.Anthropic);
            var current = (SharedSettings.ModelOr("") ?? "").Trim();

            var rows = ModelCatalog.Entries(provider, SharedSettings.ShowAllModels)
                .Select(e => new PromptChooserForm.ModelRow { Id = e.Id, Name = e.DisplayName, Verdict = e.Description })
                .ToList();

            // Whatever is configured stays on the list even when neither the short
            // list nor the last fetch carries it, so choosing something else and
            // changing your mind does not lose it.
            if (current.Length > 0 && !rows.Any(r => string.Equals(r.Id, current, StringComparison.OrdinalIgnoreCase)))
                rows.Insert(0, new PromptChooserForm.ModelRow { Id = current, Name = current, Verdict = "in use, not on " + provider + "\u2019s list" });

            var chosen = PromptChooserForm.ChooseModel(this, rows, current);
            if (chosen == null || chosen.Length == 0) return;

            SharedSettings.Model = chosen;
            RefreshModel();
            _status.Text = "Model: " + chosen + ". memoQ uses it on the next segment.";
        }

        private void RefreshProject()
        {
            if (_project == null) return;

            var name = (SharedSettings.MemoryBankProjectName ?? string.Empty).Trim();

            if (name.Length == 0)
            {
                _project.Text = "no project yet";
                _project.ForeColor = Color.Firebrick;
                _project.ToolTipText = Tip("memoQ has not said which project is open yet. Click here to take it "
                    + "from the document memoQ is showing (through the live document link), or click into "
                    + "a segment with Supervertaler as the MT engine. Until then a memory bank chosen here "
                    + "is recorded against whichever project came before.");
                return;
            }

            // Shown whole and wrapped: it is the panel's heading, every row below
            // is shortened against it, and a client name cut in half is worse
            // than two lines.
            //
            // And only shown as current when it IS current (#8). A recorded project
            // is whatever memoQ last said, which until the first request of a
            // session is yesterday's - and the heading showed it exactly as if it
            // were open now. The warning is in the heading itself, not only in a
            // tooltip, because a tooltip is read by nobody who is not already
            // suspicious.
            string suffix = null, why = null;
            switch (MemoQSession.Freshness())
            {
                case ProjectFreshness.EarlierSession:
                    suffix = " (earlier memoQ session)";
                    why = "memoQ reported this project in an earlier session and has not said which project is "
                        + "open now. Click into a segment in memoQ, or click here to sync, and it updates. If it "
                        + "stays like this, the project may not allow MT plugins - the live document link still "
                        + "tells Supervertaler which project is open.";
                    break;
                case ProjectFreshness.MemoQClosed:
                    suffix = " (memoQ is not running)";
                    why = "The last project memoQ reported. memoQ is not running, so it may not be the one you open next.";
                    break;
                case ProjectFreshness.CannotTell:
                    suffix = " (may be an earlier session)";
                    why = "memoQ is running, but whether it reported this project in this session could not be checked.";
                    break;
            }

            _project.Text = suffix == null ? name : name + suffix;
            _project.ForeColor = suffix == null ? SystemColors.ControlText : Ui.Caution;
            _project.ToolTipText = Tip(why == null
                ? "The memoQ project these apply to:\r\n" + name + "\r\n\r\nClick to sync with the project open in memoQ."
                : name + "\r\n\r\n" + why + "\r\n\r\nA memory bank chosen now is remembered for this project.");
        }

        /// <summary>
        /// Shows which memory bank is active, or says plainly that none is - which
        /// is a correct and common state rather than something missing.
        /// </summary>
        private void RefreshMemoryBank()
        {
            var bank = (SharedSettings.MemoryBank ?? string.Empty).Trim();

            // Switched off in Translation settings: the choice is kept and shown,
            // but the row says plainly that none of it is going to the model.
            if (!SharedSettings.SendMemoryBank)
            {
                _memoryBank.Text = (bank.Length == 0 ? "shared defaults" : bank) + " (not sent)";
                _memoryBank.ForeColor = SystemColors.GrayText;
                _memoryBank.ToolTipText = Tip("Sending the memory bank is switched off in Settings, "
                    + "Translation settings, so nothing from any bank - this one or _shared - reaches the "
                    + "model, for translation or AutoPrompt.\r\n\r\nClick to choose which bank this project "
                    + "uses when it is switched back on.");
                return;
            }

            if (bank.Length == 0)
            {
                // Not "none": the shared bank travels whether or not a client
                // bank is chosen, so saying none here would be a plain untruth
                // about what is going to the model.
                var shared = Supervertaler.Core.MemoryBanks.DirFor(
                    Supervertaler.Core.MemoryBankReader.SharedBankName);

                _memoryBank.Text = shared == null ? "none" : "shared defaults";
                _memoryBank.ForeColor = SystemColors.GrayText;
                _memoryBank.ToolTipText = Tip(shared == null
                    ? "No memory bank, and no shared bank either, so SuperMemory contributes "
                      + "nothing. Click to choose one."
                    : "No client bank. The _shared bank still goes with every request:\r\n" + shared
                      + ExtractNote()
                      + "\r\n\r\nClick to add a client bank on top of it.");
                return;
            }

            var dir = Supervertaler.Core.MemoryBanks.DirFor(bank);
            _memoryBank.Text = bank + (dir == null ? " (missing)" : "");
            _memoryBank.ForeColor = dir == null ? Color.Firebrick : SystemColors.ControlText;
            _memoryBank.ToolTipText = Tip(dir == null
                ? "There is no bank of this name under " + Supervertaler.Core.MemoryBanks.Root
                  + ", so nothing from it is reaching the model.\r\n\r\nClick to choose another."
                : "Sent with every translation request, and in full to AutoPrompt:\r\n" + dir
                  + ExtractNote()
                  + "\r\n\r\nClick to choose a different one.");
        }

        /// <summary>
        /// When the banks are large enough that only the part this job needs is
        /// sent, a line saying so and where the details are. Nothing to press:
        /// the selection is automatic, and this is only for someone who wonders.
        /// </summary>
        private static string ExtractNote()
        {
            var value = SharedSettings.BankExtract ?? "";
            var bar = value.IndexOf('|');
            if (bar <= 0) return "";

            var path = value.Substring(0, bar);
            if (!System.IO.File.Exists(path)) return "";

            return "\r\n\r\nThe banks are large, so this job gets only the part it needs: "
                + value.Substring(bar + 1) + ". What was chosen and why:\r\n" + path;
        }

        /// <summary>
        /// Picks the memory bank, and records it against the project memoQ last
        /// worked in so that leaving the job and coming back restores it.
        /// </summary>
        private void ChooseMemoryBank()
        {
            List<PromptChooserForm.BankRow> banks;
            try
            {
                banks = Supervertaler.Core.MemoryBanks.List()
                    .Where(n => !Supervertaler.Core.MemoryBanks.IsSharedName(n))
                    .Select(n => new PromptChooserForm.BankRow { Name = n, Articles = ArticleCount(n) })
                    .ToList();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not read the memory banks.\r\n\r\n" + ex.Message,
                    "Choose a memory bank", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            var choice = PromptChooserForm.ChooseBank(this, banks, SharedSettings.MemoryBank,
                MemoryBankPicker.ProjectNote());
            if (choice == null) return;

            // "New memory bank..." closes the chooser and comes back here rather
            // than nesting a second dialog inside it, so cancelling the name
            // leaves the user where they started instead of two dialogs deep.
            var chosen = choice.Create ? NewMemoryBank.Ask(this) : choice.Name;
            if (chosen == null) return;

            // Someone who typed _shared gets the shared bank, which goes with
            // every request already. Recording it as this project's bank would
            // take the place of the client bank it is meant to sit under.
            if (Supervertaler.Core.MemoryBanks.IsSharedName(chosen))
            {
                LoadTree();
                _status.Text = chosen + " is the shared bank. It goes with every request, under whichever "
                    + "bank is chosen, so it is not chosen for a project.";
                return;
            }

            MemoryBankPicker.Save(chosen);
            RefreshMemoryBank();
            RefreshProject();
            _status.Text = chosen.Length == 0
                ? "No client bank; the shared defaults still apply. " + MemoryBankPicker.ProjectNote()
                : "Active memory bank: " + chosen + ". " + MemoryBankPicker.ProjectNote();
        }

        /// <summary>
        /// How many articles a bank holds, for the chooser's detail line. Best
        /// effort: a bank that cannot be counted still has to be selectable.
        /// </summary>
        private static int ArticleCount(string bank)
        {
            try
            {
                var dir = Supervertaler.Core.MemoryBanks.DirFor(bank);
                if (dir == null) return 0;

                return Directory.GetFiles(dir, "*.md", SearchOption.AllDirectories)
                    .Count(f => !Supervertaler.Core.MemoryBankReader.IsIgnoredSidecar(f));
            }
            catch (Exception) { return 0; }
        }

        /// <summary>How Supervertaler translates: the same settings memoQ shows.</summary>
        // shared.txt is written by the plugin inside memoQ - a project switch,
        // the bank following it - and by memoQ's own dialog. Activated catches
        // the window coming to the front; this catches a change while it
        // already is. One stat call every two seconds, nothing parsed until
        // the stamp moves.
        private readonly Timer _settingsWatch = new Timer { Interval = 2000 };
        private long _termbasesStamp;
        private long _settingsStamp;
        private string _bankSeen;
        private string _projectSeen;

        private void StartSettingsWatch()
        {
            _settingsStamp = SharedSettings.FileStamp;
            _bankSeen = SharedSettings.MemoryBank ?? "";
            _projectSeen = SharedSettings.MemoryBankProject ?? "";
            _termbasesStamp = TermbaseSelection.FileStamp;
            _settingsWatch.Tick += (s, e) =>
            {
                // The selection file has its own life: the Termbases window
                // writes it, and so does a termbase made from a prompt.
                var termbases = TermbaseSelection.FileStamp;
                if (termbases != _termbasesStamp) { _termbasesStamp = termbases; RefreshTermbases(); }

                var stamp = SharedSettings.FileStamp;
                if (stamp == _settingsStamp) return;
                _settingsStamp = stamp;

                RefreshProject();
                RefreshMemoryBank();
                RefreshModel();
                RefreshMcpMode();

                // The tree marks the active bank and lists the open project's files;
                // rebuild it only when one of them moved.
                var bank = SharedSettings.MemoryBank ?? "";
                var project = SharedSettings.MemoryBankProject ?? "";
                if (!string.Equals(bank, _bankSeen, StringComparison.Ordinal)
                    || !string.Equals(project, _projectSeen, StringComparison.OrdinalIgnoreCase))
                {
                    _bankSeen = bank;
                    _projectSeen = project;
                    LoadTree();
                }
            };
            _settingsWatch.Start();
        }

        /// <summary>
        /// Asks the plugin to take the project from the document memoQ is
        /// showing. The plugin does this by itself on every preview report;
        /// this is for the translator who is looking at a name they know is
        /// wrong and wants it right now, with a reason when it cannot be.
        /// </summary>
        private async void SyncProject()
        {
            var bridge = MemoQBridgeClient.TryConnect(out var reason);
            if (bridge == null)
            {
                _status.Text = reason;
                MessageBox.Show(this, reason, "Sync with memoQ", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                KeyValuePair<bool, string> result;
                using (bridge) result = await bridge.SyncProjectAsync();

                RefreshProject();
                RefreshMemoryBank();
                LoadTree();
                _status.Text = result.Value;
                if (!result.Key)
                    MessageBox.Show(this, result.Value, "Sync with memoQ", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                _status.Text = "Sync with memoQ failed: " + ex.Message;
            }
        }

        // Kept for the life of the window: a description run outlives the
        // dialog that started it, and the host is what it reports back through.
        private ImagesHost _images;

        private void ShowImages()
        {
            if (_images == null) _images = new ImagesHost(this, ActivateBank, s => _status.Text = s);
            _images.Show();
        }

        private void ShowSettings()
        {
            using (var dialog = new SettingsForm())
            {
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    _status.Text = "Translation settings saved.";
            }
        }

        /// <summary>Opens the editor's page on the documentation site.</summary>
        private void OpenDocumentation()
        {
            try
            {
                // The front page of the memoQ documentation, not the page about
                // this window. It used to open the prompt editor's page, which
                // greets someone who pressed Help, Documentation with the heading
                // "Prompt Library & Editor" - accurate about this window and
                // confusing to anyone who wanted the product's documentation.
                Process.Start("https://docs.supervertaler.com/memoq/");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not open the documentation.\r\n\r\n" + ex.Message,
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void NewFolder()
        {
            var parent = SelectedFolderRelativePath();

            var name = Prompt("New folder", "Folder name:", "");
            if (string.IsNullOrWhiteSpace(name)) return;

            var relative = string.IsNullOrEmpty(parent) ? name.Trim() : parent + "/" + name.Trim();

            try
            {
                _library.CreateFolder(relative);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not create the folder.\r\n\r\n" + ex.Message,
                    "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            LoadTree();
        }

        private void DeleteSelected()
        {
            var node = _tree.SelectedNode;
            if (node == null) return;

            var prompt = node.Tag as PromptTemplate;
            if (prompt != null)
            {
                if (prompt.IsReadOnly)
                {
                    MessageBox.Show(this, "This prompt is read-only.", "Supervertaler",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                if (MessageBox.Show(this, "Delete \"" + prompt.Name + "\"?\r\n\r\nThis deletes the file.",
                        "Supervertaler", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;

                _library.DeletePrompt(prompt);
                _dirty = false;
                _current = null;
                Clear();
                SetEditingEnabled(false);
                LoadTree();
                return;
            }

            var folder = node.Tag as PromptFolderNode;
            if (folder == null) return;

            var count = CountPrompts(folder);
            var message = count == 0
                ? "Delete the folder \"" + folder.Name + "\"?"
                : "Delete the folder \"" + folder.Name + "\" and the " + count + " prompt(s) in it?";

            if (MessageBox.Show(this, message, "Supervertaler",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            _library.DeleteFolder(folder.RelativePath);
            _dirty = false;
            _current = null;
            Clear();
            SetEditingEnabled(false);
            LoadTree();
        }

        private static int CountPrompts(PromptFolderNode folder)
        {
            return folder.Prompts.Count + folder.Children.Sum(CountPrompts);
        }

        private void MoveSelected()
        {
            var prompt = _tree.SelectedNode?.Tag as PromptTemplate;
            if (prompt == null) return;

            if (prompt.IsReadOnly)
            {
                MessageBox.Show(this, "This prompt is read-only.", "Supervertaler",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!ConfirmDiscard()) return;

            var folders = new List<string> { "" };
            CollectFolders(_library.GetFolderStructure(), folders);

            using (var dlg = new FolderPickerDialog(folders, prompt.Category))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                try
                {
                    _library.MovePrompt(prompt, dlg.Selected);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not move the prompt.\r\n\r\n" + ex.Message,
                        "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                LoadTree();
                SelectPrompt(prompt.RelativePath);
            }
        }

        private static void CollectFolders(PromptFolderNode node, List<string> into)
        {
            if (node == null) return;

            foreach (var child in node.Children.OrderBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                into.Add(child.RelativePath);
                CollectFolders(child, into);
            }
        }

        private string SelectedFolderRelativePath()
        {
            var node = _tree.SelectedNode;
            while (node != null)
            {
                var folder = node.Tag as PromptFolderNode;
                if (folder != null) return folder.RelativePath ?? "";
                node = node.Parent;
            }
            return "";
        }

        private void OpenLibraryFolder()
        {
            try
            {
                var dir = SupervertalerPaths.PromptLibraryDir;
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Supervertaler",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void InsertAtCaret(string text)
        {
            if (!_editor.Enabled) return;

            var at = _editor.SelectionStart;
            _editor.SelectedText = text;
            _editor.SelectionStart = at + text.Length;
            _editor.SelectionLength = 0;
            _editor.Focus();
        }

        // -- editing state -------------------------------------------------

        private void EditorTextChanged(object sender, EventArgs e)
        {
            if (_loading || _highlighting) return;

            MarkDirty();
            _highlightTimer.Stop();
            _highlightTimer.Start();
        }

        private void Highlight()
        {
            if (_editor.IsDisposed || !_editor.IsHandleCreated) return;

            _highlighting = true;
            try
            {
                var found = MarkdownHighlighter.Apply(_editor, _editorFont);
                ReportWarnings(found);
            }
            finally
            {
                _highlighting = false;
            }
        }

        /// <summary>
        /// Turns the placeholders found into the two things worth telling an
        /// author: one they misspelled, and one the host they are targeting will
        /// not fill in.
        /// </summary>
        private void ReportWarnings(List<string> found)
        {
            _warnings.BeginUpdate();
            try
            {
                _warnings.Items.Clear();

                var distinct = found.Distinct(StringComparer.Ordinal).ToList();

                foreach (var token in distinct.Where(t => !Placeholders.IsKnown(t)))
                {
                    _warnings.Items.Add(token + " is not a placeholder Supervertaler substitutes – "
                        + "it will reach the model literally.");
                }

                var app = NormaliseApp((string)_app.SelectedItem);
                if (app == "both" || app == "memoq")
                {
                    var unfilled = distinct
                        .Select(Placeholders.Find)
                        .Where(p => p != null && !p.FilledByMemoQ)
                        .Select(p => p.Token)
                        .ToList();

                    if (unfilled.Count > 0)
                    {
                        _warnings.Items.Add("In memoQ, " + string.Join(", ", unfilled)
                            + " is replaced with nothing. memoQ sends the segments in a numbered "
                            + "batch instead, so a prompt for it should refer to those, not to these.");
                    }
                }

                _warnings.Visible = _warnings.Items.Count > 0;
            }
            finally
            {
                _warnings.EndUpdate();
            }
        }

        private void MarkDirty()
        {
            if (_loading || _highlighting) return;

            // A memory-bank article has no PromptTemplate behind it, and the test
            // used to be _current == null alone - so typing in an article never
            // marked the window unsaved, and switching away discarded it without
            // asking. Nothing is open only when both are null.
            if (_current == null && _articlePath == null) return;

            // A read-only prompt cannot be edited, so anything that reaches here
            // for one is machinery, not the user.
            if (_current != null && _current.IsReadOnly) return;
            if (_dirty) return;

            _dirty = true;
            UpdateDirtyUi();
        }

        private void UpdateDirtyUi()
        {
            // Same three things. With only the prompt case here the Save button
            // stayed grey while an edited article sat unsaved beside it, which
            // reads as "there is nothing to save" rather than as a bug.
            var editable = (_current != null && !_current.IsReadOnly)
                           || _articlePath != null;

            _save.Enabled = _dirty && editable;
            _dirtyLabel.Text = _dirty ? "Unsaved changes" : "";
        }

        private void SetEditingEnabled(bool enabled)
        {
            _name.ReadOnly = !enabled;
            _description.ReadOnly = !enabled;
            _app.Enabled = enabled;
            _sortOrder.Enabled = enabled;
            _editor.ReadOnly = !enabled;
            _editor.BackColor = enabled ? SystemColors.Window : SystemColors.Control;
            _insert.Enabled = enabled;
            UpdateDirtyUi();
        }

        /// <summary>
        /// True when it is safe to move on: nothing to save, saved, or discarded.
        /// </summary>
        private bool ConfirmDiscard()
        {
            if (!_dirty || _current == null) return true;

            // Nothing could have been written to a read-only prompt, so there is
            // nothing to ask about. Discard and carry on.
            if (_current.IsReadOnly)
            {
                _dirty = false;
                UpdateDirtyUi();
                return true;
            }

            var answer = MessageBox.Show(this,
                "Save changes to \"" + (_current.Name ?? "this prompt") + "\"?",
                "Supervertaler", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

            if (answer == DialogResult.Cancel) return false;

            // A refused save must not read as a completed one - that is what left
            // the question being asked again on the next click, with no answer
            // that ended it. No still discards, so there is always a way out.
            if (answer == DialogResult.Yes) return Save();

            _dirty = false;
            UpdateDirtyUi();
            return true;
        }

        // -- small dialogs -------------------------------------------------

        private string Prompt(string title, string label, string initial)
        {
            using (var dlg = new TextInputDialog(title, label, initial))
                return dlg.ShowDialog(this) == DialogResult.OK ? dlg.Value : null;
        }
    }
}
