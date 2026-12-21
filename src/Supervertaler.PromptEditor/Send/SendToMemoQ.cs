using System;
using System.Diagnostics;
using System.Threading;

namespace Supervertaler.PromptEditor.Send
{
    /// <summary>
    /// What Send to memoQ needs from memoQ's windows. The real one is
    /// <see cref="UiaMemoQWindows"/> (Windows' COM UI Automation); the tests
    /// use a scripted fake, so every path below is tested without a memoQ.
    /// Controls are named by memoQ's own control names (its automation IDs),
    /// which do not change with memoQ's interface language.
    /// </summary>
    // Public only so that tools\send-to-memoq-test.ps1 can implement a fake
    // memoQ in a compiled snippet; nothing outside this exe uses it.
    public interface IMemoQWindows
    {
        /// <summary>Exactly one memoQ is running and has a main window.</summary>
        bool IsRunning();

        /// <summary>
        /// The automation ID of the modal window memoQ shows now (one owned by its
        /// main window, with the main window disabled); "" for one without an ID;
        /// null when memoQ shows none.
        /// </summary>
        string ModalDialogue();

        /// <summary>That window's title, for messages.</summary>
        string ModalDialogueTitle();

        /// <summary>
        /// Shows a ribbon tab (its internal name, e.g. rpPreparation). The real
        /// one may do it as part of the next <see cref="PressRibbonButton"/>.
        /// </summary>
        bool SelectRibbonTab(string tab);

        /// <summary>
        /// Presses a ribbon button in <paramref name="group"/> (its internal name):
        /// the one whose caption is <paramref name="caption"/>, or the first when
        /// it is null. Does not wait for what the button opens. False when the
        /// button was not found.
        /// </summary>
        bool PressRibbonButton(string group, string caption);

        /// <summary>Ticks a radio button in the dialogue and reads it back: true only when it is then ticked.</summary>
        bool SelectOption(string dialogue, string control);

        /// <summary>A check box's or radio button's state; null when the control is not there.</summary>
        bool? IsOn(string dialogue, string control);

        string ReadText(string dialogue, string control);

        /// <summary>Presses a button in the dialogue. False when it is not there.</summary>
        bool Press(string dialogue, string control);

        /// <summary>A progress bar's value and maximum, or null.</summary>
        double[] ReadProgress(string dialogue, string control);

        /// <summary>
        /// Presses every control in the dialogue whose UI Automation name is
        /// <paramref name="name"/>, in the order memoQ lays them out, and returns
        /// how many were pressed. For memoQ's WPF dialogues, whose links and
        /// buttons have no automation ID (the TM selector: "Deselect all", "OK").
        /// With <paramref name="thenNoneTicked"/>, every check box in the dialogue
        /// must then read unticked: -1 when one stays ticked.
        /// </summary>
        int PressNamed(string dialogue, string name, bool thenNoneTicked);

        /// <summary>
        /// memoQ's main window answers a message within 2 s: its window thread
        /// is back in a message loop, not still unwinding a dialogue.
        /// </summary>
        bool Responsive();
    }

