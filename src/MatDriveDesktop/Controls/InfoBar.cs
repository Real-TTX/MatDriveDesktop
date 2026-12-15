using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;

namespace MatDriveDesktop.Controls;

public enum InfoSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>
/// A message in a tinted box with an icon (results, hints, errors without a field), like MatUi's alert (mat-alert): the
/// tint of the state behind it, the icon in the text colour of the state, the message in the text colour, optionally one action at the right
/// ("Rückgängig"). Hidden until shown.
/// </summary>
public sealed class InfoBar : Border
{
    private readonly MatIcon _icon = new() { Size = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0) };
    private readonly SelectableTextBlock _text = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _action = new() { IsVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, -4, 0, -4) };
    private Action? _onAction;

    public InfoBar()
    {
        IsVisible = false;
        this.Use(CornerRadiusProperty, "Mat.Radius");
        Padding = new Thickness(MatTokens.Size.Space4, MatTokens.Size.Space3);
        Margin = new Thickness(0, 0, 0, 12);
        _text.Use(SelectableTextBlock.ForegroundProperty, "Mat.Text");
        _action.Themed("MatButton.Link");
        _action.Click += (_, _) =>
        {
            var action = _onAction;
            Hide();
            action?.Invoke();
        };
        var dock = new DockPanel();
        DockPanel.SetDock(_icon, Dock.Left);
        dock.Children.Add(_icon);
        DockPanel.SetDock(_action, Dock.Right);
        dock.Children.Add(_action);
        dock.Children.Add(_text);
        Child = dock;
    }

    /// <summary>The message shown (tests).</summary>
    public string? Text => _text.Text;

    /// <summary>The action at the right ("Rückgängig"; tests click it), visible only with a message that has one.</summary>
    public Button ActionButton => _action;

    public void Show(string message, InfoSeverity severity) => Show(message, severity, null, null);

    /// <summary>A message with one action at the right (<paramref name="actionText"/>, e.g. "Rückgängig"); a click hides the message and runs it.</summary>
    public void Show(string message, InfoSeverity severity, string? actionText, Action? action)
    {
        var (state, icon) = severity switch
        {
            InfoSeverity.Success => ("Success", "check-circle"),
            InfoSeverity.Warning => ("Warning", "alert"),
            InfoSeverity.Error => ("Danger", "x-circle"),
            _ => ("Info", "info"),
        };
        this.Use(BackgroundProperty, $"Mat.{state}Bg");
        _icon.Use(MatIcon.ForegroundProperty, $"Mat.{state}Text");
        _icon.Icon = icon;
        _text.Text = message;
        _onAction = action;
        _action.Content = actionText;
        _action.IsVisible = actionText is not null && action is not null;
        IsVisible = true;
    }

    public void Hide()
    {
        IsVisible = false;
        _onAction = null;
        _action.IsVisible = false;
    }
}
