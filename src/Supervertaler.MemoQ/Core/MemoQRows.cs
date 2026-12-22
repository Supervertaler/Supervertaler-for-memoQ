using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// The open document's real rows, read from memoQ's own objects: number,
    /// text, status and lock, none of which the Preview SDK gives.
    ///
    /// <para>Not a documented interface (docs/design/memoq-review-grid.md, "memoQ's
    /// real rows"). The members are looked up once; when one is missing, or the
    /// document is not on screen, the answer is <see cref="Outcome.Unavailable"/>
    /// and the grid falls back to the Preview SDK's paragraphs.</para>
    ///
    /// <para><b>Reads only.</b> Nothing here may ever call a member that changes a
    /// row. Reading is done on memoQ's UI thread, in slices of a few milliseconds,
    /// and not while memoQ has a dialogue open or a send is running.</para>
    ///
    /// <para>One document is remembered. memoQ replaces a row's text object when
    /// the text changes, so an idle look compares references and builds nothing.</para>
    /// </summary>
    internal static class MemoQRows
    {
        internal enum Outcome { Ready, Busy, Unavailable }

        /// <summary>One row, never changed once made.</summary>
        internal sealed class Row
        {
            /// <summary>From 1, as memoQ numbers it.</summary>
            public int Number;
            public Guid Id;
            /// <summary>The text, each tag as <see cref="TagMarker"/>.</summary>
            public string Source, Target;
            public bool Locked;
            /// <summary>memoQ's TranslationStates: 0 not started ... 7000 rejected.</summary>
            public int Status;
            public int MatchRate;
            internal object SourceRef, TargetRef;
        }

        internal sealed class Snapshot
        {
            public Guid Document;
            public Row[] Rows;
            public Guid ActiveId;
            public DateTime ReadUtc;
        }

        /// <summary>A tag in a row's text. memoQ's text says where a tag is, not which.</summary>
        internal const string TagMarker = "<tag/>";

        private const int SliceMs = 5;
        private const int WaitMs = 1500;
        private static readonly TimeSpan LookAgainAfter = TimeSpan.FromSeconds(5);

        private static readonly object Gate = new object();
        private static Access _access;
        private static WeakReference _control;
        private static Snapshot _last;
        private static long _changes;
        private static string _why;
        private static Guid _missing;
        private static DateTime _missingUntil;

        /// <summary>Goes up when the rows, the cursor's row or their availability change.</summary>
        public static long Changes => Interlocked.Read(ref _changes);

        /// <summary>Looks at <paramref name="document"/>'s rows now. Not to be called on memoQ's UI thread.</summary>
        public static Outcome Read(Guid document, out Snapshot snapshot)
        {
            lock (Gate)
            {
                snapshot = null;
                // During a send the rows on screen stay; with none yet, the paragraphs do.
                if (SendInProgress.Active) return _last?.Document == document ? Outcome.Busy : Outcome.Unavailable;
                try
                {
                    if (_missing == document && DateTime.UtcNow < _missingUntil) return Outcome.Unavailable;
                    if (_access == null) _access = Access.Find(out var missing) ?? throw new NotFound(missing);

                    var control = FindControl(document);
                    var job = new Job { Document = document, Access = _access, Control = control, Old = _last?.Document == document ? _last : null };
                    do
                    {
                        if (!OnUi(control, job.Slice)) { job.Abandoned = true; return Outcome.Busy; }
                        if (job.Busy) return Outcome.Busy;
                        if (job.Error != null) throw job.Error;
                    } while (!job.Done);

                    if (job.Changed || job.Old == null)
                    {
                        _last = new Snapshot { Document = document, Rows = job.Rows, ActiveId = job.ActiveId, ReadUtc = DateTime.UtcNow };
                        Interlocked.Increment(ref _changes);
                    }
                    if (_why != null) { _why = null; PluginLog.Write("grid: memoQ's own rows are read again"); }
                    snapshot = _last;
                    return Outcome.Ready;
                }
                catch (Exception e)
                {
                    // Whatever went wrong, the grid has its other source. Said once per reason.
                    _control = null;
                    _missing = document;
                    _missingUntil = DateTime.UtcNow + LookAgainAfter;
                    if (_last != null || _why != e.Message)
                    {
                        _last = null;
                        Interlocked.Increment(ref _changes);
                    }
                    if (_why != e.Message) PluginLog.Write("grid: memoQ's own rows cannot be read, showing paragraphs: " + (_why = e.Message));
                    return Outcome.Unavailable;
                }
            }
        }

        private sealed class NotFound : Exception
        {
            public NotFound(string message) : base(message) { }
        }

        /// <summary>One look at a document, slice by slice on the UI thread.</summary>
        private sealed class Job
        {
            public Guid Document;
            public Access Access;
            public Control Control;
            public Snapshot Old;
            public Row[] Rows;
            public Guid ActiveId;
            public bool Changed, Done, Busy;
            public Exception Error;
            public volatile bool Abandoned;
            private int _next;

            public void Slice()
            {
                if (Abandoned) return;
                try
                {
                    // memoQ's main window is disabled while a dialogue is open:
                    // it may be changing rows (Pre-translate), so look later.
                    if (!IsWindowEnabled(GetAncestor(Control.Handle, 2))) { Busy = true; return; }

                    var doc = Access.Document(Control);
                    if (doc == null || Access.DocumentGuid(doc) != Document) throw new NotFound("the document is no longer on screen");
                    var count = Access.Count(doc);
                    if (Rows == null)
                    {
                        Rows = new Row[count];
                        Changed = Old == null || Old.Rows.Length != count;
                    }
                    else if (Rows.Length != count) { Busy = true; return; } // split or joined meanwhile

                    var sw = Stopwatch.StartNew();
                    while (_next < count)
                    {
                        if ((_next & 63) == 63 && sw.ElapsedMilliseconds >= SliceMs) { Look(doc, _next++); return; }
                        Look(doc, _next++);
                    }
                    // The cursor's index counts the rows shown, which a filter or sort changes.
                    var at = Access.ActiveIndex(Control);
                    var active = at < 0 || at >= Access.ShownCount(doc) ? null : Access.ShownRowAt(doc, at);
                    ActiveId = active == null ? Guid.Empty : Access.Id(active);
                    if (Old != null && Old.ActiveId != ActiveId) Changed = true;
                    Done = true;
                }
                catch (Exception e) { Error = e; }
            }

            private void Look(object doc, int i)
            {
                var row = Access.RowAt(doc, i);
                var id = Access.Id(row);
                var source = Access.Source(row);
                var target = Access.Target(row);
                var decoration = Access.Decoration(row);
                var locked = Access.Locked(decoration);
                var status = Access.Status(decoration);
                var match = Access.MatchRate(decoration);

                var old = Old != null && i < Old.Rows.Length ? Old.Rows[i] : null;
                if (old != null && old.Id == id && ReferenceEquals(old.SourceRef, source) && ReferenceEquals(old.TargetRef, target)
                    && old.Locked == locked && old.Status == status && old.MatchRate == match)
                {
                    Rows[i] = old;
                    return;
                }
                Changed = true;
                Rows[i] = new Row
                {
                    Number = i + 1, Id = id, Locked = locked, Status = status, MatchRate = match,
                    Source = Marked(Access.Text(source)), Target = Marked(Access.Text(target)),
                    SourceRef = source, TargetRef = target
                };
            }
        }

        /// <summary>memoQ stores a tag as U+FFFD (inline) or U+FFFC (structural).</summary>
        internal static string Marked(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            if (stored.IndexOf('\uFFFD') < 0 && stored.IndexOf('\uFFFC') < 0) return stored;
            var sb = new StringBuilder(stored.Length + 24);
            foreach (var c in stored)
                if (c == '\uFFFD' || c == '\uFFFC') sb.Append(TagMarker); else sb.Append(c);
            return sb.ToString();
        }

        // ---- finding the document's window -------------------------------------

        private static Control FindControl(Guid document)
        {
            if (_control?.Target is Control known && !known.IsDisposed && known.IsHandleCreated)
            {
                var still = false;
                if (OnUi(known, () => still = Shows(known, document)) && still) return known;
            }
            _control = null;

            var threads = new HashSet<uint>();
            for (var i = 0; i < 200; i++)
            {
                Form form;
                try { if (i >= Application.OpenForms.Count) break; form = Application.OpenForms[i]; }
                catch (ArgumentException) { break; } // one closed as we looked
                if (form == null || form.IsDisposed || !form.IsHandleCreated) continue;
                if (!threads.Add(GetWindowThreadProcessId(form.Handle, IntPtr.Zero))) continue;

                Control found = null;
                Exception error = null;
                var answered = OnUi(form, () =>
                {
                    try
                    {
                        foreach (var f in Application.OpenForms.Cast<Form>().ToArray())
                            if (!f.InvokeRequired && (found = Under(f, document)) != null) return;
                    }
                    catch (Exception e) { error = e; }
                });
                if (!answered) continue;
                if (error != null) throw error;
                if (found == null) continue;
                _control = new WeakReference(found);
                return found;
            }
            throw new NotFound("the document's editor window was not found");
        }

        private static Control Under(Control root, Guid document)
        {
            var todo = new Stack<Control>();
            todo.Push(root);
            while (todo.Count > 0)
            {
                var c = todo.Pop();
                if (_access.ControlType.IsInstanceOfType(c)) { if (Shows(c, document)) return c; continue; }
                foreach (Control child in c.Controls) todo.Push(child);
            }
            return null;
        }

        private static bool Shows(Control c, Guid document)
        {
            if (c.IsDisposed || !c.IsHandleCreated) return false;
            var doc = _access.Document(c);
            return doc != null && _access.DocumentGuid(doc) == document;
        }

        /// <summary>Runs <paramref name="look"/> on the control's thread. False when it did not answer in time (it may still run later).</summary>
        private static bool OnUi(Control c, Action look)
        {
            try
            {
                var waiting = c.BeginInvoke(look);
                if (!waiting.AsyncWaitHandle.WaitOne(WaitMs)) return false;
                c.EndInvoke(waiting);
                return true;
            }
            catch (InvalidOperationException) { return false; } // the window closed
        }

        // ---- memoQ's members, found once -----------------------------------------

        internal sealed class Access
        {
            public Type ControlType;
            public Func<object, object> Document, Source, Target, Decoration;
            public Func<object, Guid> DocumentGuid, Id;
            public Func<object, int> Count, ShownCount, ActiveIndex, Status, MatchRate;
            public Func<object, int, object> RowAt, ShownRowAt;
            public Func<object, bool> Locked;
            public Func<object, string> Text;

            internal static Access Find(out string missing)
            {
                missing = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.GetName().Name != "MemoQ.Translation.GUI") continue;
                    var type = a.GetType("MemoQ.Translation.TranslationControl", false);
                    if (type != null) return Of(type, out missing);
                }
                missing = "memoQ's editor type is not there";
                return null;
            }

            /// <summary>Every member, by the types memoQ itself declares; null, naming the first one missing.</summary>
            internal static Access Of(Type control, out string missing)
            {
                try
                {
                    var document = Property(control, "Document");
                    var rowAt = document.PropertyType.GetMethod("GetRowNoFilterSort", new[] { typeof(int) })
                                ?? throw new MissingMemberException(document.PropertyType.Name, "GetRowNoFilterSort");
                    var shownRowAt = document.PropertyType.GetMethod("get_Item", new[] { typeof(int) })
                                     ?? throw new MissingMemberException(document.PropertyType.Name, "Item");
                    var row = rowAt.ReturnType;
                    var source = Property(row, "Source");
                    var decoration = Property(row, "Decoration");
                    var final = Property(source.PropertyType, "FinalText");
                    var stored = Property(final.PropertyType, "StoredText");

                    var self = Expression.Parameter(typeof(object));
                    var index = Expression.Parameter(typeof(int));
                    var segment = Expression.Parameter(typeof(object));
                    var made = new Access
                    {
                        ControlType = control,
                        Document = Get<object>(document),
                        ActiveIndex = Get<int>(Property(control, "ActiveRowIndex")),
                        ShownCount = Get<int>(Property(document.PropertyType, "RowCount")),
                        ShownRowAt = Expression.Lambda<Func<object, int, object>>(Expression.Convert(
                            Expression.Call(Expression.Convert(self, document.PropertyType), shownRowAt, index), typeof(object)), self, index).Compile(),
                        DocumentGuid = Get<Guid>(Property(document.PropertyType, "DocumentGuid")),
                        Count = Get<int>(Property(document.PropertyType, "AllRowCount")),
                        RowAt = Expression.Lambda<Func<object, int, object>>(Expression.Convert(
                            Expression.Call(Expression.Convert(self, document.PropertyType), rowAt, index), typeof(object)), self, index).Compile(),
                        Id = Get<Guid>(Property(row, "RowID")),
                        Source = Get<object>(source),
                        Target = Get<object>(Property(row, "Target")),
                        Decoration = Get<object>(decoration),
                        Locked = Get<bool>(Property(decoration.PropertyType, "Locked")),
                        Status = Get<int>(Property(decoration.PropertyType, "TranslationState")),
                        MatchRate = Get<int>(Property(decoration.PropertyType, "MatchRate")),
                        Text = Expression.Lambda<Func<object, string>>(Expression.Property(
                            Expression.Property(Expression.Convert(segment, source.PropertyType), final), stored), segment).Compile()
                    };
                    missing = null;
                    return made;
                }
                catch (Exception e) when (e is MissingMemberException || e is InvalidOperationException || e is ArgumentException || e is AmbiguousMatchException)
                {
                    missing = "memoQ has changed: " + e.Message;
                    return null;
                }
            }

            private static PropertyInfo Property(Type type, string name)
            {
                // The most derived one, as the compiler takes it: memoQ redeclares
                // some with a narrower type, and GetProperty alone calls that ambiguous.
                PropertyInfo p = null;
                for (var t = type; t != null && p == null; t = t.BaseType)
                    p = t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                        .FirstOrDefault(q => q.Name == name && q.GetIndexParameters().Length == 0);
                if (p == null && type.IsInterface)
                    p = type.GetInterfaces().Select(i => i.GetProperty(name)).FirstOrDefault(q => q != null);
                if (p?.GetGetMethod() == null) throw new MissingMemberException(type.Name, name);
                return p;
            }

            private static Func<object, T> Get<T>(PropertyInfo p)
            {
                var self = Expression.Parameter(typeof(object));
                return Expression.Lambda<Func<object, T>>(Expression.Convert(
                    Expression.Property(Expression.Convert(self, p.DeclaringType), p), typeof(T)), self).Compile();
            }
        }

        /// <summary>For tests: as if memoQ had just started.</summary>
        internal static void Forget()
        {
            lock (Gate) { _access = null; _control = null; _last = null; _why = null; _missing = Guid.Empty; }
        }

        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);
    }
}
