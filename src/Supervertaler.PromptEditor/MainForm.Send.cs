using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Supervertaler.MemoQ.Core;
using Supervertaler.PromptEditor.Send;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// memoQ > Send staged translations to memoQ (docs/design/memoq-review-grid.md,
    /// step 2): checks, one warning, then <see cref="SendToMemoQ"/> on a thread of
    /// its own while this window says what it is doing.
    /// </summary>
    internal sealed partial class MainForm
    {
        private ToolStripMenuItem _sendItem;

        /// <summary>The send under way, or null. Only the UI thread sets it.</summary>
        private CancellationTokenSource _sending;

        private async Task SendToMemoQAsync()
        {
            const string caption = "Send to memoQ";
            if (_sending != null) return;

            var bridge = MemoQBridgeClient.TryConnect(out var reason);
            if (bridge == null)
            {
                MessageBox.Show(this, reason, caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (bridge)
            {
                int staged;
                try
                {
                    staged = (await bridge.GetProjectAsync())?.StagedTranslations ?? 0;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "memoQ's plugin did not answer: " + ex.Message, caption,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var folder = SendChecks.MemoQSettingsFolder;
                var problems = SendChecks.Problems(new SendChecks.Facts
                {
                    PreferencesXml = SendChecks.ReadOrNull(Path.Combine(folder, "Preferences.xml")),
                    ProjectPreferencesXml = SendChecks.ReadOrNull(Path.Combine(folder, "Preferences-project.xml")),
                    ProjectGuid = SharedSettings.MemoryBankProject,
                    ProjectIsCurrent = MemoQSession.Freshness() == ProjectFreshness.Current,
                    BridgeMode = SharedSettings.BridgeMode,
                    Staged = staged,
                });
                if (problems.Count > 0)
                {
                    MessageBox.Show(this,
                        "Nothing was sent, and nothing in memoQ was changed:\n\n" + string.Join("\n\n", problems.Select(p => "• " + p)),
                        caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                var go = MessageBox.Show(this,
                    staged + (staged == 1 ? " translation is" : " translations are") + " staged.\n\n"
                    + "Supervertaler will first check memoQ's Pre-translate settings, then reset the status of "
                    + "EVERY row in the document open in memoQ to Not started, then run memoQ's Pre-translate, "
                    + "pressing OK in both dialogues itself. If Pre-translate cannot be set up as needed, it stops "
                    + "before any status is changed.\n\n"
                    + "• If any TMs or LiveDocs corpora are selected in Pre-translate, they are deselected, and "
                    + "memoQ keeps that for this project: select them again in Pre-translate when you need them.\n"
                    + "• Rows keep their text, but confirmed rows will need confirming again.\n"
                    + "• Rows with a staged translation get it; every other row is left as it is.\n"
                    + "• memoQ comes to the front. Please do not click in memoQ while the notice in the corner of the screen is shown.\n\n"
                    + "Send now?",
                    caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (go != DialogResult.Yes) return;
                SendLog.Write("---- send started: " + staged + " staged; log " + SendLog.Path);

                _sending = new CancellationTokenSource();
                _sendItem.Enabled = false;
                SendToMemoQ.Result result;
                string sendToken = null;
                var notice = new SendStatusWindow();
                try
                {
                    notice.ShowNearMemoQ();
                    var token = _sending.Token;
                    Action<string> say = line =>
                    {
                        // Never let a closing window break the send itself.
                        try
                        {
                            if (IsHandleCreated && !IsDisposed)
                                BeginInvoke(new Action(() =>
                                {
                                    _status.Text = line;
                                    if (!notice.IsDisposed) notice.SetStep(line);
                                }));
                        }
                        catch (InvalidOperationException) { }
                    };
                    result = await Task.Factory.StartNew(() =>
                    {
                        // Disposed on the send's own thread: it ends a helper still holding a press.
                        using (var windows = new UiaMemoQWindows())
                            return new SendToMemoQ(windows,
                                () => sendToken = bridge.BeginSend(SendToMemoQ.SendSeconds),
                                t => bridge.EndSend(t),
                                say, log: SendLog.Write).Run(token);
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                catch (Exception ex)
                {
                    SendLog.Write("unexpected error: " + ex);
                    // Run turns every expected failure into a Result; this is the unexpected.
                    result = new SendToMemoQ.Result
                    {
                        Outcome = SendToMemoQ.Outcome.Stopped,
                        Message = "Send to memoQ stopped with an error: " + ex.Message + " Check memoQ before carrying on.",
                    };
                }
                finally
                {
                    notice.Dispose();
                    _sending.Dispose();
                    _sending = null;
                    if (!IsDisposed) _sendItem.Enabled = true;
                }

                if (IsDisposed) return;

                // Which translations landed, once memoQ's writes have reached
                // the live link (up to 30 s; the notice is gone by now).
                SendVerification.Report check = null;
                if (result.Outcome == SendToMemoQ.Outcome.Done && sendToken != null)
                {
                    _status.Text = "Checking which translations landed in memoQ...";
                    var token = sendToken;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    check = await Task.Run(() => SendVerification.Run(() => bridge.VerifySend(token), SendLog.Write,
                        ms => Thread.Sleep(ms), () => clock.ElapsedMilliseconds));
                    if (IsDisposed) return;
                }

                var text = SendVerification.Compose(result.Message, SendToMemoQ.DoneText, check);
                _status.Text = text.Split('\n')[0];
                if (!string.IsNullOrEmpty(result.Details))
                    text += "\n\nmemoQ reported:\n" + (result.Details.Length > 3000 ? result.Details.Substring(0, 3000) + " …" : result.Details);
                // memoQ is in front by now (the ribbon press brings it there), and
                // a message behind it is a message nobody reads. A topmost owner
                // puts the box above memoQ even when Windows will not hand this
                // window the focus.
                var wasTopMost = TopMost;
                try
                {
                    TopMost = true;
                    Activate();
                    var allIn = check == null || (check.Checked && check.Landed >= check.Staged);
                    MessageBox.Show(this, text, caption, MessageBoxButtons.OK,
                        result.Outcome == SendToMemoQ.Outcome.Done && allIn ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    if (check?.Details != null && check.Staged - check.Landed > SendVerification.ListedInMessage)
                        using (var report = new ReportDialog("Send to memoQ: translations that did not land", check.Details,
                                   "https://docs.supervertaler.com/memoq/mcp-server/"))
                            report.ShowDialog(this);
                }
                finally { TopMost = wasTopMost; }

                // memoQ back in front once the message is answered. Whether this
                // window may take the front while memoQ has it depends on Windows'
                // timing rules, so after the check's wait it began to (live run,
                // 21 December) and stayed in front; straight after the user's OK
                // it is this window's to hand on, which works every time.
                if (result.Outcome == SendToMemoQ.Outcome.Done || result.Outcome == SendToMemoQ.Outcome.DoneWithWarnings)
                    SendLog.Write(UiaMemoQWindows.BringMemoQForward() ? "memoQ brought to the front" : "memoQ could not be brought to the front");
            }
        }
    }
}
