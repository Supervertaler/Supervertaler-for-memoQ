using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Supervertaler.PromptEditor.Send
{
    /// <summary>
    /// What must be true before Send to memoQ touches memoQ at all
    /// (docs/design/memoq-review-grid.md, step 2). A whole-document send resets
    /// every row to Not started and then Pre-translates, and memoQ's
    /// Pre-translate replaces a Not started row's text with whatever it finds:
    /// a TM match, another MT engine, a fragment. So every check here is about
    /// not overwriting the translator's work, and each one fails safe - when a
    /// file cannot be read or says something unexpected, the send does not go.
    ///
    /// <para>Pure: it is handed the files' text and the facts, so every case is
    /// tested without a memoQ (tools\send-to-memoq-test.ps1). The checks memoQ's
    /// dialogues answer themselves (scope, TM count, MT on) are in
    /// <see cref="SendToMemoQ"/>.</para>
    /// </summary>
    internal static class SendChecks
    {
        internal const string PluginId = "Supervertaler";

        internal sealed class Facts
        {
            /// <summary><c>C:\Users\&lt;you&gt;\AppData\Roaming\MemoQ\Preferences.xml</c>, or null when it could not be read.</summary>
            public string PreferencesXml;
            /// <summary><c>Preferences-project.xml</c> beside it, or null.</summary>
            public string ProjectPreferencesXml;
            /// <summary>The project memoQ last translated in, as memoQ spells its GUID; null when unknown.</summary>
            public string ProjectGuid;
            /// <summary>Whether that project was reported by the memoQ running now.</summary>
            public bool ProjectIsCurrent;
            /// <summary>"Pre-translate via Claude Desktop (MCP)".</summary>
            public bool BridgeMode;
            /// <summary>Staged translations waiting in the plugin.</summary>
            public int Staged;
        }

        /// <summary>Every reason not to send, in plain words; empty when it may go.</summary>
        internal static List<string> Problems(Facts f)
        {
            var problems = new List<string>();

            if (!f.BridgeMode)
                problems.Add("\"Pre-translate via Claude Desktop (MCP)\" is switched off, so rows with nothing staged would be "
                             + "translated by the AI model and their text replaced. Switch it on in Settings first.");

            if (f.Staged <= 0)
                problems.Add("Nothing is staged, so there is nothing to send. Ask the assistant to stage translations first.");

            problems.AddRange(PreTranslateOptionProblems(f.PreferencesXml));

            if (string.IsNullOrEmpty(f.ProjectGuid) || !f.ProjectIsCurrent)
                problems.Add("Supervertaler does not know yet which project is open in memoQ. Click into a segment of the "
                             + "document in memoQ, then try again.");
            else
                problems.AddRange(ProjectProblems(f.ProjectPreferencesXml, f.ProjectGuid));

            return problems;
        }

        /// <summary>
        /// memoQ's last Pre-translate options, which the dialogue opens with:
        /// machine translation on, nothing locked or confirmed afterwards, and no
        /// fragment assembly (it would fill reset rows with pieces of TM text).
        /// </summary>
        internal static List<string> PreTranslateOptionProblems(string preferencesXml)
        {
            var problems = new List<string>();
            var doc = Parse(preferencesXml);
            if (doc == null)
            {
                problems.Add("memoQ's Pre-translate options (Preferences.xml) could not be read.");
                return problems;
            }

            string Value(string name) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value?.Trim();

            if (!IsTrue(Value("PreTransMT")))
                problems.Add("In memoQ's Pre-translate options, \"Use machine translation if there is no TM or corpus match\" "
                             + "is not ticked, so nothing staged would arrive.");
            if (!IsFalse(Value("PreTransLockPretranslated")))
                problems.Add("memoQ's Pre-translate options lock pre-translated rows (Confirm/lock tab, \"Make rows locked\").");
            if (Value("PreTransSegmentsToConfirm") != "0")
                problems.Add("memoQ's Pre-translate options confirm rows after pre-translation (Confirm/lock tab). "
                             + "Choose \"Do not confirm or lock segments\".");
            if (!IsFalse(Value("PreTransFragments")))
                problems.Add("memoQ's Pre-translate options perform fragment assembling, which would fill rows with pieces "
                             + "of TM text. Untick \"Perform fragment assembling\".");

            return problems;
        }

        /// <summary>
        /// The project's own Pre-translate choice of MT services: Supervertaler,
        /// and nothing else. Another engine would translate every reset row with
        /// nothing staged, over the translator's text.
        /// </summary>
        internal static List<string> ProjectProblems(string projectPreferencesXml, string projectGuid)
        {
            var problems = new List<string>();
            var doc = Parse(projectPreferencesXml);
            if (doc == null)
            {
                problems.Add("memoQ's project options (Preferences-project.xml) could not be read.");
                return problems;
            }

            var entry = doc.Descendants().Where(e => e.Name.LocalName == "Item")
                .FirstOrDefault(item => SameGuid(
                    item.Descendants().FirstOrDefault(e => e.Name.LocalName == "guid")?.Value, projectGuid));

            if (entry == null)
            {
                problems.Add("memoQ has no saved Pre-translate choices for this project yet. Run Pre-translate once "
                             + "yourself with Supervertaler as the only MT service and no TMs, then try again.");
                return problems;
            }

            var plugins = entry.Descendants().Where(e => e.Name.LocalName == "PluginId")
                .Select(e => e.Value.Trim()).Where(v => v.Length > 0).ToList();

            if (!plugins.Contains(PluginId, StringComparer.OrdinalIgnoreCase))
                problems.Add("Supervertaler is not selected as this project's MT service for Pre-translate "
                             + "(Pre-translate, Select MT and AIQE services).");

            var others = plugins.Where(p => !string.Equals(p, PluginId, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (others.Count > 0)
                problems.Add("Another MT service is selected for this project's Pre-translate (" + string.Join(", ", others)
                             + "). It would replace the text of every row with nothing staged. Leave only Supervertaler selected.");

            return problems;
        }

        /// <summary>
        /// memoQ's "TMs and LiveDocs corpora" count in the Pre-translate dialogue
        /// says no TM and no corpus is used. Only the exact text
        /// "TMs: 0, LiveDocs corpora: 0" counts (spaces aside); anything else,
        /// "All" above all, means TMs or corpora may be used. memoQ shows
        /// "TMs: All" whenever no list is stored, which is the default for any
        /// project with TMs (live run, 21 December 2026: the first version
        /// counted only the digits and took "TMs: All, LiveDocs corpora: 0" for none).
        /// </summary>
        internal static bool NoTmsOrCorpora(string countText) =>
            countText != null && NoneCount.IsMatch(countText);

        private static readonly Regex NoneCount =
            new Regex(@"\A\s*TMs:\s*0\s*,\s*LiveDocs corpora:\s*0\s*\z", RegexOptions.CultureInvariant);

        /// <summary>memoQ's Roaming folder, where it keeps its Preferences files.</summary>
        internal static string MemoQSettingsFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MemoQ");

        internal static string ReadOrNull(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (Exception) { return null; }
        }

        private static XDocument Parse(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml)) return null;
            try { return XDocument.Parse(xml); }
            catch (Exception) { return null; }
        }

        /// <summary>memoQ and the plugin may spell a GUID differently (braces, case); compared as GUIDs.</summary>
        internal static bool SameGuid(string a, string b) =>
            Guid.TryParse((a ?? "").Trim(), out var x) && Guid.TryParse((b ?? "").Trim(), out var y) && x == y;

        private static bool IsTrue(string v) => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        private static bool IsFalse(string v) => string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
    }
}
