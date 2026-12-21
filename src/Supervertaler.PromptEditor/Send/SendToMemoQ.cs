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

        /// <summary>The ribbon tab shown now (its internal name, e.g. rpEdit), or null.</summary>
        string SelectedRibbonTab();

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

            string token = null;
            string tabBefore = null;
            try
            {
                token = _beginSend();
                _log("plugin's send window opened");
                tabBefore = _ui.SelectedRibbonTab();

                var details = ResetStatuses();
                if (details != null)
                    Stop("memoQ reported a problem while changing the statuses, so nothing was pre-translated: " + details);

                PreTranslate();
                _say("memoQ is pre-translating...");
                details = WaitForMemoQ(PreTranslateDialogue, PreTranslateWait,
                    "memoQ's Pre-translate did not finish within " + (int)PreTranslateWait.TotalMinutes
                    + " minutes. It may still be running; check memoQ.");

                return details == null
                    ? Finish(Outcome.Done, "Sent to memoQ. Pre-translate finished, and the staged translations are in the document.")
                    : Finish(Outcome.DoneWithWarnings, "Sent to memoQ, but memoQ reported warnings (shown below). "
                                                       + "Check the rows it names.", details);
            }
            finally
            {
                // Back to the tab the translator had, unless memoQ is showing
                // something the translator now has to deal with.
                try
                {
                    if (tabBefore != null && tabBefore != RibbonTab && _ui.IsRunning() && _ui.ModalDialogue() == null)
                        _ui.SelectRibbonTab(tabBefore);
                }
                catch (Exception) { /* cosmetic */ }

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
            _say("Resetting the status of every row in memoQ...");
            Open(StatusGroup, StatusButton, StatusDialogue, "Change segment status");

            Require(_ui.SelectOption(StatusDialogue, "rbActiveDoc"), StatusDialogue,
                "Supervertaler could not set the scope to Active document in Change segment status.");
            Require(_ui.SelectOption(StatusDialogue, "rbAllRows"), StatusDialogue,
                "Supervertaler could not choose \"All rows in scope\" in Change segment status.");
            Require(_ui.SelectOption(StatusDialogue, "rbNewNotStarted"), StatusDialogue,
                "Supervertaler could not choose the new status Not started in Change segment status.");

            Require(_ui.Press(StatusDialogue, "bOK"), StatusDialogue,
                "Supervertaler could not press OK in Change segment status.");
            _reset = true;
            _log("OK pressed in Change segment status: statuses are being reset");

            return WaitForMemoQ(StatusDialogue, StepWait,
                "memoQ did not finish changing the statuses. Nothing was pre-translated.");
        }

        // ---- step 2: Pre-translate the active document ----------------------

        private void PreTranslate()
        {
            _say("Starting Pre-translate in memoQ...");
            Open(TranslateGroup, null, PreTranslateDialogue, "Pre-translate");

            Require(_ui.SelectOption(PreTranslateDialogue, "rbActiveDoc"), PreTranslateDialogue,
                "Supervertaler could not set the scope to Active document in Pre-translate.");
            Require(_ui.IsOn(PreTranslateDialogue, "cbUseMT") == true, PreTranslateDialogue,
                "In Pre-translate, \"Use machine translation if there is no TM or corpus match\" is not ticked, "
                + "so nothing staged would arrive.");
            Require(_ui.IsOn(PreTranslateDialogue, "cbFragmentSearch") == false, PreTranslateDialogue,
                "In Pre-translate, \"Perform fragment assembling\" is ticked (or could not be read). It would fill "
                + "rows with pieces of TM text.");
            Require(SendChecks.NoTmsOrCorpora(_ui.ReadText(PreTranslateDialogue, "lbTMsAndCorporaCount")), PreTranslateDialogue,
                "In Pre-translate, TMs or LiveDocs corpora are selected (or the count could not be read). A TM match "
                + "would replace the text of every row. Click \"Select TMs and LiveDocs corpora...\", deselect them all, "
                + "and press OK yourself, or Cancel.");

            Require(_ui.Press(PreTranslateDialogue, "btnOk"), PreTranslateDialogue,
                "Supervertaler could not press OK in Pre-translate.");
            _preTranslating = true;
            _log("OK pressed in Pre-translate");
        }

        /// <summary>
        /// Until memoQ has finished what OK started: its main window enabled
        /// again. While it works, it may still show <paramref name="step"/>
        /// (closing) and its Progress window. A clean run closes the Progress
        /// window by itself ("Close on finish"); one with warnings leaves it open
        /// at 100%, and then memoQ's report is read and the window closed.
        /// Returns that report, or null for a clean run. Any other window stops
        /// the send and is left for the translator.
        /// </summary>
        private string WaitForMemoQ(string step, TimeSpan limit, string tooLong)
        {
            var deadline = _nowMs() + (long)limit.TotalMilliseconds;
            long fullSince = -1, unnamedSince = -1;

            while (true)
            {
                Check();
                if (!_ui.IsRunning()) Stop("memoQ closed during the send. " + Undone());
                var now = _ui.ModalDialogue();

                if (now == null) return null;

                if (now == ProgressWindow)
                {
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
                    // A window without a name, perhaps on its way to being one of
                    // the above, or one UI Automation got no answer about (20 s a
                    // question). A minute, then it is something for the translator.
                    if (unnamedSince < 0) unnamedSince = _nowMs();
                    else if (_nowMs() - unnamedSince > 60000) StopForeign(now, "while it worked");
                }
                else if (now != step)
                {
                    StopForeign(now, "while it worked");
                }

                if (_nowMs() > deadline) Stop(tooLong);
                Sleep(500);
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
                if (_ui.SelectedRibbonTab() != RibbonTab && !_ui.SelectRibbonTab(RibbonTab))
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
                    Stop("memoQ shows " + Title() + ", but did not answer when Supervertaler asked which window it is, "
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

        private string Undone() =>
            _preTranslating ? "Every row's status was reset to Not started and Pre-translate was started; check the document in memoQ."
            : _reset ? "Every row's status was already reset to Not started; nothing was pre-translated."
            : "Nothing was changed in memoQ.";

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
