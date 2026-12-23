using System.Globalization;
using Altlas.Gui.Models;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Altlas.Gui.Converters;

/// <summary>Resolves a themed brush by resource key so converters follow light/dark swaps.</summary>
internal static class ThemeBrush
{
    public static IBrush Get(string key, string fallback = "#888888")
    {
        if (Avalonia.Application.Current is { } app
            && app.TryGetResource(key, app.ActualThemeVariant, out var res) && res is IBrush b)
            return b;
        return new SolidColorBrush(Color.Parse(fallback));
    }
}

/// <summary>ToolCallState -> accent/status brush.</summary>
public sealed class ToolStateBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ToolCallState.Success => ThemeBrush.Get("Brush.Success", "#4ADE80"),
        ToolCallState.Error => ThemeBrush.Get("Brush.Error", "#F87171"),
        _ => ThemeBrush.Get("Brush.AccentCyan", "#33D6E6"),
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>SystemNoticeKind -> status brush.</summary>
public sealed class NoticeBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        SystemNoticeKind.Success => ThemeBrush.Get("Brush.Success", "#4ADE80"),
        SystemNoticeKind.Error => ThemeBrush.Get("Brush.Error", "#F87171"),
        SystemNoticeKind.Warning => ThemeBrush.Get("Brush.Warning", "#FBBF24"),
        _ => ThemeBrush.Get("Brush.TextSecondary", "#9BA7BE"),
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Focus flag -> ring brush: accent while the editor is focused, hairline otherwise.
/// </summary>
public sealed class FocusRingBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true
            ? ThemeBrush.Get("Brush.Accent", "#5B8CFF")
            : ThemeBrush.Get("Brush.Border", "#28303F");

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>SystemNoticeKind -> a compact leading glyph.</summary>
public sealed class NoticeGlyphConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        SystemNoticeKind.Success => "✓",
        SystemNoticeKind.Error => "✕",
        SystemNoticeKind.Warning => "⚠",
        _ => "ℹ",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>ToolCallState -> a single status glyph for the card header.</summary>
public sealed class ToolStateGlyphConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ToolCallState.Success => "✓",
        ToolCallState.Error => "✗",
        _ => "◌",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool -> IsVisible (parameter "invert" flips it).</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value is true;
        if (parameter is string s && s.Equals("invert", StringComparison.OrdinalIgnoreCase))
            b = !b;
        return b;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// int collection count -> IsVisible. ConverterParameter "zero" shows when count == 0,
/// otherwise (default) shows when count > 0.
/// </summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = value is int i ? i : 0;
        var wantZero = parameter is string s && s.Equals("zero", StringComparison.OrdinalIgnoreCase);
        return wantZero ? count == 0 : count > 0;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>string -> IsVisible. Default shows when non-empty; "invert" shows when empty/null.</summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var empty = string.IsNullOrEmpty(value as string);
        var invert = parameter is string s && s.Equals("invert", StringComparison.OrdinalIgnoreCase);
        return invert ? empty : !empty;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool -> FontWeight (true = SemiBold, false = Normal).</summary>
public sealed class BoolToFontWeightConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? FontWeight.SemiBold : FontWeight.Normal;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// bool -> themed brush. True resolves the brush named by ConverterParameter (e.g.
/// "Brush.SurfaceAlt"); false returns transparent. Follows light/dark via DynamicResource.
/// </summary>
public sealed class BoolToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true && parameter is string key
            ? ThemeBrush.Get(key, "#1B2130")
            : Brushes.Transparent;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool -> opacity, so a finished item reads as done without a second control.</summary>
public sealed class BoolToOpacityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? 0.55 : 1.0;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
