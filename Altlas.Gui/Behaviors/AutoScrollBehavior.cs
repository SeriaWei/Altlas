using Avalonia;
using Avalonia.Controls;

namespace Altlas.Gui.Behaviors;

/// <summary>
/// Attached behavior that scrolls an element into view whenever <see cref="IsActive"/>
/// becomes true. Used by the slash-command popup so the keyboard-highlighted row is always
/// visible when arrowing through a long list.
/// </summary>
public static class AutoScrollBehavior
{
    public static readonly AttachedProperty<bool> IsActiveProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsActive", typeof(AutoScrollBehavior));

    public static void SetIsActive(Control element, bool value) => element.SetValue(IsActiveProperty, value);

    public static bool GetIsActive(Control element) => element.GetValue(IsActiveProperty);

    static AutoScrollBehavior()
    {
        IsActiveProperty.Changed.AddClassHandler<Control>((control, e) =>
        {
            if (e.NewValue is true)
                control.BringIntoView();
        });
    }
}
