using System;
using System.Diagnostics;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// Whether a "Send to memoQ" is running: the companion window's
    /// whole-document reset and Pre-translate (docs/design/memoq-review-grid.md,
    /// build step 1). While one is, bridge mode gives a row with nothing staged
    /// no result at all instead of the "No staged translation" error, so memoQ's
    /// Progress window ends without warnings and closes by itself. Most rows of
    /// a whole-document send have nothing staged on purpose; the send checks
    /// afterwards which rows landed.
    ///
    /// <para>The companion window opens the window over the bridge
    /// (<c>POST /v1/send/begin</c>) and closes it (<c>POST /v1/send/end</c>).
    /// It is a window in time, not a switch: it lapses by itself, so a send
    /// that is cancelled, times out or whose companion crashes never leaves an
    /// ordinary Pre-translate silently without its error for longer than the
    /// window it asked for. memoQ closing ends it with the process; nothing is
    /// written to disk.</para>
    ///
    /// <para>One send at a time, matching memoQ, whose Pre-translate is modal.
    /// A new begin replaces the current window, and an end closes only the
    /// window it names, so a late end from an earlier send cannot close a newer
    /// one.</para>
    /// </summary>
    internal static class SendInProgress
    {
        /// <summary>The longest window a send may ask for.</summary>
        internal static readonly TimeSpan Longest = TimeSpan.FromMinutes(30);

        private static readonly object Gate = new object();
        private static string _token;
        private static long _until; // Stopwatch timestamp; immune to clock changes

        // The latest send, kept after it ends, for the check of what landed:
        // its token, the last request before it and the document it was for.
        private static string _lastToken;
        private static long _startBatch;
        private static Guid? _document;
        private static long _endBatch = long.MaxValue, _stagedOrder;

        /// <summary>
        /// Opens a window of <paramref name="length"/> (cut to between one second
        /// and <see cref="Longest"/>) and returns its token, which
        /// <see cref="End"/> needs.
        /// </summary>
        public static string Begin(TimeSpan length)
        {
            if (length < TimeSpan.FromSeconds(1)) length = TimeSpan.FromSeconds(1);
            if (length > Longest) length = Longest;

            var token = Guid.NewGuid().ToString("N");
            var batch = CaptureStore.CurrentBatch;
            var document = PreviewStore.ActiveDocument();
            var order = StagedTranslations.LatestOrder;
            lock (Gate)
            {
                _token = token;
                _lastToken = token;
                _startBatch = batch;
                _document = document;
                _endBatch = long.MaxValue;
                _stagedOrder = order;
                _until = Stopwatch.GetTimestamp() + (long)(length.TotalSeconds * Stopwatch.Frequency);
            }
            PluginLog.Write($"send to memoQ: started, unstaged rows get no result for at most {length.TotalSeconds:0} s");
            return token;
        }

        /// <summary>
        /// Closes the window <paramref name="token"/> opened. False when that
        /// window is no longer the current one (it lapsed, or a newer send
        /// replaced it); then nothing changes.
        /// </summary>
        public static bool End(string token)
        {
            lock (Gate)
            {
                if (string.IsNullOrEmpty(token) || !string.Equals(token, _token, StringComparison.Ordinal)) return false;
                _token = null;
                _endBatch = CaptureStore.CurrentBatch;
            }
            PluginLog.Write("send to memoQ: ended");
            return true;
        }

        /// <summary>
        /// The send <paramref name="token"/> began, if it is the latest one: the
        /// last request recorded before it (memoQ asked about a row during the
        /// send when the row's last request is later) and the document the
        /// cursor was in, which memoQ pre-translated (null when the live link
        /// had none). It stays known after the send ends.
        /// </summary>
        public static bool TryGetLast(string token, out long startBatch, out Guid? document)
        {
            lock (Gate)
            {
                startBatch = _startBatch;
                document = _document;
                return !string.IsNullOrEmpty(token) && string.Equals(token, _lastToken, StringComparison.Ordinal);
            }
        }

        /// <summary>The latest send, kept after it ends, for the review grid.</summary>
        internal sealed class LastSend
        {
            public string Token;
            public Guid? Document;

            /// <summary>memoQ's requests during the send: after StartBatch, up to EndBatch (no end while it runs, or when it lapsed).</summary>
            public long StartBatch, EndBatch;

            /// <summary>The newest staging order when it began: an entry with a higher one was staged since.</summary>
            public long StagedOrder;
        }

        /// <summary>The latest send, or null when there has been none since memoQ started.</summary>
        public static LastSend Last()
        {
            lock (Gate)
                return _lastToken == null ? null : new LastSend
                {
                    Token = _lastToken, Document = _document, StartBatch = _startBatch, EndBatch = _endBatch, StagedOrder = _stagedOrder
                };
        }

        /// <summary>Whether a send's window is open now.</summary>
        public static bool Active
        {
            get
            {
                lock (Gate)
                {
                    if (_token == null) return false;
                    if (Stopwatch.GetTimestamp() < _until) return true;
                    _token = null; // lapsed: said once, then forgotten
                }
                PluginLog.Write("send to memoQ: the window lapsed without an end; unstaged rows report the error again");
                return false;
            }
        }
    }
}