    /// <summary>
    /// The whole-document Send to memoQ, as Michael decided it
    /// (docs/design/memoq-review-grid.md): reset every row of the active
    /// document to Not started, then Pre-translate it, so that the staged
    /// translations replace what is there. Supervertaler presses OK in both
    /// dialogues itself, but only after setting and reading back what it needs
    /// in each; anything unexpected stops the send and leaves memoQ's dialogue
    /// open for the translator, with a message saying why.
    ///
    /// <para>No row's status changes before Pre-translate is known to be
    /// acceptable (decided 21 December 2026, after a real job with 12 TMs
    /// selected). So Pre-translate is opened first, checked and put right
    /// (TMs and LiveDocs corpora deselected), and cancelled; only then are the
    /// statuses reset and Pre-translate opened again, put right again and
    /// confirmed. In memoQ's code (MemoQ.Project 12.7, read with REA) the
    /// project's TM choice is saved only after Pre-translate's OK, yet a live
    /// check on 21 December 2026 showed a deselection made in the selector
    /// still there after Pre-translate's Cancel. So once the selector's OK has
    /// gone in, the send treats the TM choice as changed, whatever happens
    /// next, and every message says so; the second pass checks it again.</para>
    ///
    /// <para>The send is announced to the plugin before the reset and ended in
    /// a finally (step 1, SendInProgress), so rows with nothing staged give no
    /// warnings and memoQ's Progress window closes by itself.</para>
    ///
    /// <para>Runs on a background thread: every step waits on memoQ. Each wait
    /// has a limit, and cancelling is checked in every wait.</para>
    /// </summary>
    internal sealed class SendToMemoQ
    {
        // memoQ's own names (read from its forms; see the design note).
        internal const string RibbonTab = "rpPreparation";
        internal const string StatusGroup = "rpgPreparationSegmentStatus";
        internal const string StatusButton = "Change Segment Status";
        internal const string TranslateGroup = "rpgPreparationTranslations";
        internal const string StatusDialogue = "ChangeSegmentStatusForm";
        internal const string PreTranslateDialogue = "PreTranslateAndStatisticsNewForm";
        internal const string ResourceDialogue = "PreTranslateTMAndCorporaSelectorForm";
        internal const string ProgressWindow = "ProgressForm";

        /// <summary>A big document's dialogue took 6 to 8 s to appear (834 rows); then one more press.</summary>
        internal static TimeSpan DialogueWait = TimeSpan.FromSeconds(15);
        /// <summary>For memoQ to finish the reset, or to start Pre-translate's progress.</summary>
        internal static TimeSpan StepWait = TimeSpan.FromMinutes(2);
        /// <summary>For Pre-translate itself: 834 rows took about 14 s; several thousand, a few minutes.</summary>
        internal static TimeSpan PreTranslateWait = TimeSpan.FromMinutes(25);
        /// <summary>How long the plugin treats a send as running (at most its 30 minutes).</summary>
        internal const int SendSeconds = 1800;

        internal enum Outcome { Done, DoneWithWarnings, Stopped, Cancelled }

        /// <summary>How a finished send's message begins; replaced when the check finds rows that did not land.</summary>
        public const string DoneText = "Sent to memoQ. Pre-translate finished, and the staged translations are in the document.";

        internal sealed class Result
        {
            public Outcome Outcome;
            public string Message;
            /// <summary>memoQ's own report from the Progress window, when it had one.</summary>
            public string Details;
            /// <summary>Whether the reset had happened when the send stopped.</summary>
            public bool StatusesReset;
        }

        private readonly IMemoQWindows _ui;
        private readonly Func<string> _beginSend;
        private readonly Action<string> _endSend;
        private readonly Action<string> _say;
        private readonly Func<long> _nowMs;
        private readonly Action<int> _sleepMs;
        private readonly Action<string> _log;

        private CancellationToken _cancel;
        private bool _reset;
        private bool _preTranslating;
        /// <summary>The TM selector's OK went in: memoQ may keep a new TM choice for the project.</summary>
        private bool _selectorConfirmed;
        /// <summary>And Pre-translate then read "TMs: 0, LiveDocs corpora: 0".</summary>
        private bool _resourcesDeselected;

        /// <param name="beginSend">Opens the plugin's send window and returns its token (POST /v1/send/begin).</param>
        /// <param name="endSend">Closes it (POST /v1/send/end); called in a finally.</param>
        /// <param name="say">Progress for the window's status line.</param>
        /// <param name="log">Every step, for editor.log (<see cref="SendLog"/>).</param>
        internal SendToMemoQ(IMemoQWindows ui, Func<string> beginSend, Action<string> endSend, Action<string> say,
            Func<long> nowMs = null, Action<int> sleepMs = null, Action<string> log = null)
        {
            _log = log ?? (_ => { });
            _ui = ui;
            _beginSend = beginSend;
            _endSend = endSend;
            var show = say ?? (_ => { });
            _say = line => { _log(line); show(line); };
            var clock = Stopwatch.StartNew();
            _nowMs = nowMs ?? (() => clock.ElapsedMilliseconds);
            _sleepMs = sleepMs ?? (ms => Thread.Sleep(ms));
        }

