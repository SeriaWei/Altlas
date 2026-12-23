using System.Text;
using Altlas.Ui;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace Altlas.Tui;

/// <summary>
/// Read-only, wheel-scrollable transcript panel. It holds every line printed above the live region
/// so the bottom input area never moves; the scrollbar and wheel only move this panel. Dragging
/// with the left button selects text and copies it to the clipboard when the button is released.
/// </summary>
public sealed class TranscriptView : View
{
    private const int WheelRows = 3;
    private static readonly Attribute SelectionAttribute = new(Color.Black, Color.Gray);

    private readonly List<StyledLine> _lines = [];
    private int _top;
    private bool _stickToBottom = true;
    private (int Line, int Col)? _anchor;
    private (int Line, int Col)? _cursor;
    private bool _dragging;

    public TranscriptView()
    {
        CanFocus = false;
    }

    /// <summary>Maximum value of the first visible line index.</summary>
    private int MaxTop => Math.Max(0, _lines.Count - Math.Max(1, Viewport.Height));

    /// <summary>The dragged range, ordered from start to end; null when nothing is selected.</summary>
    private (int StartLine, int StartCol, int EndLine, int EndCol)? Selection
    {
        get
        {
            if (_anchor is not { } a || _cursor is not { } b)
                return null;

            if (a.Line > b.Line || (a.Line == b.Line && a.Col > b.Col))
                (a, b) = (b, a);

            return a.Line == b.Line && a.Col == b.Col
                ? null
                : (a.Line, a.Col, b.Line, b.Col);
        }
    }

    /// <summary>Appends lines, following the bottom when the user has not scrolled up.</summary>
    public void Append(IEnumerable<StyledLine> lines)
    {
        var appended = false;
        foreach (var line in lines)
        {
            // Collapse runs of blank lines: streaming chunks often carry several newlines and
            // would otherwise open a large gap between a thinking block and the next output.
            if (IsBlank(line) && (_lines.Count == 0 || IsBlank(_lines[^1])))
                continue;

            _lines.Add(line);
            appended = true;
        }

        if (!appended)
            return;

        if (_stickToBottom)
            _top = MaxTop;

        SetNeedsDraw();
    }

    private static bool IsBlank(StyledLine line) => string.IsNullOrWhiteSpace(line.Text);

    /// <summary>Returns to following the bottom of the transcript.</summary>
    public void ScrollToBottom()
    {
        _stickToBottom = true;
        _top = MaxTop;
        SetNeedsDraw();
    }

    /// <summary>Moves by <paramref name="pages"/> viewport heights; PageUp/PageDown.</summary>
    public void ScrollPage(int pages)
    {
        var height = Math.Max(1, Viewport.Height - 1);
        ScrollBy(pages * height);
    }

    private void ScrollBy(int rows)
    {
        _top = Math.Clamp(_top + rows, 0, MaxTop);
        _stickToBottom = _top >= MaxTop;
        SetNeedsDraw();
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (mouse.Flags.HasFlag(MouseFlags.WheeledUp))
        {
            ScrollBy(-WheelRows);
            mouse.Handled = true;
            return true;
        }

        if (mouse.Flags.HasFlag(MouseFlags.WheeledDown))
        {
            ScrollBy(WheelRows);
            mouse.Handled = true;
            return true;
        }

        if (mouse.Flags.HasFlag(MouseFlags.LeftButtonPressed))
        {
            if (Hit(mouse) is not { } start)
                return false;

            _anchor = start;
            _cursor = start;
            _dragging = true;
            App?.Mouse.GrabMouse(this);
            SetNeedsDraw();
            mouse.Handled = true;
            return true;
        }

        if (_dragging && mouse.Flags.HasFlag(MouseFlags.LeftButtonReleased))
        {
            if (Hit(mouse) is { } end)
                _cursor = end;

            _dragging = false;
            App?.Mouse.UngrabMouse();
            CopySelection();
            SetNeedsDraw();
            mouse.Handled = true;
            return true;
        }

        if (_dragging &&
            (mouse.Flags.HasFlag(MouseFlags.PositionReport) || mouse.Flags.HasFlag(MouseFlags.LeftButtonPressed)))
        {
            if (Hit(mouse) is { } moved)
            {
                _cursor = moved;
                SetNeedsDraw();
            }

            mouse.Handled = true;
            return true;
        }

        return base.OnMouseEvent(mouse);
    }

    /// <summary>Maps a mouse position to a transcript line and display column.</summary>
    private (int Line, int Col)? Hit(Mouse mouse)
    {
        if (_lines.Count == 0 || mouse.Position is not { } point)
            return null;

        var row = Math.Clamp(point.Y, 0, Math.Max(0, Viewport.Height - 1));
        var line = Math.Clamp(_top + row, 0, _lines.Count - 1);
        var col = Math.Clamp(point.X, 0, DisplayWidth.Of(_lines[line].Text));
        return (line, col);
    }

