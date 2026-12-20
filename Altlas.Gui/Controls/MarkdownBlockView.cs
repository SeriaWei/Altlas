using System.Text.RegularExpressions;
using Altlas.Markdown;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Altlas.Gui.Controls;

/// <summary>
/// Native renderer for one <see cref="MarkdownBlock"/>. Completed blocks are built once and
/// never touched again; the streaming tail simply gets a new Block snapshot and rebuilds only
/// this single block. Avoiding a document-wide Markdown control removes the nested scroll
/// viewer and the whole-message re-layout on every streaming tick.
/// </summary>
public sealed partial class MarkdownBlockView : Decorator
{
    public static readonly StyledProperty<MarkdownBlock?> BlockProperty =
        AvaloniaProperty.Register<MarkdownBlockView, MarkdownBlock?>(nameof(Block));

    public MarkdownBlock? Block
    {
        get => GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    static MarkdownBlockView()
    {
        BlockProperty.Changed.AddClassHandler<MarkdownBlockView>((view, _) => view.Rebuild());
    }

    public MarkdownBlockView()
    {
        Rebuild();
    }

    private void Rebuild()
    {
        Child = Block is { } block ? Build(block) : null;
    }

    private static Control Build(MarkdownBlock block) => block.Kind switch
    {
        MarkdownBlockKind.Paragraph => BuildParagraph(block),
        MarkdownBlockKind.Heading => BuildHeading(block),
        MarkdownBlockKind.Quote => BuildQuote(block),
        MarkdownBlockKind.ListItem => BuildListItem(block),
        MarkdownBlockKind.CodeFence => BuildCodeFence(block),
        MarkdownBlockKind.Table => BuildTable(block),
        MarkdownBlockKind.HorizontalRule => BuildHorizontalRule(),
        _ => new Panel(),
    };

    private static Control BuildParagraph(MarkdownBlock block)
    {
        // Markdown soft breaks collapse to a space, just like a CommonMark renderer.
        var text = string.Join(' ', block.Lines).Trim();
        var tb = MakeText(text, fontSize: 14, lineHeight: 21);
        tb.Margin = new Thickness(0, 1, 0, 3);
        return tb;
    }

    private static Control BuildHeading(MarkdownBlock block)
    {
        var line = block.Lines.Count > 0 ? block.Lines[0] : string.Empty;
        line = Regex.Replace(line.Trim(), @"^#{1,6}\s+", string.Empty);
        line = Regex.Replace(line, @"\s+#+\s*$", string.Empty);

        var size = block.HeadingLevel switch
        {
            1 => 21,
            2 => 18,
            3 => 16,
            _ => 14.5,
        };

        var tb = MakeText(line, fontSize: size, lineHeight: size + 7, bold: true);
        tb.Margin = new Thickness(0, 8, 0, 4);
        return tb;
    }

    private static Control BuildQuote(MarkdownBlock block)
    {
        var text = string.Join(' ', block.Lines.Select(StripQuoteMarkers));
        var tb = MakeText(text, fontSize: 13.5, lineHeight: 20, italic: true, colorKey: "Brush.TextSecondary");

        var border = new Border
        {
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(10, 2, 0, 2),
            Margin = new Thickness(0, 2, 0, 4),
            Child = tb,
        };
        BindResource(border, Border.BorderBrushProperty, "Brush.Border");
        return border;
    }

    private static string StripQuoteMarkers(string line) =>
        Regex.Replace(line, @"^\s*(?:>\s?)+", string.Empty);

    private static Control BuildListItem(MarkdownBlock block)
    {
        var line = block.Lines.Count > 0 ? block.Lines[0] : string.Empty;
        var indent = line.TakeWhile(char.IsWhiteSpace).Count();
        var depth = Math.Min(3, indent / 2);

        string marker;
        string body;
        var muted = false;

        if (TaskRegex().Match(line) is { Success: true } task)
        {
            var done = task.Groups[2].Value is "x" or "X";
            marker = done ? "☑" : "☐";
            body = task.Groups[3].Value;
            muted = done;
        }
        else if (BulletRegex().Match(line) is { Success: true } bullet)
        {
            marker = depth switch { 0 => "•", 1 => "◦", _ => "▪" };
            body = bullet.Groups[3].Value;
        }
        else if (OrderedRegex().Match(line) is { Success: true } ordered)
        {
            marker = ordered.Groups[2].Value + ".";
            body = ordered.Groups[3].Value;
        }
        else
        {
            marker = "•";
            body = line;
        }

        var markerBlock = new TextBlock
        {
            Text = marker,
            FontSize = 13.5,
            LineHeight = 21,
            MinWidth = 18,
            VerticalAlignment = VerticalAlignment.Top,
        };
        BindResource(markerBlock, TextBlock.ForegroundProperty, "Brush.AccentCyan");

        var bodyBlock = MakeText(body, fontSize: 14, lineHeight: 21,
            colorKey: muted ? "Brush.TextMuted" : "Brush.Text");

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(depth * 14, 0, 0, 3),
        };
        Grid.SetColumn(markerBlock, 0);
        Grid.SetColumn(bodyBlock, 1);
        grid.Children.Add(markerBlock);
        grid.Children.Add(bodyBlock);
        return grid;
    }