        internal Result Run(CancellationToken cancel)
        {
            _cancel = cancel;
            _reset = false;
            _preTranslating = false;
            _selectorConfirmed = false;
            _resourcesDeselected = false;
            try
            {
                return RunSteps();
            }
            catch (CancelledInMemoQ closed)
            {
                return Finish(Outcome.Cancelled, closed.Message);
            }
            catch (OperationCanceledException)
            {
                return Finish(Outcome.Cancelled, "Send to memoQ was stopped. Anything memoQ shows now is left for you. " + Undone());
            }
            catch (StopException stop)
            {
                return Finish(Outcome.Stopped, stop.Message);
            }
            catch (Exception ex)
            {
                // The plugin's bridge refusing the start, or anything unforeseen.
                return Finish(Outcome.Stopped, "Send to memoQ stopped: " + ex.Message + " " + Undone());
            }
        }

        private Result RunSteps()
        {
            if (!_ui.IsRunning()) Stop("memoQ is not running (or more than one memoQ is). Open the document in memoQ and try again.");

            // A Progress window left from an earlier run keeps memoQ's main
            // window disabled. memoQ's own Close button, by name.
            if (_ui.ModalDialogue() == ProgressWindow)
            {
                _say("Closing memoQ's earlier Progress window...");
                _ui.Press(ProgressWindow, "bClose");
                WaitUntil(() => _ui.ModalDialogue() == null, TimeSpan.FromSeconds(10),
                    "memoQ's Progress window from an earlier run did not close. Close it and try again.");
            }

            var open = _ui.ModalDialogue();
            if (open != null)
                Stop("memoQ has a window open (" + Title() + "). Close it and try again.");

            // The Preparation tab stays shown afterwards: reading the tab the
            // translator had and showing it again cost 6 to 8 s (third live run).
            string token = null;
            try
            {
                token = _beginSend();
                _log("plugin's send window opened");

                CheckPreTranslateFirst();

                var details = ResetStatuses();
                if (details != null)
                    Stop("memoQ reported a problem while changing the statuses, so nothing was pre-translated: " + details);

                PreTranslate();
                _say("Step 5 of 5: memoQ is pre-translating...");
                details = WaitForMemoQ(PreTranslateDialogue, PreTranslateWait,
                    "memoQ's Pre-translate did not finish within " + (int)PreTranslateWait.TotalMinutes
                    + " minutes. It may still be running; check memoQ.");

                var remembered = _resourcesDeselected ? " " + NoTmsNow : "";
                return details == null
                    ? Finish(Outcome.Done, DoneText + remembered)
                    : Finish(Outcome.DoneWithWarnings, "Sent to memoQ, but memoQ reported warnings (shown below). "
                                                       + "Check the rows it names." + remembered, details);
            }
            finally
            {
                if (token != null)
                {
                    try { _endSend(token); _log("plugin's send window closed"); }
                    catch (Exception ex) { _log("closing the plugin's send window failed (it lapses by itself): " + ex.Message); }
                }
            }
        }

        // ---- step 1: every row of the active document to Not started -------

        private string ResetStatuses()
        {
            _say("Step 2 of 5: opening Change segment status...");
            Open(StatusGroup, StatusButton, StatusDialogue, "Change segment status");

            Require(_ui.SelectOption(StatusDialogue, "rbActiveDoc"), StatusDialogue,
                "Supervertaler could not set the scope to Active document in Change segment status.");
            Require(_ui.SelectOption(StatusDialogue, "rbAllRows"), StatusDialogue,
                "Supervertaler could not choose \"All rows in scope\" in Change segment status.");
            Require(_ui.SelectOption(StatusDialogue, "rbNewNotStarted"), StatusDialogue,
                "Supervertaler could not choose the new status Not started in Change segment status.");

            // Recorded before anything else can throw: once OK went in, memoQ is
            // resetting, whatever stops the send next (a cancel included).
            var pressed = _ui.Press(StatusDialogue, "bOK");
            _reset = pressed;
            Require(pressed, StatusDialogue, "Supervertaler could not press OK in Change segment status.");
            _log("OK pressed in Change segment status: statuses are being reset");
            _say("Step 3 of 5: resetting every row to Not started...");

            return WaitForMemoQ(StatusDialogue, StepWait,
                "memoQ did not finish changing the statuses. Nothing was pre-translated.");
        }

