using Altlas.Gui.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Altlas.Gui.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _hooked;

    public MainWindow()
    {
        InitializeComponent();
        if (DataContext is MainViewModel vm)
            Hook(vm);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel m) Hook(m);
            else Unhook();
        };
        Opened += (_, _) => this.FindControl<TextBox>("ComposerBox")?.Focus();
        Closed += (_, _) => Unhook();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void Hook(MainViewModel vm)
    {
        // DataContextChanged can fire more than once (and with the same instance), so
        // drop the previous subscription first: without this, handlers accumulate and
        // every theme change or close request runs N times.
        Unhook();
        _hooked = vm;

        vm.ThemeChanged += ApplyTheme;
        vm.ScrollToEndRequested += ScrollToEnd;
        vm.FocusComposerRequested += FocusComposer;
        vm.CloseRequested += Close;
        ApplyTheme(vm.IsDark);

        var composer = this.FindControl<TextBox>("ComposerBox");
        if (composer is not null)
            composer.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
    }

    private void Unhook()
    {
        var composer = this.FindControl<TextBox>("ComposerBox");
        if (composer is not null)
            composer.RemoveHandler(KeyDownEvent, OnComposerKeyDown);

        if (_hooked is null)
            return;

        _hooked.ThemeChanged -= ApplyTheme;
        _hooked.ScrollToEndRequested -= ScrollToEnd;
        _hooked.FocusComposerRequested -= FocusComposer;
        _hooked.CloseRequested -= Close;
        _hooked = null;
    }

    // The palette lives in ThemeDictionaries, so switching RequestedThemeVariant is enough —
    // every DynamicResource Brush.* re-resolves for the active variant.
    private void ApplyTheme(bool dark)
        => RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        // While the slash popup is open, Tab / arrows navigate and Enter accepts it.
        if (vm.ShowCommandSuggestions)
        {
            switch (e.Key)
            {
                case Key.Tab:
                    e.Handled = true;
                    vm.AcceptSelectedCommand();
                    return;
                case Key.Up:
                    if (vm.MoveSelection(-1)) { e.Handled = true; return; }
                    break;
                case Key.Down:
                    if (vm.MoveSelection(1)) { e.Handled = true; return; }
                    break;
                case Key.Enter when !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                    e.Handled = true;
                    vm.AcceptSelectedCommand();
                    return;
                case Key.Escape:
                    e.Handled = true;
                    vm.InputText = string.Empty; // dismiss the popup and clear the partial command
                    return;
            }
        }

        // Enter sends; Shift+Enter inserts a newline.
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (vm.CanSendAsync)
            {
                e.Handled = true;
                _ = vm.SendCommand.ExecuteAsync(null);
            }
        }
        else if (e.Key == Key.Escape && vm.IsBusy)
        {
            e.Handled = true;
            vm.StopCommand.Execute(null);
        }
    }

    private void FocusComposer() => Dispatcher.UIThread.Post(
        () => this.FindControl<TextBox>("ComposerBox")?.Focus(), DispatcherPriority.Input);

    private void ScrollToEnd()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var scroll = this.FindControl<ScrollViewer>("ChatScroll");
            scroll?.ScrollToEnd();
        }, DispatcherPriority.Background);
    }
}
