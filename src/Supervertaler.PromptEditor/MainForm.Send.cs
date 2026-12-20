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
                    + "Supervertaler will now reset the status of EVERY row in the document open in memoQ to "
                    + "Not started, then run memoQ's Pre-translate, pressing OK in both dialogues itself.\n\n"
                    + "• Rows keep their text, but confirmed rows will need confirming again.\n"
                    + "• Rows with a staged translation get it; every other row is left as it is.\n"
                    + "• memoQ comes to the front. Please do not click in memoQ until this window says it has finished.\n\n"
                    + "Send now?",
                    caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (go != DialogResult.Yes) return;

                _sending = new CancellationTokenSource();
                _sendItem.Enabled = false;
                SendToMemoQ.Result result;
                try
                {
                    var token = _sending.Token;
                    Action<string> say = line =>
                    {
                        // Never let a closing window break the send itself.
                        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => _status.Text = line)); }
                        catch (InvalidOperationException) { }
                    };
                    var send = new SendToMemoQ(new UiaMemoQWindows(),
                        () => bridge.BeginSend(SendToMemoQ.SendSeconds),
                        t => bridge.EndSend(t),
                        say);
                    result = await Task.Factory.StartNew(() => send.Run(token), token,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                catch (Exception ex)
                {
                    // Run turns every expected failure into a Result; this is the unexpected.
                    result = new SendToMemoQ.Result
                    {
                        Outcome = SendToMemoQ.Outcome.Stopped,
                        Message = "Send to memoQ stopped with an error: " + ex.Message + " Check memoQ before carrying on.",
                    };
                }
                finally
                {
                    _sending.Dispose();
                    _sending = null;
                    if (!IsDisposed) _sendItem.Enabled = true;
                }

                if (IsDisposed) return;
                _status.Text = result.Message;
                var text = result.Message;
                if (!string.IsNullOrEmpty(result.Details))
                    text += "\n\nmemoQ reported:\n" + (result.Details.Length > 3000 ? result.Details.Substring(0, 3000) + " …" : result.Details);
                MessageBox.Show(this, text, caption, MessageBoxButtons.OK,
                    result.Outcome == SendToMemoQ.Outcome.Done ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }
    }
}
