using System;
using System.Collections.Generic;
using System.Linq;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// The review grid's rows: every row of one document as the live link shows
    /// it, with what is staged for it and what that came to. Built for the
    /// companion's grid (GET /v1/grid), which only reads.
    /// </summary>
    internal static class GridRows
    {
        /// <summary>Marks where a row memoQ split at a line break is joined; the grid draws it as a return arrow.</summary>
        public const string BreakMarker = "<sv-break/>";

        internal sealed class Row
        {
            /// <summary>Stable while the document's rows stand: the grid keeps its selection and scroll place by it.</summary>
            public string Key;
            public string PartId;
            public int SourceStart, SourceLength;
            public string Source, InMemoQ, Staged;
            /// <summary>InMemoQ is the paragraph's whole target, shared with the rows after it (or blank for those).</summary>
            public bool InMemoQShared;
            public string State, Note;
            public bool Joined;
        }

        internal sealed class Result
        {
            public Guid DocumentGuid;
            public string DocumentName;
            public List<Row> Rows = new List<Row>();
            public string ActiveKey;
            public DateTime LastUpdateUtc;
        }

        // State names as the bridge sends them. The companion words them.
        public const string Nothing = "nothing", Waiting = "waiting", Landed = "landed",
            Changed = "changed", Tags = "tags", NotDelivered = "notdelivered";

        public const string NotAskedNote = "memoQ did not ask for this row during the last send. It may be locked.";

        /// <summary>
        /// Every row of <paramref name="document"/>. Linear in the rows: the
        /// walk is <see cref="StagingVerdict.Items"/>, and each row costs a
        /// staging lookup and a word comparison.
        /// </summary>
        public static Result Build(PreviewStore.Part document, IList<PreviewStore.Part> open, SendInProgress.LastSend send,
            PreviewStore.Active active)
        {
            var result = new Result { DocumentGuid = document.DocumentGuid, DocumentName = document.DocumentName };
            var items = StagingVerdict.Items(document, open, out result.LastUpdateUtc);

            // A send counts only for the document it sent, and only once it has ended.
            var sendHere = send != null && send.Document == document.DocumentGuid && send.EndBatch != long.MaxValue ? send : null;

            var keys = new HashSet<string>(StringComparer.Ordinal);
            string sharedPart = null;
            foreach (var item in items)
            {
                var row = new Row
                {
                    PartId = item.PartId, SourceStart = item.SourceStart, SourceLength = item.SourceLength,
                    Source = item.Source(BreakMarker), Joined = item.Joined
                };
                row.Key = UniqueKey(keys, item.PartId + ":" + (item.Joined ? "j" : "") + (item.SourceLength == 0 && item.Sentence == 0 ? "w" : item.Sentence.ToString()));

                Judge(item, row, sendHere);

                // What memoQ has. A paragraph's target is not cut by row: one that
                // holds several rows is shown once, on its first row that needs it.
                if (row.State == Landed && item.TargetShared)
                {
                    row.InMemoQ = row.Staged;
                    sharedPart = null; // the next row that needs the paragraph's text shows it again
                }
                else if (item.TargetShared && !item.TargetEmpty)
                {
                    row.InMemoQShared = true;
                    row.InMemoQ = sharedPart == item.PartId ? "" : string.Join(BreakMarker, item.TargetParts);
                    sharedPart = item.PartId;
                }
                else row.InMemoQ = string.Join(BreakMarker, item.TargetParts);

                result.Rows.Add(row);
            }

            result.ActiveKey = ActiveKey(items, result.Rows, active);
            return result;
        }

        private static void Judge(StagingVerdict.Item item, Row row, SendInProgress.LastSend send)
        {
            if (item.Variants.Count == 0) { row.State = Nothing; row.Staged = ""; return; }

            StagedTranslations.Entry landed = null;
            foreach (var v in item.Variants)
                if (StagingVerdict.LandsOne(item, v)) { landed = v; break; }
            var shown = landed ?? item.Variants[item.Variants.Count - 1];
            row.Staged = shown.Target ?? "";
            if (landed != null) { row.State = Landed; return; }

            var captured = item.Row;

            // The tag outcome speaks for the translation it was recorded for, not a later one.
            if (captured?.TagNote != null && item.Variants.Any(v => v.Target == captured.StagedTarget))
            {
                row.State = Tags;
                row.Note = captured.TagNote;
                return;
            }

            // Not asked during the last send, and staged before it: true until the
            // row is staged again, lands, or another document is sent.
            if (send != null && shown.Order <= send.StagedOrder
                && (captured == null || captured.LastAskedBatch <= send.StartBatch))
            {
                row.State = NotDelivered;
                row.Note = NotAskedNote;
                return;
            }

            // memoQ was given this translation, and the row now holds other text.
            if (captured?.Delivered != null && !item.TargetEmpty)
            {
                var delivered = LiveRows.Words(captured.Delivered);
                if (item.Variants.Any(v => LiveRows.Words(v.Target) == delivered)) { row.State = Changed; return; }
            }

            row.State = Waiting;
        }

        private static string ActiveKey(List<StagingVerdict.Item> items, List<Row> rows, PreviewStore.Active active)
        {
            if (active?.PartId == null) return null;
            string fallback = null;
            for (var i = 0; i < items.Count; i++)
            {
                foreach (var span in items[i].Spans)
                {
                    if (span.Key != active.PartId) continue;
                    if (fallback == null) fallback = rows[i].Key;
                    var start = span.Value[0];
                    var length = span.Value[1];
                    if (active.SourceStart >= start && active.SourceStart < start + Math.Max(1, length)) return rows[i].Key;
                }
            }
            return fallback;
        }

        private static string UniqueKey(HashSet<string> keys, string key)
        {
            var k = key;
            for (var n = 2; !keys.Add(k); n++) k = key + "#" + n;
            return k;
        }
    }
}
