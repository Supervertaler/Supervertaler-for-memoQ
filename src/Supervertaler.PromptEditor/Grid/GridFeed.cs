using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Threading;

namespace Supervertaler.PromptEditor.Grid
{
    /// <summary>The bridge's answer to GET /v1/grid.</summary>
    [DataContract]
    public sealed class GridAnswer
    {
        [DataMember(Name = "version")] public string Version { get; set; }
        [DataMember(Name = "unchanged")] public bool Unchanged { get; set; }
        [DataMember(Name = "connected")] public bool Connected { get; set; }
        [DataMember(Name = "busy")] public bool Busy { get; set; }
        [DataMember(Name = "document")] public string Document { get; set; }
        [DataMember(Name = "documentGuid")] public string DocumentGuid { get; set; }
        [DataMember(Name = "activeKey")] public string ActiveKey { get; set; }
        [DataMember(Name = "lastUpdate")] public string LastUpdate { get; set; }
        [DataMember(Name = "ms")] public long Ms { get; set; }
        [DataMember(Name = "exact")] public bool Exact { get; set; }
        [DataMember(Name = "rows")] public GridAnswerRow[] Rows { get; set; }
    }

    [DataContract]
    public sealed class GridAnswerRow
    {
        [DataMember(Name = "key")] public string Key { get; set; }
        [DataMember(Name = "partId")] public string PartId { get; set; }
        [DataMember(Name = "start")] public int Start { get; set; }
        [DataMember(Name = "length")] public int Length { get; set; }
        [DataMember(Name = "source")] public string Source { get; set; }
        [DataMember(Name = "inMemoQ")] public string InMemoQ { get; set; }
        [DataMember(Name = "shared")] public bool Shared { get; set; }
        [DataMember(Name = "staged")] public string Staged { get; set; }
        [DataMember(Name = "state")] public string State { get; set; }
        [DataMember(Name = "note")] public string Note { get; set; }
        [DataMember(Name = "joined")] public bool Joined { get; set; }
        [DataMember(Name = "number")] public int Number { get; set; }
        [DataMember(Name = "status")] public int Status { get; set; }
        [DataMember(Name = "matchRate")] public int MatchRate { get; set; }
        [DataMember(Name = "locked")] public bool Locked { get; set; }
    }

    /// <summary>memoQ is not running, or its add-in is not listening.</summary>
    public sealed class MemoQClosedException : Exception
    {
        public MemoQClosedException(string message) : base(message) { }
    }

    /// <summary>What the grid is to show, worked out away from the UI thread.</summary>
    internal sealed class GridSnapshot
    {
        /// <summary>Goes up with every snapshot: one older than what is on screen is never painted.</summary>
        public long Seq;
        public GridView.Link Link;
        public string Document, DocumentKey, ActiveKey, Error;
        public IList<GridRow> Rows;
        public DateTime? LastUpdate;
        /// <summary>How long the plugin took to build the rows, for the log.</summary>
        public long PluginMs;
        /// <summary>The rows are the live view's paragraphs: memoQ's own could not be read.</summary>
        public bool Paragraphs;
    }

    /// <summary>
    /// Asks the plugin for the grid's rows about once a second while the grid is
    /// on show, on a thread of its own. The plugin answers "unchanged" when
    /// nothing has moved, so an idle grid costs a few bytes a second. Each new
    /// answer becomes a <see cref="GridSnapshot"/> here, rows and all, and only
    /// that goes to the UI thread.
    /// </summary>
    internal sealed class GridFeed : IDisposable
    {
        private readonly Func<string, GridAnswer> _fetch;
        private readonly Action<GridSnapshot> _deliver;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Thread _thread;
        private volatile bool _enabled, _stopped;

        // Touched only by Poll, which runs on one thread at a time.
        private string _version;
        private long _seq;
        private GridSnapshot _last;

        public const int IntervalMs = 1000;

        public GridFeed(Func<string, GridAnswer> fetch, Action<GridSnapshot> deliver, bool start = true)
        {
            _fetch = fetch;
            _deliver = deliver;
            if (!start) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "Supervertaler grid feed" };
            _thread.Start();
        }

        /// <summary>Polls only while the grid can be seen.</summary>
        public bool Enabled
        {
            get => _enabled;
            set { _enabled = value; if (value) _wake.Set(); }
        }

        /// <summary>Asks now rather than at the next tick.</summary>
        public void Wake() => _wake.Set();

        private void Run()
        {
            while (!_stopped)
            {
                if (_enabled)
                {
                    GridSnapshot next = null;
                    try { next = Poll(); }
                    catch (Exception e) { System.Diagnostics.Debug.WriteLine("grid: " + e.Message); }
                    if (next != null && !_stopped) _deliver(next);
                }
                _wake.WaitOne(IntervalMs);
            }
        }

