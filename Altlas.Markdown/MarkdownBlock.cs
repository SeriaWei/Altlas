namespace Altlas.Markdown;

/// <summary>Top-level shape of a Markdown block.</summary>
public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    HorizontalRule,
    Quote,
    ListItem,
    CodeFence,
    Table,
    Blank,
}

/// <summary>Lifecycle stage of a block as it streams in.</summary>
public enum MarkdownEventKind
{
    Started,
    Updated,
    Completed,
}

/// <summary>
/// One immutable snapshot of a Markdown block. The parser hands out a new snapshot whenever
/// the block changes, so consumers can keep completed blocks frozen and only re-render the
/// open tail.
/// </summary>
/// <param name="Kind">The block's shape.</param>
/// <param name="Lines">
/// Semantic content lines: paragraph source lines, the single raw line for headings / list
/// items / quotes / rules, the code lines of a fence (without fence markers), or the
/// non-separator rows of a table.
/// </param>
/// <param name="Raw">Markdown source for the whole block (used by GUI renderers).</param>
/// <param name="Language">Fence info string (first token after the fence marker).</param>
/// <param name="FenceMarker">The backtick/tilde run that opened a fence.</param>
/// <param name="HeadingLevel">ATX heading level (1-6), 0 for other kinds.</param>
/// <param name="HasHeader">True when a table separator row marked the first row as a header.</param>
/// <param name="Alignments">Per-column table alignment: 0 left, 1 center, 2 right.</param>
/// <param name="IsClosed">True once the block can no longer change.</param>
public sealed record MarkdownBlock(
    MarkdownBlockKind Kind,
    IReadOnlyList<string> Lines,
    string Raw,
    string Language = "",
    string FenceMarker = "",
    int HeadingLevel = 0,
    bool HasHeader = false,
    IReadOnlyList<int>? Alignments = null,
    bool IsClosed = false);

/// <summary>A parser notification: a block started, changed, or can no longer change.</summary>
public sealed record MarkdownBlockEvent(MarkdownEventKind Kind, MarkdownBlock Block);
