using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace Supervertaler.PromptEditor
{
    /// <summary>
    /// Finds the assemblies this editor borrows from memoQ.
    ///
    /// <para><b>Why this is needed at all.</b> The repo rule is ship nothing:
    /// every memoQ reference is <c>Private=false</c>, so nothing of memoQ's is
    /// copied beside our binaries. That works for the plugin, which runs inside
    /// memoQ.exe and inherits its probing. It does not work for this editor,
    /// which is a separate process whose base directory is <c>Addins</c> while
    /// System.Data.SQLite.dll sits one level up in the memoQ install root -
    /// and .NET does not probe a parent directory.</para>
    ///
    /// <para>Measured 2026-09-16: without this, opening the Termbases dialog in
    /// the deployed editor threw <c>FileNotFoundException</c> for
    /// System.Data.SQLite 1.0.119.0. The plugin was unaffected, which is exactly
    /// why the harnesses did not catch it - they install a resolver of their
    /// own before loading anything.</para>
    /// </summary>
    internal static class MemoQAssemblies
    {
        /// <summary>
        /// The chat's PDF text reader (PdfPig) and its helpers, in a subfolder of
        /// Addins: memoQ loads every .dll directly in Addins at start-up, never one
        /// in a subfolder (see the .csproj).
        /// </summary>
        internal const string PdfPigFolder = "Supervertaler-PdfPig";

        // What each name resolved to (null: looked for and not there), so a second
        // request for the same name - another version of System.Memory, say - gets
        // the assembly already loaded rather than a failure. Answered under one lock:
        // LoadFrom re-enters the handler for the same name on the same thread, which
        // _resolving catches (unguarded it recursed until the stack went, once).
        private static readonly Dictionary<string, Assembly> _found =
            new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _resolving =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly object _lock = new object();

        /// <summary>Install the resolver. Call before anything else in Main.</summary>
        internal static void Resolve()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                var name = new AssemblyName(args.Name).Name;
                lock (_lock)
                {
                    if (_found.TryGetValue(name, out var known)) return known;
                    if (!_resolving.Add(name)) return null;
                    Assembly result = null;
                    try
                    {
                        var path = Pick(name);
                        if (path != null) result = Assembly.LoadFrom(path);
                    }
                    catch
                    {
                        // A failure here is one feature not working, never a
                        // failure to start: the editor's other eight panes have
                        // nothing to do with memoQ's assemblies.
                    }
                    finally
                    {
                        _resolving.Remove(name);
                    }
                    _found[name] = result;
                    return result;
                }
            };
        }

        /// <summary>
        /// memoQ's copy or ours in <see cref="PdfPigFolder"/>, whichever is the
        /// newer version (memoQ's on a tie): System.Memory and friends exist in
        /// both, and the newer one serves both memoQ's SQLite and PdfPig.
        /// </summary>
        private static string Pick(string name)
        {
            string best = null;
            Version bestVersion = null;
            var root = MemoQRoot();
            var here = Here();
            var candidates = new[]
            {
                root == null ? null : Path.Combine(root, name + ".dll"),
                here == null ? null : Path.Combine(here, PdfPigFolder, name + ".dll"),
            };
            foreach (var c in candidates)
            {
                if (c == null || !File.Exists(c)) continue;
                Version v;
                try { v = AssemblyName.GetAssemblyName(c).Version; }
                catch { continue; }
                if (best == null || v > bestVersion) { best = c; bestVersion = v; }
            }
            return best;
        }

        private static string Here()
        {
            try { return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location); }
            catch { return null; }
        }

        /// <summary>
        /// memoQ's install directory, which is the parent of our own - the
        /// editor deploys into <c>Addins</c> because that is where the options
        /// dialog looks for it, not because memoQ ever loads it.
        /// </summary>
        private static string MemoQRoot()
        {
            try
            {
                var here = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(here)) return null;

                var parent = Path.GetDirectoryName(here);
                return string.IsNullOrEmpty(parent) ? null : parent;
            }
            catch
            {
                return null;
            }
        }
    }
}