        // ---- step 1: Pre-translate checked and put right, then cancelled -----

        /// <summary>
        /// Opens Pre-translate, checks it and puts right what can be (scope,
        /// TMs and corpora), and cancels it, before any status changes. A
        /// Pre-translate that cannot be made acceptable stops the send here,
        /// with no row changed (the TM choice may be, see the class note).
        /// </summary>
        private void CheckPreTranslateFirst()
        {
            _say("Step 1 of 5: checking memoQ's Pre-translate settings...");
            Open(TranslateGroup, null, PreTranslateDialogue, "Pre-translate");
            PreparePreTranslate();

            // Cancel changes no row. It may keep the TM choice made above (seen
            // live), so the flags about it stay set.
            Require(_ui.Press(PreTranslateDialogue, "bCancel"), PreTranslateDialogue,
                "Supervertaler could not press Cancel in Pre-translate after checking it.");
            WaitUntil(() => _ui.ModalDialogue() == null, TimeSpan.FromSeconds(10),
                "memoQ's Pre-translate did not close after Cancel. Close it yourself. " + Undone());
            _log("Pre-translate is acceptable; cancelled it before changing any status");
        }

        // ---- step 4: Pre-translate the active document ----------------------

        private void PreTranslate()
        {
            _say("Step 4 of 5: opening Pre-translate...");
            Open(TranslateGroup, null, PreTranslateDialogue, "Pre-translate");

            // Checked again just before OK: memoQ opens it with the project's
            // saved choices, not those of the cancelled first look.
            PreparePreTranslate();

            var pressed = _ui.Press(PreTranslateDialogue, "btnOk");
            _preTranslating = pressed;
            Require(pressed, PreTranslateDialogue, "Supervertaler could not press OK in Pre-translate.");
            _log("OK pressed in Pre-translate");
        }

        /// <summary>
        /// Scope Active document, machine translation on, no fragment
        /// assembling, and no TM or LiveDocs corpus (deselected when there are).
        /// A few reads and presses, whatever the size of the document; the TM
        /// selector is two presses however many TMs it lists.
        /// </summary>
        private void PreparePreTranslate()
        {
            Require(_ui.SelectOption(PreTranslateDialogue, "rbActiveDoc"), PreTranslateDialogue,
                "Supervertaler could not set the scope to Active document in Pre-translate.");
            Require(_ui.IsOn(PreTranslateDialogue, "cbUseMT") == true, PreTranslateDialogue,
                "In Pre-translate, \"Use machine translation if there is no TM or corpus match\" is not ticked, "
                + "so nothing staged would arrive.");
            Require(_ui.IsOn(PreTranslateDialogue, "cbFragmentSearch") == false, PreTranslateDialogue,
                "In Pre-translate, \"Perform fragment assembling\" is ticked (or could not be read). It would fill "
                + "rows with pieces of TM text.");

            var count = _ui.ReadText(PreTranslateDialogue, "lbTMsAndCorporaCount");
            if (SendChecks.NoTmsOrCorpora(count)) return;
            Require(count != null, PreTranslateDialogue,
                "Supervertaler could not read how many TMs and LiveDocs corpora Pre-translate would use.");
            _log("Pre-translate would use \"" + count + "\": deselecting them");
            DeselectResources(count);
        }

