using System;
using System.Collections.Generic;
using System.Linq;
using MemoQ.MTInterfaces;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// Everything the plugin has seen of each document: source segments in the
    /// order memoQ first showed them, plus the latest project metadata.
    ///
    /// memoQ gives an MT plugin no way to ask for a document — it only ever
    /// pushes segments at us one lookup at a time. So the plugin writes down what
    /// passes through its hands, and after one Pre-translate pass that adds up to
    /// the entire document. The MCP bridge reads this store to answer
    /// "what is this project?", and AutoPrompt will read it later for the same
    /// reason: it is the only full-document view this side of the SDK.
    ///
    /// Keyed the same way as <see cref="DocumentMemory"/> (document GUID +
    /// language pair) so the two stores describe the same unit of work.
    /// </summary>
    internal static class CaptureStore
    {
        internal sealed class DocumentCapture
        {
            public string Key;
            public Guid DocumentId;
            public string SourceLangCode;
            public string TargetLangCode;
            public string Client;
            public string Domain;
            public string Subject;
            public string ProjectGuid;
            public DateTime LastSeenUtc;

            /// <summary>
            /// True when the segments arrived through terminology lookups rather
            /// than translation requests. That channel carries no document
            /// identity, so these buckets are per language pair and hold only
            /// the rows the cursor has visited.
            /// </summary>
            public bool ViaTerminology;

            /// <summary>Tagged source texts, in first-seen order.</summary>
            public List<string> Sources = new List<string>();

            /// <summary>Same strings, for O(1) dedup of memoQ's repeat lookups.</summary>
            public HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal);

            /// <summary>
            /// memoQ's state for each row it asked about: not started,
            /// pre-translated, partially edited, confirmed, proofread, machine
            /// translated, rejected.
            ///
            /// <para>Keyed by the source text rather than held in a list beside
            /// <see cref="Sources"/>, deliberately. A parallel list has to stay
            /// aligned through every add, cap and copy, and the one that drifts
            /// reports the wrong status for every row after it - which reads as
            /// data rather than as a bug. A lookup cannot drift.</para>
            ///
            /// <para>Two rows with identical source text share one entry, which is
            /// honest: a plugin is told nothing that distinguishes them.</para>
            ///
            /// <para>Why this is worth keeping at all: a translator cannot
            /// otherwise tell a row that arrived pre-filled from a row nobody has
            /// touched. On the first production job the pre-filled targets were
            /// badly wrong and 231 rows of 799 needed changing, and the client's
            /// standing instruction is to review every matched row - which was
            /// unanswerable, because the plugin could not say which they were.</para>
            /// </summary>
            public Dictionary<string, int> StatusBySource = new Dictionary<string, int>(StringComparer.Ordinal);

            /// <summary>
            /// Each grid row memoQ has asked about, by memoQ's own id for it.
            /// Not copied into snapshots; read with <see cref="RowsOf"/>.
            /// </summary>
            internal Dictionary<Guid, Row> Rows = new Dictionary<Guid, Row>();

            /// <summary>How many rows are held by id.</summary>
            public int RowCount;
        }

        /// <summary>
        /// One grid row, as memoQ asked about it.
        ///
        /// <para><see cref="DocumentCapture.Sources"/> is keyed by text, so two
        /// rows with the same words are one entry there, and "the tags of these
        /// words" was whichever row came first. memoQ sends an id with every row
        /// (<c>SegmentMetadata.SegmentID</c>), and a row kept under it has its
        /// own tags whatever its words are.</para>
        ///
        /// <para>A request's rows are a contiguous slice of the document, so the
        /// rows that arrived together are real neighbours: <see cref="Batch"/>
        /// and <see cref="IndexInBatch"/> are what lets a row whose words occur
        /// twice in the document be told from its double (see
        /// <see cref="LiveRows"/>).</para>
        /// </summary>
        internal sealed class Row
        {
            public Guid Id;

            /// <summary>The row's source as memoQ last sent it, tags included.</summary>
            public string Source;

            /// <summary>memoQ's state for the row, when it said.</summary>
            public int? Status;

            /// <summary>Order of first appearance, across the store.</summary>
            public long Seq;

            /// <summary>The largest request the row has arrived in, its place in it and that request's size.</summary>
            public long Batch;
            public int IndexInBatch, BatchSize;

            /// <summary>The last request the row arrived in, of any size: whether memoQ asked about it during a send (<see cref="CurrentBatch"/>).</summary>
            public long LastAskedBatch;

            /// <summary>The request <see cref="Delivered"/> answered: whether a send's Pre-translate put it in the row, or a grid lookup only offered it.</summary>
            public long DeliveredInBatch;

            /// <summary>What the plugin last handed memoQ for the row, as tagged text in the source's tag numbers; null when nothing.</summary>
            public string Delivered;

            /// <summary>Where that came from: the result's Info line.</summary>
            public string DeliveredFrom;

            /// <summary>What was done about a staged translation's tags for this row; null when nothing needed doing.</summary>
            public string TagNote;

            /// <summary>The staged translation that note is about, as it was staged.</summary>
            public string StagedTarget;

            internal Row Copy() => (Row)MemberwiseClone();
        }

        /// <summary>A row of one request, for <see cref="RecordRows"/>.</summary>
        internal struct RowSeen
        {
            public Guid Id;
            public string Source;
            public int? Status;
            public int Index;
        }

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, DocumentCapture> _docs =
            new Dictionary<string, DocumentCapture>(StringComparer.Ordinal);

        /// <summary>
        /// Caps chosen the same way as DocumentMemory's: big enough for any
        /// real document, small enough that a runaway session cannot grow
        /// without bound inside memoQ's process.
        /// </summary>
        private const int MaxSourcesPerDocument = 5000;
        private const int MaxDocuments = 50;

        /// <summary>Rows by id, per document: as many as the live view holds parts.</summary>
        private const int MaxRowsPerDocument = 50000;

        private static long _seq, _batch;

        /// <summary>
        /// Records the rows of one request under memoQ's ids for them. Rows
        /// without an id (a request with no metadata) are left out: there is
        /// nothing to tell them apart by. The document is the one
        /// <see cref="Record(EngineContext,string,int?)"/> files the same
        /// request under.
        /// </summary>
        public static void RecordRows(string key, string sourceLangCode, string targetLangCode, IList<RowSeen> rows)
        {
            if (string.IsNullOrEmpty(key) || rows == null || rows.Count == 0) return;

            lock (_lock)
            {
                DocumentCapture doc;
                if (!_docs.TryGetValue(key, out doc))
                {
                    if (_docs.Count >= MaxDocuments)
                    {
                        var oldest = _docs.Values.OrderBy(d => d.LastSeenUtc).First();
                        _docs.Remove(oldest.Key);
                    }

                    doc = new DocumentCapture { Key = key, SourceLangCode = sourceLangCode, TargetLangCode = targetLangCode };
                    _docs[key] = doc;
                }

                doc.LastSeenUtc = DateTime.UtcNow;
                var batch = ++_batch;
                _changes++;

                foreach (var seen in rows)
                {
                    if (seen.Id == Guid.Empty || string.IsNullOrWhiteSpace(seen.Source)) continue;

                    Row row;
                    if (!doc.Rows.TryGetValue(seen.Id, out row))
                    {
                        if (doc.Rows.Count >= MaxRowsPerDocument) continue;
                        row = new Row { Id = seen.Id, Seq = ++_seq };
                        doc.Rows[seen.Id] = row;
                        doc.RowCount = doc.Rows.Count;
                    }

                    // The source changed (the row was edited, split or joined):
                    // what was delivered for the old one says nothing about it.
                    if (row.Source != null && !string.Equals(row.Source, seen.Source, StringComparison.Ordinal))
                    {
                        row.Delivered = row.DeliveredFrom = row.TagNote = row.StagedTarget = null;
                        row.BatchSize = 0;
                    }

                    row.Source = seen.Source;
                    row.LastAskedBatch = batch;
                    if (seen.Status.HasValue) row.Status = seen.Status;

                    // The largest request wins: a click on a row is a request
                    // of one, and must not take away the neighbours a
                    // Pre-translate gave it.
                    if (rows.Count >= row.BatchSize)
                    {
                        row.Batch = batch;
                        row.IndexInBatch = seen.Index;
                        row.BatchSize = rows.Count;
                    }
                }
            }
        }

        private static long _changes;

        /// <summary>Goes up whenever a row is recorded, delivered or given a tag outcome: for "has anything changed".</summary>
        public static long Changes
        {
            get { lock (_lock) return _changes; }
        }

        /// <summary>The number of the latest request recorded; a later one asked after this moment.</summary>
        public static long CurrentBatch
        {
            get { lock (_lock) return _batch; }
        }

        /// <summary>Records what the plugin handed memoQ for a row. Nothing happens for a row not held.</summary>
        public static void NoteDelivery(string key, Guid rowId, string delivered, string from)
        {
            if (string.IsNullOrEmpty(key) || rowId == Guid.Empty) return;
            lock (_lock)
            {
                if (!_docs.TryGetValue(key, out var doc) || !doc.Rows.TryGetValue(rowId, out var row)) return;
                row.Delivered = delivered;
                row.DeliveredFrom = from;
                row.DeliveredInBatch = row.LastAskedBatch;
                _changes++;
            }
        }

        /// <summary>
        /// Records what was done about a staged translation's tags for a row -
        /// rebuilt, left out, or not delivered - with the translation as it was
        /// staged, so the rows to fix by hand can be listed. A null note clears it.
        /// </summary>
        public static void NoteTagOutcome(string key, Guid rowId, string note, string stagedTarget, bool withheld)
        {
            if (string.IsNullOrEmpty(key) || rowId == Guid.Empty) return;
            lock (_lock)
            {
                if (!_docs.TryGetValue(key, out var doc) || !doc.Rows.TryGetValue(rowId, out var row)) return;
                row.TagNote = note;
                row.StagedTarget = note == null ? null : stagedTarget;
                if (withheld) row.Delivered = row.DeliveredFrom = null;
                _changes++;
            }
        }

        /// <summary>A document's rows by id, in order of first appearance. Copies - safe to hand across threads.</summary>
        public static List<Row> RowsOf(string key)
        {
            lock (_lock)
            {
                return !string.IsNullOrEmpty(key) && _docs.TryGetValue(key, out var doc)
                    ? doc.Rows.Values.OrderBy(r => r.Seq).Select(r => r.Copy()).ToList()
                    : new List<Row>();
            }
        }

        /// <summary>Forgets every captured document. For tests.</summary>
        internal static void Clear()
        {
            lock (_lock) { _docs.Clear(); _changes++; }
        }

        public static void Record(EngineContext context, string taggedSource)
        {
            Record(context, taggedSource, null);
        }

        /// <summary>
        /// As above, remembering memoQ's state for the row when the request
        /// carried one. Only translation requests do; terminology lookups do not.
        /// </summary>
        public static void Record(EngineContext context, string taggedSource, int? status)
        {
            if (context == null || string.IsNullOrWhiteSpace(taggedSource)) return;

            lock (_lock)
            {
                DocumentCapture doc;
                if (!_docs.TryGetValue(context.MemoryKey, out doc))
                {
                    if (_docs.Count >= MaxDocuments)
                    {
                        var oldest = _docs.Values.OrderBy(d => d.LastSeenUtc).First();
                        _docs.Remove(oldest.Key);
                    }

                    doc = new DocumentCapture
                    {
                        Key = context.MemoryKey,
                        SourceLangCode = context.SourceLangCode,
                        TargetLangCode = context.TargetLangCode
                    };
                    _docs[context.MemoryKey] = doc;
                }

                doc.LastSeenUtc = DateTime.UtcNow;
                doc.DocumentId = context.CurrentDocument;

                var meta = context.LastMetadata;
                if (meta != null)
                {
                    // Overwrite only with substance: metadata arrives on some
                    // sessions and not others, and a null must not erase what a
                    // richer request already told us.
                    if (!string.IsNullOrWhiteSpace(meta.Client)) doc.Client = meta.Client;
                    if (!string.IsNullOrWhiteSpace(meta.Domain)) doc.Domain = meta.Domain;
                    if (!string.IsNullOrWhiteSpace(meta.Subject)) doc.Subject = meta.Subject;
                    if (meta.ProjectGuid != Guid.Empty) doc.ProjectGuid = meta.ProjectGuid.ToString("D");
                }

                if (doc.Seen.Add(taggedSource))
                {
                    if (doc.Sources.Count < MaxSourcesPerDocument)
                        doc.Sources.Add(taggedSource);
                    else
                        doc.Seen.Remove(taggedSource);
                }

                // Outside the cap deliberately: a row's state is worth knowing
                // even once the source list is full, and it costs one entry.
                // Outside the Seen check too, so the latest state memoQ reports
                // for a row replaces an earlier one.
                //
                // From 2026-09-20 to 2026-10-22 this line sat between the cap check
                // and its else, which then belonged to it: every row recorded
                // without a state (each one the model translated on its own, a
                // click into a row among them) was forgotten as seen and added
                // again next time, so get_segments and the captured document
                // listed it twice.
                if (status.HasValue) doc.StatusBySource[taggedSource] = status.Value;
            }
        }

        /// <summary>
        /// Records a segment seen through the terminology plugin. memoQ asks the
        /// TB plugin about every row the cursor lands on, whatever the MT
        /// provider is — so this channel captures a Google-translated or TM-only
        /// document as the translator walks through it. No document GUID
        /// arrives on this path, so the bucket is per language pair, keyed the
        /// same way EngineContext.MemoryKey degrades when it has no document.
        /// </summary>
        public static void RecordVisited(string sourceLangCode, string targetLangCode, string taggedSource)
        {
            if (string.IsNullOrWhiteSpace(taggedSource)) return;

            // Its own prefix, not the MT path's "nodoc_": the two channels must
            // never share a bucket, or the origin reported over the bridge
            // depends on which one happened to create it first.
            var key = "visited_" + (sourceLangCode ?? "?") + "-" + (targetLangCode ?? "?");

            lock (_lock)
            {
                DocumentCapture doc;
                if (!_docs.TryGetValue(key, out doc))
                {
                    if (_docs.Count >= MaxDocuments)
                    {
                        var oldest = _docs.Values.OrderBy(d => d.LastSeenUtc).First();
                        _docs.Remove(oldest.Key);
                    }

                    doc = new DocumentCapture
                    {
                        Key = key,
                        SourceLangCode = sourceLangCode,
                        TargetLangCode = targetLangCode,
                        ViaTerminology = true
                    };
                    _docs[key] = doc;
                }

                doc.LastSeenUtc = DateTime.UtcNow;

                if (doc.Seen.Add(taggedSource))
                {
                    if (doc.Sources.Count < MaxSourcesPerDocument)
                        doc.Sources.Add(taggedSource);
                    else
                        doc.Seen.Remove(taggedSource);
                }
            }
        }

        /// <summary>All captured documents, most recently active first. Snapshots — safe to hand across threads.</summary>
        public static List<DocumentCapture> Snapshot()
        {
            lock (_lock)
            {
                return _docs.Values
                    .OrderByDescending(d => d.LastSeenUtc)
                    .Select(Clone)
                    .ToList();
            }
        }

        /// <summary>One document by key, or the most recently active when key is empty. Null when nothing captured.</summary>
        public static DocumentCapture Get(string key)
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(key))
                    return _docs.TryGetValue(key, out var doc) ? Clone(doc) : null;

                return _docs.Values.OrderByDescending(d => d.LastSeenUtc).Select(Clone).FirstOrDefault();
            }
        }

        private static DocumentCapture Clone(DocumentCapture d)
        {
            return new DocumentCapture
            {
                Key = d.Key,
                DocumentId = d.DocumentId,
                SourceLangCode = d.SourceLangCode,
                TargetLangCode = d.TargetLangCode,
                Client = d.Client,
                Domain = d.Domain,
                Subject = d.Subject,
                ProjectGuid = d.ProjectGuid,
                LastSeenUtc = d.LastSeenUtc,
                ViaTerminology = d.ViaTerminology,
                RowCount = d.Rows.Count,
                Sources = new List<string>(d.Sources),
                StatusBySource = new Dictionary<string, int>(d.StatusBySource, StringComparer.Ordinal)
            };
        }
    }
}
