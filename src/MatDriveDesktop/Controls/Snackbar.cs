using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;

namespace MatDriveDesktop.Controls;

/// <summary>
/// The result of an action floating over the foot of a list (above the buttons) – "2 Elemente nach „Projekte“ verschoben. Rückgängig" – so the list does not move
/// when it comes or goes (an <see cref="InfoBar"/> above the list pushes the rows down under the pointer). The tint and icon of its state as in the InfoBar, on a
/// card of the surface with a strong hairline; one action at the right ("Rückgängig", clickable while it is shown), a close button; it fades after
/// <see cref="Duration"/> (8 s; not while the pointer rests on it). Only MatDesktop's tokens.
/// </summary>
public sealed class Snackbar : Border
{
    private readonly Border _tint = new();
    private readonly MatIcon _icon = new() { Size = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _action = new() { IsVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
    private readonly Button _close = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, -6, 0), Width = 26, Height = 26, MinHeight = 0, Padding = new Thickness(0) };
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _fade = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private Action? _onAction;

    public Snackbar()
    {
        IsVisible = false;
        Opacity = 0;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        MaxWidth = 620;
        Margin = new Thickness(16, 0, 16, 14);
        BorderThickness = new Thickness(1);
        this.Use(BackgroundProperty, "Mat.Surface").Use(BorderBrushProperty, "Mat.BorderStrong").Use(CornerRadiusProperty, "Mat.RadiusLg");
        _tint.Use(CornerRadiusProperty, "Mat.RadiusLg");
        _tint.Padding = new Thickness(MatTokens.Size.Space4, MatTokens.Size.Space2);
        _text.Use(TextBlock.ForegroundProperty, "Mat.Text");
        _action.Themed("MatButton.Link");
        _close.Themed("MatButton.Icon");
        _close.Content = new MatIcon { Icon = "x", Size = 14 };
        AutomationProperties.SetName(_close, T("Schließen", "Close"));
        ToolTip.SetTip(_close, T("Schließen", "Close"));
        Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) }];
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);

        _action.Click += (_, _) =>
        {
            var action = _onAction;
            Hide();
            action?.Invoke();
        };
        _close.Click += (_, _) => Hide();
        _timer.Tick += (_, _) => FadeOut();
        _fade.Tick += (_, _) =>
        {
            _fade.Stop();
            IsVisible = false;
        };
        PointerEntered += (_, _) => _timer.Stop();
        PointerExited += (_, _) =>
        {
            if (IsShown)
            {
                _timer.Interval = TimeSpan.FromSeconds(3);
                _timer.Start();
            }
        };

        var dock = new DockPanel();
        DockPanel.SetDock(_icon, Dock.Left);
        dock.Children.Add(_icon);
        DockPanel.SetDock(_close, Dock.Right);
        dock.Children.Add(_close);
        DockPanel.SetDock(_action, Dock.Right);
        dock.Children.Add(_action);
        dock.Children.Add(_text);
        _tint.Child = dock;
        Child = _tint;
    }

    /// <summary>How long a message stays (8 s).</summary>
    public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>The message shown (tests), or null.</summary>
    public string? Text => IsShown ? _text.Text : null;

    /// <summary>A message is shown (not fading out).</summary>
    public bool IsShown => IsVisible && !_fade.IsEnabled;

    /// <summary>The action at the right ("Rückgängig"; tests click it), visible only with a message that has one.</summary>
    public Button ActionButton => _action;

    public Button CloseButton => _close;

    public void Show(string message, InfoSeverity severity) => Show(message, severity, null, null);

    /// <summary>A message with one action at the right (<paramref name="actionText"/>); a click hides the message and runs it.</summary>
    public void Show(string message, InfoSeverity severity, string? actionText, Action? action)
    {
        var (state, icon) = severity switch
        {
            InfoSeverity.Success => ("Success", "check-circle"),
            InfoSeverity.Warning => ("Warning", "alert"),
            InfoSeverity.Error => ("Danger", "x-circle"),
            _ => ("Info", "info"),
        };
        _tint.Use(BackgroundProperty, $"Mat.{state}Bg");
        _icon.Use(MatIcon.ForegroundProperty, $"Mat.{state}Text");
        _icon.Icon = icon;
        _text.Text = message;
        _onAction = action;
        _action.Content = actionText;
        _action.IsVisible = actionText is not null && action is not null;
        _fade.Stop();
        IsVisible = true;
        Opacity = 1;
        _timer.Stop();
        _timer.Interval = Duration;
        _timer.Start();
    }

    /// <summary>Gone at once (another place, a drag over the list, the close button).</summary>
    public void Hide()
    {
        _timer.Stop();
        _fade.Stop();
        _onAction = null;
        _action.IsVisible = false;
        Opacity = 0;
        IsVisible = false;
    }

    private void FadeOut()
    {
        _timer.Stop();
        _onAction = null;
        Opacity = 0;
        _fade.Start();
    }
}
