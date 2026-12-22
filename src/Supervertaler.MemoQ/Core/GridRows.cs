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
            /// <summary>memoQ's own number, status and match rate, and whether it is locked. 0 when only paragraphs are known.</summary>
            public int Number, Status, MatchRate;
            public bool Locked;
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

        public const string LockedNote = "The row is locked in memoQ, so a send leaves it out.";

        /// <summary>
        /// memoQ's own rows, one for one, with what is staged for each. A captured
        /// row is found by the segment id memoQ sends with a request, which is the
        /// row's own; failing that by its words, when only one captured row has them.
        /// </summary>
        public static Result BuildExact(MemoQRows.Snapshot memoQ, PreviewStore.Part document, IList<PreviewStore.Part> open,
            SendInProgress.LastSend send)
        {
            var result = new Result { DocumentGuid = document.DocumentGuid, DocumentName = document.DocumentName, LastUpdateUtc = memoQ.ReadUtc };
            var sendHere = send != null && send.Document == document.DocumentGuid && send.EndBatch != long.MaxValue ? send : null;
            var pair = (document.SourceLangCode ?? "?") + "-" + (document.TargetLangCode ?? "?");

            var byId = new Dictionary<Guid, CaptureStore.Row>();
            var byWords = new Dictionary<string, CaptureStore.Row>(StringComparer.Ordinal);
            foreach (var c in LiveRows.RowsFor(document, open))
            {
                byId[c.Id] = c;
                var words = Squeezed(c.Source);
                byWords[words] = byWords.ContainsKey(words) ? null : c; // two rows alike: neither
            }

            var keys = new HashSet<string>(StringComparer.Ordinal);
            var place = new Places(PreviewStore.Rows(document.DocumentGuid));
            foreach (var r in memoQ.Rows)
            {
                if (!byId.TryGetValue(r.Id, out var captured)) byWords.TryGetValue(Squeezed(r.Source), out captured);
                var item = new StagingVerdict.Item
                {
                    Row = captured, Variants = StagedTranslations.VariantsOf(captured?.Source ?? r.Source, pair),
                    CompareTarget = Squeezed(r.Target), CompareWhole = true, Squeezed = true
                };
                var row = new Row
                {
                    Key = UniqueKey(keys, r.Id.ToString("N")), Number = r.Number, Status = r.Status, MatchRate = r.MatchRate, Locked = r.Locked,
                    // memoQ's text says where a tag is, not which; what was asked and delivered does.
                    Source = captured != null && Squeezed(captured.Source) == Squeezed(r.Source) ? captured.Source : r.Source,
                    InMemoQ = captured?.Delivered != null && Squeezed(captured.Delivered) == item.CompareTarget ? captured.Delivered : r.Target
                };
                place.Next(r.Source, out row.PartId, out row.SourceStart, out row.SourceLength);
                Judge(item, row, sendHere);
                if (r.Locked && (row.State == Waiting || row.State == NotDelivered)) row.Note = LockedNote;
                if (r.Id == memoQ.ActiveId) result.ActiveKey = row.Key;
                result.Rows.Add(row);
            }
            return result;
        }

        private static string Squeezed(string text) => LiveRows.Words(text).Replace(" ", "");

        /// <summary>
        /// Where each row stands in the live view's paragraphs, for go to: both
        /// have the document's text in order, so one walk places them. A row that
        /// does not follow on is looked for at the start of the next few
        /// paragraphs, else left without a place.
        /// </summary>
        private sealed class Places
        {
            private const int LookAhead = 50;
            private readonly IList<PreviewStore.Part> _parts;
            // Each paragraph is squeezed once, however often a row looks ahead over it.
            private readonly string[] _texts;
            private readonly int[][] _maps;
            private int _part = -1, _at;
            private string _text = "";
            private int[] _map = new int[0];

            public Places(IList<PreviewStore.Part> parts)
            {
                _parts = parts; _texts = new string[parts.Count]; _maps = new int[parts.Count][];
                Open(0);
            }

            private void Open(int part)
            {
                _part = part; _at = 0; _text = "";
                if (part >= _parts.Count) return;
                if (_texts[part] == null) _texts[part] = Squeeze(_parts[part].Source, out _maps[part]);
                _text = _texts[part]; _map = _maps[part];
            }

            private static string Squeeze(string raw, out int[] map)
            {
                var words = LiveRows.WordsWithMap(raw, out var all);
                var sb = new System.Text.StringBuilder(words.Length);
                var kept = new List<int>(words.Length);
                for (var i = 0; i < words.Length; i++)
                    if (words[i] != ' ') { sb.Append(words[i]); kept.Add(all[i]); }
                map = kept.ToArray();
                return sb.ToString();
            }

            public void Next(string source, out string partId, out int start, out int length)
            {
                partId = null; start = 0; length = 0;
                var row = Squeeze(source, out _);
                if (row.Length == 0) return;
                if (Take(row, ref partId, ref start, ref length)) return;

                var part = _part; var at = _at;
                for (var ahead = part + 1; ahead < _parts.Count && ahead <= part + LookAhead; ahead++)
                {
                    Open(ahead);
                    if (Take(row, ref partId, ref start, ref length)) return;
                }
                Open(part); _at = at;
            }

            private bool Take(string row, ref string partId, ref int start, ref int length)
            {
                var fromPart = _part; var fromAt = _at;
                while (_at >= _text.Length && _part < _parts.Count) Open(_part + 1);
                if (_part >= _parts.Count) { Open(fromPart); _at = fromAt; return false; }

                var id = _parts[_part].PartId; var first = _map[_at]; var last = first; var inFirst = true;
                for (var i = 0; i < row.Length; i++, _at++)
                {
                    while (_at >= _text.Length && _part < _parts.Count) { Open(_part + 1); inFirst = false; }
                    if (_part >= _parts.Count || (_text[_at] != row[i] && _text[_at] != LiveRows.Garble)) { Open(fromPart); _at = fromAt; return false; }
                    if (inFirst) last = _map[_at];
                }
                partId = id; start = first; length = last - first + 1;
                return true;
            }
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