        /// <summary>
        /// One question to the plugin: the snapshot to show, or null when nothing
        /// on screen would change. Rows that are not live are kept and greyed;
        /// none are drawn as live that are not.
        /// </summary>
        internal GridSnapshot Poll()
        {
            GridAnswer a;
            try
            {
                a = _fetch(_version);
            }
            catch (MemoQClosedException)
            {
                _version = null;
                return Next(GridView.Link.MemoQClosed, null, null, null, null);
            }
            catch (Exception e)
            {
                _version = null;
                var why = e is HttpRequestException || e is OperationCanceledException ? "memoQ did not answer" : e.Message;
                return Next(GridView.Link.Error, _last?.Document, _last?.DocumentKey, _last?.Rows, why);
            }

            if (a == null || a.Unchanged || a.Busy) return null;
            _version = a.Version;

            if (string.IsNullOrEmpty(a.DocumentGuid))
                return Next(GridView.Link.NoDocument, null, null, null, null);

            var rows = Rows(a);
            var s = Next(a.Connected ? GridView.Link.Live : GridView.Link.Disconnected, a.Document, a.DocumentGuid, rows, null, force: true);
            s.ActiveKey = a.ActiveKey;
            s.PluginMs = a.Ms;
            s.Paragraphs = !a.Exact;
            if (DateTime.TryParse(a.LastUpdate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)) s.LastUpdate = t;
            return s;
        }

        private GridSnapshot Next(GridView.Link link, string document, string key, IList<GridRow> rows, string error, bool force = false)
        {
            // The same trouble again changes nothing on screen.
            if (!force && _last != null && _last.Link == link && _last.Error == error) return null;
            var s = new GridSnapshot
            {
                Seq = ++_seq, Link = link, Document = document, DocumentKey = key, Rows = rows, Error = error,
                LastUpdate = _last?.LastUpdate, ActiveKey = _last?.ActiveKey, Paragraphs = _last?.Paragraphs ?? false
            };
            _last = s;
            return s;
        }

        internal static List<GridRow> Rows(GridAnswer a)
        {
            var list = new List<GridRow>(a.Rows?.Length ?? 0);
            if (a.Rows == null) return list;
            foreach (var r in a.Rows)
            {
                list.Add(new GridRow
                {
                    Key = r.Key, PartId = r.PartId, SourceStart = r.Start, SourceLength = r.Length,
                    Source = r.Source ?? "", InMemoQ = r.InMemoQ ?? "", InMemoQShared = r.Shared,
                    Staged = string.IsNullOrEmpty(r.Staged) ? null : r.Staged,
                    State = StateOf(r.State), StateNote = r.Note, Joined = r.Joined,
                    Active = r.Key != null && r.Key == a.ActiveKey,
                    Number = r.Number, Locked = r.Locked, Status = r.Number > 0 ? StatusText(r.Status, r.MatchRate) : null
                });
            }
            return list;
        }

        /// <summary>memoQ's row status, in the words of memoQ's own filter.</summary>
        internal static string StatusText(int status, int matchRate)
        {
            switch (status)
            {
                case 0: return "Not started";
                case 1000: return matchRate > 0 ? "Pre-translated " + matchRate + "%" : "Pre-translated";
                case 2000: return "Edited";
                case 3000: return "Confirmed";
                case 3200: return "Reviewer 1 confirmed";
                case 4000: return "From fragments";
                case 5000: return "Reviewer 2 confirmed";
                case 6000: return "Machine-translated";
                case 7000: return "Rejected";
                default: return "Status " + status;
            }
        }

        internal static RowState StateOf(string s)
        {
            switch (s)
            {
                case "landed": return RowState.Landed;
                case "waiting": return RowState.Waiting;
                case "changed": return RowState.ChangedInMemoQ;
                case "tags": return RowState.TagsNotPlaced;
                case "notdelivered": return RowState.NotDelivered;
                default: return RowState.NothingStaged;
            }
        }

        /// <summary>
        /// The bridge as <see cref="GridFeed"/> asks it: memoQ's handshake is read
        /// again whenever the last connection failed, so a memoQ restarted on
        /// another port is found. Fifteen seconds a request.
        /// </summary>
        internal static Func<string, GridAnswer> BridgeFetch()
        {
            MemoQBridgeClient client = null;
            return since =>
            {
                if (client == null)
                {
                    client = MemoQBridgeClient.TryConnect(out var reason, TimeSpan.FromSeconds(15));
                    if (client == null) throw new MemoQClosedException(reason);
                }
                try
                {
                    return client.Grid(since);
                }
                catch (HttpRequestException e)
                {
                    // Nothing listening on the port: memoQ has gone.
                    client.Dispose();
                    client = null;
                    throw new MemoQClosedException(e.Message);
                }
            };
        }

        public void Dispose()
        {
            _stopped = true;
            _enabled = false;
            _wake.Set();
        }
    }
}