    /// <summary>Copies the selection so releasing the button is enough to paste elsewhere.</summary>
    private void CopySelection()
    {
        var text = SelectedText();
        if (string.IsNullOrEmpty(text))
            return;

        try
        {
            App?.Clipboard?.TrySetClipboardData(text);
        }
        catch (Exception)
        {
            // Clipboard availability depends on the terminal; a failed copy must not break the UI.
        }
    }

    private string SelectedText()
    {
        if (Selection is not { } selection)
            return string.Empty;

        var builder = new StringBuilder();
        for (var line = selection.StartLine; line <= selection.EndLine; line++)
        {
            if (line > selection.StartLine)
                builder.Append('\n');

            var start = line == selection.StartLine ? selection.StartCol : 0;
            var end = line == selection.EndLine ? selection.EndCol : int.MaxValue;
            builder.Append(SliceColumns(_lines[line].Text, start, end).TrimEnd());
        }

        return builder.ToString();
    }

    /// <summary>Takes the runes whose display columns fall inside [startCol, endCol).</summary>
    private static string SliceColumns(string text, int startCol, int endCol)
    {
        if (string.IsNullOrEmpty(text) || startCol >= endCol)
            return string.Empty;

        var builder = new StringBuilder(text.Length);
        var col = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (col >= endCol)
                break;

            if (col >= startCol)
                builder.Append(rune.ToString());

            col += DisplayWidth.Of(rune);
        }

        return builder.ToString();
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var height = Viewport.Height;
        var width = Viewport.Width;
        if (height <= 0 || width <= 0)
            return false;

        _top = Math.Clamp(_top, 0, MaxTop);
        if (_stickToBottom)
            _top = MaxTop;

        var normal = new Attribute(Color.None, Color.None);
        var contentWidth = MaxTop > 0 ? width - 1 : width;
        for (var row = 0; row < height; row++)
        {
            SetAttribute(normal);
            var index = _top + row;
            if (index < _lines.Count)
                DrawLine(_lines[index], row, contentWidth, index);
        }

        DrawScrollBar(height, width);
        return true;
    }

    /// <summary>Display columns of <paramref name="lineIndex"/> that are selected, or (-1, -1).</summary>
    private (int Start, int End) SelectionOnLine(int lineIndex)
    {
        if (Selection is not { } selection)
            return (-1, -1);

        if (lineIndex < selection.StartLine || lineIndex > selection.EndLine)
            return (-1, -1);

        var start = lineIndex == selection.StartLine ? selection.StartCol : 0;
        var end = lineIndex == selection.EndLine ? selection.EndCol : int.MaxValue;
        return (start, end);
    }

    private void DrawLine(StyledLine line, int row, int width, int lineIndex)
    {
        var (selectionStart, selectionEnd) = SelectionOnLine(lineIndex);
        var col = 0;

        foreach (var span in line.Spans)
        {
            if (col >= width)
                return;

            var baseAttribute = TuiText.ToAttribute(span);
            var buffer = new StringBuilder(span.Text.Length);
            var bufferStart = col;
            var bufferSelected = false;
            var hasBuffer = false;

            // Advance by display columns, not UTF-16 units: CJK and emoji occupy two cells, so
            // counting characters shifts tables, code boxes and padding to the left.
            foreach (var rune in span.Text.EnumerateRunes())
            {
                var runeWidth = DisplayWidth.Of(rune);
                if (col + runeWidth > width)
                    break;

                var selected = selectionStart >= 0 && col >= selectionStart && col < selectionEnd;
                if (hasBuffer && selected != bufferSelected)
                {
                    Flush(baseAttribute, bufferStart, bufferSelected, buffer, row);
                    hasBuffer = false;
                }

                if (!hasBuffer)
                {
                    bufferStart = col;
                    bufferSelected = selected;
                    hasBuffer = true;
                }

                buffer.Append(rune.ToString());
                col += runeWidth;
            }

            if (hasBuffer)
                Flush(baseAttribute, bufferStart, bufferSelected, buffer, row);
        }
    }

    private void Flush(Attribute baseAttribute, int start, bool selected, StringBuilder buffer, int row)
    {
        if (buffer.Length == 0)
            return;

        SetAttribute(selected ? SelectionAttribute : baseAttribute);
        AddStr(start, row, buffer.ToString());
        buffer.Clear();
    }

    private void DrawScrollBar(int height, int width)
    {
        if (MaxTop <= 0 || width < 2)
            return;

        var column = width - 1;
        SetAttribute(new Attribute(Color.Gray, Color.None));
        for (var row = 0; row < height; row++)
            AddStr(column, row, "│");

        var thumb = Math.Max(1, (int)((long)height * height / _lines.Count));
        thumb = Math.Min(thumb, height);
        var top = (int)((long)_top * (height - thumb) / MaxTop);
        for (var row = 0; row < thumb; row++)
            AddStr(column, top + row, "█");
    }
}