        /// <summary>
        /// memoQ's "Select TMs and LiveDocs corpora..." dialogue: Deselect all for
        /// TMs and for corpora, OK, and the count read back as none.
        /// </summary>
        private void DeselectResources(string before)
        {
            const string what = "\"Select TMs and LiveDocs corpora\"";
            Require(_ui.Press(PreTranslateDialogue, "llSelectTMsAndCorpora"), PreTranslateDialogue,
                "Pre-translate would use TMs or LiveDocs corpora (" + before + "), and Supervertaler could not open "
                + "\"Select TMs and LiveDocs corpora...\" to deselect them.");

            var deadline = _nowMs() + (long)DialogueWait.TotalMilliseconds;
            while (true)
            {
                Check();
                if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
                var now = _ui.ModalDialogue();
                if (now == ResourceDialogue) break;
                if (now != null && now != "" && now != PreTranslateDialogue) StopForeign(now, "instead of " + what);
                if (_nowMs() > deadline)
                    Stop("memoQ's " + what + " dialogue did not open, so the TMs and LiveDocs corpora could not be "
                         + "deselected. Pre-translate is left open for you. " + Undone());
                Sleep(250);
            }
            _log(what + " is open");

            var pressed = _ui.PressNamed(ResourceDialogue, "Deselect all", true);
            if (pressed == -1)
                StopIn(ResourceDialogue, "Supervertaler pressed \"Deselect all\" in " + what + ", but some TMs or LiveDocs "
                                         + "corpora stayed ticked. To finish it yourself: untick them there and click OK, "
                                         + "cancel Pre-translate, and send again.");
            if (pressed < 1)
                StopIn(ResourceDialogue, "Supervertaler could not press \"Deselect all\" in " + what + ". To do it "
                                         + "yourself: click both \"Deselect all\" links there and OK, cancel Pre-translate, "
                                         + "and send again.");
            _log("Deselect all pressed " + pressed + " time(s)");

            // Recorded before anything else can throw: once the selector's OK
            // went in, memoQ may keep the new choice for the project.
            var ok = _ui.PressNamed(ResourceDialogue, "OK", false);
            if (ok > 0) _selectorConfirmed = true;
            if (ok != 1)
                StopIn(ResourceDialogue, "Supervertaler could not press OK in " + what + ".");
            WaitUntil(() => _ui.ModalDialogue() != ResourceDialogue, TimeSpan.FromSeconds(10),
                "memoQ's " + what + " dialogue did not close after OK. It is left open for you. " + Undone());

            var after = _ui.ReadText(PreTranslateDialogue, "lbTMsAndCorporaCount");
            Require(SendChecks.NoTmsOrCorpora(after), PreTranslateDialogue,
                "After deselecting them, Pre-translate still shows \"" + (after ?? "(unreadable)") + "\" for TMs and "
                + "LiveDocs corpora. A TM match would replace the text of rows.");
            _resourcesDeselected = true;
            _log("TMs and LiveDocs corpora deselected: \"" + after + "\"");
        }

        /// <summary>Stops with a dialogue other than Pre-translate left open (it is the translator's now).</summary>
        private void StopIn(string dialogue, string why)
        {
            _log("check failed in " + dialogue + ": " + why);
            if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
            Stop(why + " The dialogue is left open for you. " + Undone());
        }