    private static Control BuildCodeFence(MarkdownBlock block)
    {
        var stack = new StackPanel { Spacing = 4 };

        if (!string.IsNullOrEmpty(block.Language))
        {
            var label = new TextBlock { Text = block.Language, FontSize = 11 };
            BindResource(label, TextBlock.FontFamilyProperty, "Font.Mono");
            BindResource(label, TextBlock.ForegroundProperty, "Brush.TextMuted");
            stack.Children.Add(label);
        }

        var code = new SelectableTextBlock
        {
            Text = string.Join('\n', block.Lines),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            LineHeight = 18,
        };
        BindResource(code, TextBlock.FontFamilyProperty, "Font.Mono");
        BindResource(code, TextBlock.ForegroundProperty, "Brush.Text");
        stack.Children.Add(code);

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 4, 0, 6),
            Child = stack,
        };
        BindResource(border, Border.BackgroundProperty, "Brush.SurfaceAlt");
        return border;
    }

    private static Control BuildTable(MarkdownBlock block)
    {
        var rows = block.Lines.Select(ParseTableRow).ToList();
        if (rows.Count == 0)
            return new Panel();

        var columns = rows.Max(r => r.Count);
        var grid = new Grid();

        for (var c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (var r = 0; r < rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        var alignments = block.Alignments;

        for (var r = 0; r < rows.Count; r++)
        {
            var isHeader = block.HasHeader && r == 0;

            for (var c = 0; c < columns; c++)
            {
                var text = c < rows[r].Count ? rows[r][c] : string.Empty;
                var cells = MakeText(text, fontSize: 13, lineHeight: 19, bold: isHeader);
                cells.Margin = new Thickness(8, 5);
                cells.TextAlignment = (alignments is not null && c < alignments.Count ? alignments[c] : 0) switch
                {
                    1 => TextAlignment.Center,
                    2 => TextAlignment.Right,
                    _ => TextAlignment.Left,
                };

                var cellBorder = new Border
                {
                    BorderThickness = new Thickness(0, 0, 0, r < rows.Count - 1 ? 1 : 0),
                    Child = cells,
                };
                BindResource(cellBorder, Border.BorderBrushProperty, "Brush.BorderSoft");

                if (isHeader)
                    BindResource(cellBorder, Border.BackgroundProperty, "Brush.SurfaceAlt");

                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
        }

        var outer = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Margin = new Thickness(0, 4, 0, 6),
            Child = grid,
        };
        BindResource(outer, Border.BorderBrushProperty, "Brush.BorderSoft");
        return outer;
    }

    private static Control BuildHorizontalRule()
    {
        var line = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
        BindResource(line, Border.BackgroundProperty, "Brush.BorderSoft");
        return line;
    }

    private static List<string> ParseTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|'))
            trimmed = trimmed[..^1];

        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static SelectableTextBlock MakeText(
        string text,
        double fontSize,
        double lineHeight,
        bool bold = false,
        bool italic = false,
        string? colorKey = null)
    {
        var tb = new SelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = fontSize,
            LineHeight = lineHeight,
            Inlines = BuildInlines(text, bold, italic, colorKey),
        };
        BindResource(tb, TextBlock.ForegroundProperty, colorKey ?? "Brush.Text");
        return tb;
    }

    private static InlineCollection BuildInlines(
        string text, bool baseBold, bool baseItalic, string? colorKey)
    {
        var inlines = new InlineCollection();

        foreach (var item in MarkdownInline.Parse(text))
        {
            var run = new Run(item.Text);

            if (baseBold || item.Style.HasFlag(MarkdownInlineStyle.Bold))
                run.FontWeight = FontWeight.SemiBold;
            if (baseItalic || item.Style.HasFlag(MarkdownInlineStyle.Italic))
                run.FontStyle = FontStyle.Italic;
            if (item.Style.HasFlag(MarkdownInlineStyle.Strike))
                run.TextDecorations = TextDecorations.Strikethrough;

            if (item.Style.HasFlag(MarkdownInlineStyle.Code))
            {
                BindResource(run, TextElement.FontFamilyProperty, "Font.Mono");
                BindResource(run, TextElement.ForegroundProperty, "Brush.AccentCyan");
                BindResource(run, TextElement.BackgroundProperty, "Brush.SurfaceAlt");
            }
            else if (item.Style.HasFlag(MarkdownInlineStyle.Url))
            {
                BindResource(run, TextElement.ForegroundProperty, "Brush.TextMuted");
                run.TextDecorations = TextDecorations.Underline;
            }
            else if (colorKey is not null)
            {
                BindResource(run, TextElement.ForegroundProperty, colorKey);
            }

            inlines.Add(run);
        }

        return inlines;
    }

    private static void BindResource(AvaloniaObject target, AvaloniaProperty property, string key) =>
        target.Bind(property, new DynamicResourceExtension(key));

    [GeneratedRegex(@"^(\s*)[-*+]\s+\[([ xX])\]\s+(.+)$")]
    private static partial Regex TaskRegex();

    [GeneratedRegex(@"^(\s*)([-*+])\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(\s*)(\d+)[.)]\s+(.+)$")]
    private static partial Regex OrderedRegex();
}
