namespace Supervertaler.PromptEditor.Grid
{
    /// <summary>What a grid row's staged translation is doing, as the review grid says it.</summary>
    public enum RowState
    {
        /// <summary>No staged translation for the row.</summary>
        NothingStaged,
        /// <summary>Staged, and memoQ shows something else: it goes in with the next send.</summary>
        Waiting,
        /// <summary>memoQ shows what was staged.</summary>
        Landed,
        /// <summary>It landed, and memoQ's text has been changed since.</summary>
        ChangedInMemoQ,
        /// <summary>Delivered, but the row's own tags could not be placed.</summary>
        TagsNotPlaced,
        /// <summary>memoQ was not given it; <see cref="GridRow.StateNote"/> says why.</summary>
        NotDelivered,
    }

    /// <summary>
    /// One row of the review grid: one row of memoQ's document as the live link
    /// shows it. Texts carry memoQ's inline tags as markup (<c>&lt;inline_tag id="1"&gt;</c>,
    /// <c>&lt;b&gt;</c>, ...), which the grid draws as small markers.
    /// </summary>
    public sealed class GridRow
    {
        /// <summary>What finds the row again after a refresh: its live part id, and its sentence when the paragraph holds several.</summary>
        public string Key;

        public string Source;

        /// <summary>The live target: what memoQ shows now.</summary>
        public string InMemoQ;

        /// <summary>The staged translation, or null.</summary>
        public string Staged;

        public RowState State;

        /// <summary>A reason, for Not delivered and Tags not placed.</summary>
        public string StateNote;

        /// <summary>The row memoQ's cursor is in.</summary>
        public bool Active;

        /// <summary>
        /// A row memoQ splits at a line break into two or more live paragraphs,
        /// shown as one row. Only once memoQ has asked about the row; before that
        /// nothing tells the halves belong together, and each is a row of its own.
        /// </summary>
        public bool Joined;

        /// <summary>
        /// The paragraph holds several rows and memoQ's text for it is not cut by
        /// row: <see cref="InMemoQ"/> is the whole paragraph's, on its first such
        /// row, and blank on the rows after it.
        /// </summary>
        public bool InMemoQShared;

        /// <summary>Where go to aims: the live paragraph, and the row's place in its source (length 0: the whole paragraph).</summary>
        public string PartId;
        public int SourceStart, SourceLength;

        /// <summary>memoQ's own row number, from 1; 0 when only the paragraphs are known.</summary>
        public int Number;
        public bool Locked;
        /// <summary>memoQ's status in words; null when only the paragraphs are known.</summary>
        public string Status;
    }
}