        /// <summary>
        /// memoQ shows nothing for a moment between a dialogue's OK and its
        /// Progress window: about 1.7 s after Pre-translate's OK in the timing run
        /// of 21 December 2026, when the send took that moment for the end and
        /// closed the plugin's send window while memoQ was still to ask for rows.
        /// So "nothing open" counts as finished only once Progress has been seen,
        /// or after this long with nothing at all (a Progress window that came
        /// and went between two looks).
        /// </summary>
        internal static readonly TimeSpan QuietWait = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Until memoQ has finished what OK started: its Progress window seen and
        /// gone. While it works, it may still show <paramref name="step"/>
        /// (closing) and its Progress window. A clean run closes the Progress
        /// window by itself ("Close on finish"); one with warnings leaves it open
        /// at 100%, and then memoQ's report is read and the window closed.
        /// Returns that report, or null for a clean run. Any other window stops
        /// the send and is left for the translator.
        /// </summary>
        private string WaitForMemoQ(string step, TimeSpan limit, string tooLong)
        {
            var deadline = _nowMs() + (long)limit.TotalMilliseconds;
            long fullSince = -1, unnamedSince = -1, quietSince = -1;
            var progressSeen = false;

            while (true)
            {
                Check();
                if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
                var now = _ui.ModalDialogue();

                if (now == null)
                {
                    if (progressSeen) { _log("memoQ's Progress window has closed: " + step + " finished"); return null; }
                    if (quietSince < 0) quietSince = _nowMs();
                    else if (_nowMs() - quietSince >= (long)QuietWait.TotalMilliseconds)
                    {
                        _log("memoQ showed no Progress window for " + (int)QuietWait.TotalSeconds + " s after " + step + "; taken as finished");
                        return null;
                    }
                }
                else quietSince = -1;

                if (now == null) { }
                else if (now == ProgressWindow)
                {
                    if (!progressSeen) _log("memoQ's Progress window is up");
                    progressSeen = true;
                    unnamedSince = -1;
                    var p = _ui.ReadProgress(ProgressWindow, "progressBarAll");
                    var full = p != null && p[1] > 0 && p[0] >= p[1];
                    if (!full) fullSince = -1;
                    else if (fullSince < 0) fullSince = _nowMs();
                    else if (_nowMs() - fullSince >= 2000)
                    {
                        // Finished, and still open: memoQ has something to say.
                        var text = _ui.ReadText(ProgressWindow, "rtbMain");
                        _ui.Press(ProgressWindow, "bClose");
                        WaitUntil(() => _ui.ModalDialogue() != ProgressWindow, TimeSpan.FromSeconds(10),
                            "memoQ's Progress window did not close. Close it yourself.");
                        return string.IsNullOrWhiteSpace(text) ? "(memoQ's Progress window gave no details)" : text.Trim();
                    }
                }
                else if (now == "")
                {
                    // A window Supervertaler cannot name (memoQ's main window is
                    // disabled, so memoQ is busy): it may be memoQ's own Progress
                    // window, not recognised, during a Pre-translate of 1,900 rows.
                    // Busy until it is gone, within the step's limit; never taken
                    // for finished, and never stopped for after a minute.
                    if (unnamedSince < 0)
                    {
                        unnamedSince = _nowMs();
                        _log("memoQ shows a window Supervertaler does not recognise; waiting until it closes");
                    }
                }
                else if (now != step)
                {
                    StopForeign(now, "while it worked");
                }

                if (_nowMs() > deadline) Stop(tooLong);
                Sleep(250);
            }
        }

        // ---- helpers --------------------------------------------------------

        /// <summary>
        /// Shows the Preparation tab, presses the button and waits for exactly
        /// the expected dialogue. A first press can come to nothing while memoQ
        /// settles, so it presses once more - but only when memoQ shows nothing,
        /// never over a dialogue that is merely slow.
        /// </summary>
        private void Open(string group, string caption, string dialogue, string what)
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                Check();
                // After a dialogue closes (Pre-translate's posted Cancel), memoQ
                // may still be unwinding it: the live run of 21 December 2026
                // pressed the next ribbon button 14 ms after Cancel and lost the
                // dialogue it opened. Pressed only once memoQ answers.
                var waited = _nowMs();
                WaitUntil(() => _ui.Responsive(), TimeSpan.FromSeconds(15),
                    "memoQ did not respond for 15 s, so the send stopped before opening " + what + ". " + Undone());
                _log("memoQ responds (" + (_nowMs() - waited) + " ms)");
                if (!_ui.SelectRibbonTab(RibbonTab))
                    Stop("Supervertaler could not show memoQ's Preparation tab. " + Undone());

