using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;

namespace Supervertaler.PromptEditor.Send
{
    /// <summary>
    /// After a Send to memoQ has finished: which staged translations are in
    /// memoQ now, read from the live link through the plugin
    /// (<c>GET /v1/send/verify</c>, StagingVerdict.ForSend), and why each
    /// other one is not.
    ///
    /// <para>The live link brings memoQ's writes a moment after they happen, so
    /// the check is repeated until everything has landed, or until the live
    /// link has brought nothing for <see cref="QuietNeeded"/> and two looks
    /// agree, and never for longer than <see cref="Longest"/>. Each look is
    /// logged with its timing, which is how the lag is measured.</para>
    /// </summary>
    public static class SendVerification
    {
        [DataContract]
        public sealed class Answer
        {
            [DataMember(Name = "connected")] public bool Connected { get; set; }
            [DataMember(Name = "problem")] public string Problem { get; set; }
            [DataMember(Name = "document")] public string Document { get; set; }
            [DataMember(Name = "staged")] public int Staged { get; set; }
            [DataMember(Name = "landed")] public int Landed { get; set; }
            [DataMember(Name = "truncated")] public bool Truncated { get; set; }
            [DataMember(Name = "quietMs")] public long QuietMs { get; set; }
            [DataMember(Name = "ms")] public long Ms { get; set; }
            [DataMember(Name = "rows")] public Row[] Rows { get; set; }
        }

        [DataContract]
        public sealed class Row
        {
            [DataMember(Name = "partId")] public string PartId { get; set; }
            [DataMember(Name = "sentence")] public int? Sentence { get; set; }
            [DataMember(Name = "source")] public string Source { get; set; }
            [DataMember(Name = "reason")] public string Reason { get; set; }
            [DataMember(Name = "explanation")] public string Explanation { get; set; }
        }

        public sealed class Report
        {
            /// <summary>Whether memoQ's rows could be read at all.</summary>
            public bool Checked;
            public int Staged, Landed;

            /// <summary>For the message: one sentence, and up to <see cref="ListedInMessage"/> rows.</summary>
            public string Summary;

            /// <summary>Every row that did not land, for a report window; null when all landed.</summary>
            public string Details;

            /// <summary>"1 of 4 staged translations did not land:"; null when all landed.</summary>
            public string NotLandedHead;
        }

        /// <summary>
        /// The message at the end of a send. When rows did not land, a message
        /// that begins <paramref name="doneText"/> ("the staged translations are
        /// in the document") must not say so: it then begins "Sent to memoQ.
        /// Pre-translate finished, but 1 of 4 staged translations did not
        /// land:", the list follows, and the rest of the send's message after
        /// it. Otherwise the check's sentence is added after the message.
        /// </summary>
        public static string Compose(string sendMessage, string doneText, Report check)
        {
            sendMessage = sendMessage ?? "";
            if (check == null) return sendMessage;
            if (check.NotLandedHead == null || string.IsNullOrEmpty(doneText) || !sendMessage.StartsWith(doneText, StringComparison.Ordinal))
                return sendMessage + "\n\n" + check.Summary;

            var rest = sendMessage.Substring(doneText.Length).Trim();
            var list = check.Summary.Substring(check.NotLandedHead.Length);
            return "Sent to memoQ. Pre-translate finished, but " + check.NotLandedHead + list
                   + (rest.Length > 0 ? "\n\n" + rest : "");
        }

        public static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);
        public const int QuietNeeded = 3000, LookEveryMs = 500, ListedInMessage = 8;

        /// <summary>
        /// Reads until memoQ's writes have arrived (see the class), then words
        /// the result. <paramref name="read"/> calls the plugin; it may throw.
        /// </summary>
        public static Report Run(Func<Answer> read, Action<string> log, Action<int> sleep, Func<long> nowMs)
        {
            var start = nowMs();
            Answer last = null;
            while (true)
            {
                Answer a;
                try { a = read(); }
                catch (Exception ex)
                {
                    log("check of what landed: the plugin did not answer: " + ex.Message);
                    return NotChecked("memoQ's plugin did not answer (" + ex.Message + ")");
                }
                if (a == null) return NotChecked("memoQ's plugin gave no answer");
                if (a.Problem != null)
                {
                    log("check of what landed: not possible: " + a.Problem);
                    return NotChecked(a.Problem);
                }

                var waited = nowMs() - start;
                log("check of what landed after " + waited + " ms: " + a.Landed + " of " + a.Staged + " in memoQ, live link quiet for "
                    + a.QuietMs + " ms, checked in " + a.Ms + " ms");
                if (a.Landed >= a.Staged) return Word(a);
                var settled = last != null && last.Landed == a.Landed && a.QuietMs >= QuietNeeded;
                if (settled) return Word(a);
                if (waited >= (long)Longest.TotalMilliseconds)
                {
                    log("check of what landed: stopped waiting after " + waited + " ms");
                    return Word(a);
                }
                last = a;
                sleep(LookEveryMs);
            }
        }

        private static Report NotChecked(string why) => new Report
        {
            Summary = "Supervertaler could not check which translations landed: " + why + "."
        };

        /// <summary>The result in words: British English, no em dashes.</summary>
        public static Report Word(Answer a)
        {
            var r = new Report { Checked = true, Staged = a.Staged, Landed = a.Landed };
            if (a.Staged == 0)
            {
                r.Summary = "None of the staged translations is for a row of " + Name(a) + ", so there was nothing to check.";
                return r;
            }
            if (a.Landed >= a.Staged)
            {
                r.Summary = a.Staged == 1
                    ? "The staged translation is in memoQ."
                    : "All " + a.Staged + " staged translations are in memoQ.";
                return r;
            }

            var missing = a.Staged - a.Landed;
            var rows = a.Rows ?? new Row[0];
            var head = missing + " of " + a.Staged + " staged translations did not land:";
            r.NotLandedHead = head;
            var sb = new StringBuilder(head);
            foreach (var row in rows.Take(ListedInMessage)) sb.Append("\n").Append(Line(row));
            if (missing > Math.Min(rows.Length, ListedInMessage))
                sb.Append("\n").Append("...and ").Append(missing - Math.Min(rows.Length, ListedInMessage)).Append(" more.");
            r.Summary = sb.ToString();

            var details = new StringBuilder(head);
            foreach (var row in rows) details.Append("\n\n").Append(Line(row));
            if (a.Truncated || rows.Length < missing)
                details.Append("\n\n").Append("Only the first ").Append(rows.Length).Append(" are listed.");
            r.Details = details.ToString();
            return r;
        }

        private static string Name(Answer a) => string.IsNullOrEmpty(a.Document) ? "the document" : "\"" + a.Document + "\"";

        // By its opening words, not a number: the live link cannot number memoQ's rows reliably.
        private static string Line(Row row) =>
            "• \"" + row.Source + "\": " + row.Explanation;
    }
}
