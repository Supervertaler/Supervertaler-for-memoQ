using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Supervertaler.PromptEditor.Send
{
    /// <summary>
    /// Every step of a Send to memoQ, to editor.log
    /// (C:\Users\&lt;you&gt;\AppData\Local\Supervertaler.memoQ\editor.log), with
    /// milliseconds and the process, so a send that stops can be read back step
    /// by step. Under a test harness it writes to the harness's own folder.
    /// Never throws.
    /// </summary>
    internal static class SendLog
    {
        private static readonly object Gate = new object();

        internal static string Path
        {
            get
            {
                var test = Environment.GetEnvironmentVariable("SV_TEST_DATA");
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SUPERVERTALER_HARNESS")) && !string.IsNullOrEmpty(test))
                    return System.IO.Path.Combine(test, "editor.log");
                return System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Supervertaler.memoQ", "editor.log");
            }
        }

        internal static void Write(string line)
        {
            try
            {
                var text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  send to memoQ [" + Process.GetCurrentProcess().Id
                           + "/" + Thread.CurrentThread.ManagedThreadId + "]: " + line + Environment.NewLine;
                lock (Gate)
                {
                    var path = Path;
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    File.AppendAllText(path, text);
                }
            }
            catch (Exception) { }
        }
    }
}