                _log("pressing " + what + " (attempt " + attempt + ")");
                if (!_ui.PressRibbonButton(group, caption))
                {
                    if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
                    Stop("Supervertaler could not find memoQ's " + what + " button"
                         + (caption == null ? "" : " (\"" + caption + "\"; memoQ in another interface language is not supported yet)")
                         + ". " + Undone());
                }

                var deadline = _nowMs() + (long)DialogueWait.TotalMilliseconds;
                while (_nowMs() <= deadline)
                {
                    Check();
                    if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
                    var now = _ui.ModalDialogue();
                    if (now == dialogue) { _log(what + " is open"); return; }
                    if (now != null && now != "") StopForeign(now, "instead of " + what);
                    Sleep(250);
                }

                var last = _ui.ModalDialogue();
                if (last == "")
                    Stop("memoQ shows " + Title() + ", but Supervertaler could not tell which window it is, "
                         + "so the send stopped. It is left open for you. " + Undone());
                if (last != null) StopForeign(last, "instead of " + what);
                _log(what + " did not open within " + (int)DialogueWait.TotalSeconds + " s");
            }
            Stop("memoQ's " + what + " dialogue did not open. " + Undone());
        }

        private void Require(bool ok, string dialogue, string why)
        {
            Check();
            if (ok) return;
            _log("check failed in " + dialogue + ": " + why);
            if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
            if (_ui.ModalDialogue() != dialogue)
                throw new CancelledInMemoQ("memoQ's dialogue was closed before Supervertaler pressed OK, so the send "
                                           + "stopped. " + Undone());
            Stop(why + " The dialogue is left open for you. " + Undone());
        }

        private void StopForeign(string id, string when)
        {
            Stop("memoQ opened another window " + when + " (" + Title(id) + "). It is left open for you. " + Undone());
        }

        private string Title(string id = null)
        {
            string title = null;
            try { title = _ui.ModalDialogueTitle(); } catch (Exception) { }
            return string.IsNullOrEmpty(title) ? (string.IsNullOrEmpty(id) ? "a dialogue" : id) : "\"" + title + "\"";
        }

        internal const string NoTmsNow =
            "memoQ's Pre-translate now has no TMs or LiveDocs corpora selected for this project; select them "
            + "again in Pre-translate when you need them.";

        internal const string TmsMayHaveChanged =
            "memoQ's Pre-translate may now have a different choice of TMs and LiveDocs corpora for this project; "
            + "check it in Pre-translate.";

        /// <summary>What the send changed in memoQ, for a message that stops it.</summary>
        private string Undone()
        {
            var rows = _preTranslating ? "Every row's status was reset to Not started and Pre-translate was started; check the document in memoQ."
                : _reset ? "Every row's status was already reset to Not started; nothing was pre-translated. Every row in the "
                           + "active document keeps its text, but has the status Not started, so confirmed rows need confirming again."
                : _selectorConfirmed ? "No row was changed."
                : "Nothing was changed in memoQ.";
            return _resourcesDeselected ? rows + " " + NoTmsNow
                : _selectorConfirmed ? rows + " " + TmsMayHaveChanged
                : rows;
        }

        private void WaitUntil(Func<bool> done, TimeSpan limit, string why)
        {
            var deadline = _nowMs() + (long)limit.TotalMilliseconds;
            while (true)
            {
                Check();
                if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
                if (done()) return;
                if (_nowMs() > deadline) Stop(why);
                Sleep(250);
            }
        }

        private void Check() => _cancel.ThrowIfCancellationRequested();

        private void Sleep(int ms)
        {
            _sleepMs(ms);
            Check();
        }

        private void Stop(string why) => throw new StopException(why);

        private Result Finish(Outcome outcome, string message, string details = null)
        {
            _log("finished: " + outcome + " - " + message + (details == null ? "" : " | memoQ reported: " + details));
            return new Result { Outcome = outcome, Message = message, Details = details, StatusesReset = _reset };
        }

        private sealed class StopException : Exception
        {
            public StopException(string message) : base(message) { }
        }

        private sealed class CancelledInMemoQ : Exception
        {
            public CancelledInMemoQ(string message) : base(message) { }
        }
    }
}
