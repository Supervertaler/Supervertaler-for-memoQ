using System;
using System.Diagnostics;
using System.Windows.Forms;

namespace Supervertaler.PromptEditor
{
    internal static class Program
    {
        /// <summary>
        /// Optional argument: the relative path of a prompt to open on startup,
        /// so a host can launch straight into the prompt the user had selected.
        /// </summary>
        /// <summary>
        /// %LocalAppData%\Supervertaler.memoQ\editor.log. Never throws: a log that
        /// can stop the editor is worse than no log.
        /// </summary>
        private static void EditorLog(string line)
        {
            try
            {
                var dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Supervertaler.memoQ");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "editor.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine);
            }
            catch { }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            // Send to memoQ's helper (Send\UiaMemoQWindows.PressMain): presses one
            // button in memoQ and nothing else - no window, no settings, no mutex.
            if (args != null && args.Length > 0 && args[0] == Send.UiaMemoQWindows.PressArgument)
            {
                Environment.Exit(Send.UiaMemoQWindows.PressMain(args));
                return;
            }

            // Before anything else: this editor borrows System.Data.SQLite
            // from memoQ, which lives one directory up from our own and is
            // therefore not on any probing path of ours.
            MemoQAssemblies.Resolve();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // --chat (the Start menu's "Supervertaler Chat", later a shortcut in
            // memoQ): the editor, on its chat (docs/design/memoq-chat-window.md).
            var openChat = args != null && args.Length > 0 && string.Equals(args[0], "--chat", StringComparison.OrdinalIgnoreCase);
            var openAt = !openChat && args != null && args.Length > 0 ? args[0] : null;

            // A single instance keeps two windows from writing the same file.
            // The library is a folder of files with no locking of its own, so
            // two editors open on it is a lost-edit waiting to happen.
            bool createdNew;
            using (var only = new System.Threading.Mutex(true, "Supervertaler.PromptEditor.Single", out createdNew))
            {
                if (!createdNew)
                {
                    // Asked for the chat: bring the open editor forward on it.
                    if (openChat && EditorWindow.ShowChat()) return;

                    MessageBox.Show(
                        "The Supervertaler prompt editor is already open.",
                        "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                // Inside the single-instance check, so a second editor that is
                // about to exit does not start an online licence check first.
                //
                // With a log, not null. The licence code reports the one thing
                // that tells us a save failed or fell back to the slower method,
                // and with no hook that message went nowhere: a failure in the
                // editor was silent while the same failure in memoQ was logged.
                // Its own file beside plugin.log rather than plugin.log itself,
                // so two processes are never appending to one file. The lines are
                // rare - failures and the once-per-process fallback - so it needs
                // no rotation.
                Supervertaler.MemoQ.Core.Licence.Start(EditorLog);

                // The same for the key files: an entry Windows will not unlock, a
                // damaged file set aside, a locked write that failed. Never a key.
                Supervertaler.Core.ApiKeyStore.Log = EditorLog;

                // The editor shows memoQ's own prompt library (prompt_library_memoQ),
                // as the plugin does. Not under a harness (see the plugin director).
                if (!Supervertaler.MemoQ.Core.SharedSettings.InHarness)
                    Supervertaler.Core.SupervertalerPaths.SetProduct("memoQ");

                // Before the window is built, so the library it shows already
                // has the built-in prompts in it (see DefaultPrompts).
                Supervertaler.MemoQ.Core.DefaultPrompts.Ensure(EditorLog);

                // And the shared memory bank, for the same reason: the list of
                // banks it shows should already have it (see BankFolder).
                Supervertaler.MemoQ.Core.BankFolder.EnsureShared(EditorLog);

                try
                {
                    Application.Run(new MainForm(openAt) { OpenChatOnStart = openChat });
                }
                catch (Exception ex)
                {
                    // Launched from a plugin's options dialog, so there is no
                    // console for a stack trace to fall out of.
                    MessageBox.Show(
                        "The prompt editor could not start.\r\n\r\n" + ex,
                        "Supervertaler", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Debug.WriteLine(ex);
                }
            }
        }
    }
}
