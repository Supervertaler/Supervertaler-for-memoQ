using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Supervertaler.Core;

namespace Supervertaler.MemoQ.Core
{
    /// <summary>
    /// The two files that belong to one memoQ project, for the prompt editor to
    /// list, create and edit (its tree's "This project" section):
    ///
    /// <list type="bullet">
    /// <item>the project instructions, <c>supervertaler-instructions.md</c> (and its
    /// language files), at the top of the memoQ project folder, beside
    /// <c>project.mprx</c> (<see cref="ProjectInstructions"/>). Written before the
    /// work starts; sent with every translation request of the project.</item>
    /// <item>the project notes in the active memory bank,
    /// <c>projects/&lt;project name&gt;.md</c> (<see cref="MemoryBanks.ProjectFilePath"/>).
    /// Written during the work; read with this project's jobs only, and the one
    /// file of an approved bank Supervertaler may write.</item>
    /// </list>
    ///
    /// <para>Shared with the editor (linked into its project), so it knows nothing
    /// of memoQ's SDK. Pure apart from the files it reads: the project, its name
    /// and the bank are handed in. Never throws.</para>
    /// </summary>
    internal static class ProjectFiles
    {
        internal enum Kind { Instructions, Notes }

        internal sealed class Entry
        {
            public Kind Kind;
            /// <summary>Full path, whether or not the file exists yet.</summary>
            public string Path;
            /// <summary>What the tree shows.</summary>
            public string Label;
            public bool Exists;
            /// <summary>The project's name, for a new file's heading.</summary>
            public string ProjectName;
            /// <summary>The bank, for <see cref="Kind.Notes"/>.</summary>
            public string Bank;
            /// <summary>For the tooltip: what the file is for and where it is.</summary>
            public string Tip;
        }

        /// <summary>
        /// What <paramref name="projectId"/> has, in the order the tree shows it:
        /// the instructions file (made on request when missing), any language
        /// files beside it, then the project notes in <paramref name="bank"/> when a
        /// client bank is chosen. Empty, with <paramref name="why"/> in words, when
        /// memoQ has not said which project is open or its folder is not on this
        /// computer.
        /// </summary>
        internal static List<Entry> For(Guid projectId, string projectName, string bank, out string why)
        {
            why = null;
            var list = new List<Entry>();
            var name = (projectName ?? "").Trim();

            if (projectId == Guid.Empty)
            {
                why = "memoQ has not said which project is open yet. Click into a segment with Supervertaler as the MT engine, or use Sync with memoQ.";
                return list;
            }

            var folder = MemoQProjects.FolderOf(projectId);
            if (folder == null)
            {
                why = "memoQ's project list does not say where this project's folder is on this computer, so it can have no instructions file.";
            }
            else
            {
                var plain = ProjectInstructions.PathFor(folder);
                list.Add(new Entry
                {
                    Kind = Kind.Instructions,
                    Path = plain,
                    Exists = File.Exists(plain),
                    ProjectName = name,
                    Label = ProjectInstructions.FileName,
                    Tip = "The project instructions, in the memoQ project folder: " + plain
                          + ". Sent with every translation in this project, above the memory bank.",
                });

                try
                {
                    foreach (var path in Directory.GetFiles(folder, ProjectInstructions.BaseName + "*.md", SearchOption.TopDirectoryOnly)
                                 .Where(p => ProjectInstructions.IsInstructionsFile(System.IO.Path.GetFileName(p)))
                                 .Where(p => !string.Equals(p, plain, StringComparison.OrdinalIgnoreCase))
                                 .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(new Entry
                        {
                            Kind = Kind.Instructions,
                            Path = path,
                            Exists = true,
                            ProjectName = name,
                            Label = System.IO.Path.GetFileName(path),
                            Tip = "Project instructions for one target language: " + path
                                  + ". Sent with work into that language, after the general file.",
                        });
                    }
                }
                catch (Exception ex)
                {
                    SharedSettings.ErrorSink("Could not list the project folder " + folder, ex);
                }
            }

            var b = (bank ?? "").Trim();
            if (b.Length > 0 && !MemoryBanks.IsSharedName(b))
            {
                var dir = MemoryBanks.DirFor(b);
                var rel = MemoryBanks.ProjectFilePath(name);
                if (dir != null && rel != null)
                {
                    var path = System.IO.Path.Combine(dir, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    list.Add(new Entry
                    {
                        Kind = Kind.Notes,
                        Path = path,
                        Exists = File.Exists(path),
                        ProjectName = name,
                        Bank = b,
                        Label = rel + " in " + b,
                        Tip = "This project's notes in memory bank " + b + ": " + path
                              + ". Read with this project's jobs only, and above the rest of the bank."
                              + (MemoryBanks.IsApproved(dir) ? " The bank is marked approved, so this is the one file in it Supervertaler writes." : ""),
                    });
                }
            }

            return list;
        }

        /// <summary>
        /// Makes a missing file from its skeleton: a heading and a note on what goes
        /// in, which says nothing to the model until it is filled in (core sends
        /// neither file while it is still the skeleton). Never overwrites: a file
        /// that appeared in the meantime is a conflict.
        /// </summary>
        internal static BankFileResult Create(Entry entry)
        {
            if (entry.Kind == Kind.Instructions)
                return BankFileStore.SaveFile(entry.Path, ProjectInstructions.Skeleton(entry.ProjectName), BankFileStore.NewFile);

            var rel = MemoryBanks.ProjectFilePath(entry.ProjectName);
            try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(entry.Path)); }
            catch (Exception ex) { SharedSettings.ErrorSink("Could not make the projects folder for " + entry.Path, ex); }
            return BankFileStore.ForUser().Write(entry.Bank, rel, MemoryBanks.ProjectSkeleton(entry.ProjectName),
                BankFileStore.NewFile, allowShared: false);
        }

        /// <summary>The file's text and version. <see cref="BankFileResult.Ok"/> false when it is gone or unreadable.</summary>
        internal static BankFileResult Load(Entry entry) =>
            entry.Kind == Kind.Instructions ? BankFileStore.LoadFile(entry.Path) : BankFileStore.ForUser().Load(entry.Path);

        /// <summary>
        /// Saves <paramref name="text"/> over the version that was read. A file
        /// changed by someone else since is a conflict, not overwritten; the
        /// previous version is backed up as for any bank file.
        /// </summary>
        internal static BankFileResult Save(Entry entry, string text, string version) =>
            entry.Kind == Kind.Instructions
                ? BankFileStore.SaveFile(entry.Path, text, version)
                : BankFileStore.ForUser().Save(entry.Path, text, version);
    }
}
