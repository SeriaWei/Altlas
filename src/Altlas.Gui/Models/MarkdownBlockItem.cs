using Altlas.Markdown;

namespace Altlas.Gui.Models;

/// <summary>One completed Markdown block in a message, frozen once the parser closes it.</summary>
public sealed class MarkdownBlockItem
{
    public MarkdownBlockItem(MarkdownBlock block) => Block = block;

    public MarkdownBlock Block { get; }
}
