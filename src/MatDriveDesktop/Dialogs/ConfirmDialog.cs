using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;
using MatDriveDesktop.Controls;

namespace MatDriveDesktop.Dialogs;

/// <summary>A yes/no question (clear the history, sign out). Buttons from positive to negative; Esc cancels.</summary>
public sealed class ConfirmDialog : MatWindow
{
    private readonly List<RadioButton> _choices = [];
    private bool _confirmed;

    private ConfirmDialog(string title, string message, string confirmText, bool isDestructive, bool hasCancel, IReadOnlyList<string>? choices = null, int chosen = 0)
    {
        Title = title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        var confirm = new Button
        {
            Content = new IconLabel { Icon = isDestructive ? "trash" : "check", Text = confirmText },
            IsDefault = !isDestructive,
            Theme = Ui.Theme(isDestructive ? "MatButton.Danger" : "MatButton.Primary"),
        };
        confirm.Click += (_, _) =>
        {
            _confirmed = true;
            Close();
        };

        var actions = new ActionBar { Children = { confirm } };
        if (hasCancel)
        {
            var cancel = new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true, IsDefault = isDestructive };
            cancel.Click += (_, _) => Close();
            actions.Children.Add(cancel);
        }

        var heading = new TextBlock { Text = title, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var text = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 22) }.Use(SelectableTextBlock.ForegroundProperty, "Mat.TextMuted");

        var body = new StackPanel { Margin = new Thickness(24, 22), Children = { heading, text } };
        if (choices is { Count: > 0 })
        {
            text.Margin = new Thickness(0, 0, 0, 12);
            var group = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 22) };
            for (var i = 0; i < choices.Count; i++)
            {
                var radio = new RadioButton { Content = choices[i], GroupName = "choice", IsChecked = i == chosen };
                Avalonia.Automation.AutomationProperties.SetName(radio, choices[i]);
                _choices.Add(radio);
                group.Children.Add(radio);
            }

            body.Children.Add(group);
        }

        body.Children.Add(actions);
        Content = body;
        Opened += (_, _) => (hasCancel && isDestructive ? actions.Children[1] : confirm).Focus();
    }

    /// <summary>Asks the question; true when the user confirmed.</summary>
    public static Task<bool> AskAsync(Window? owner, string title, string message, string confirmText, bool isDestructive = false) =>
        ShowAsync(new ConfirmDialog(title, message, confirmText, isDestructive, hasCancel: true), owner);

    /// <summary>The question with a choice (radio buttons, <paramref name="chosen"/> preset): the index chosen, or null when cancelled.</summary>
    public static async Task<int?> ChooseAsync(Window? owner, string title, string message, string confirmText, IReadOnlyList<string> choices, int chosen = 0)
    {
        var dialog = new ConfirmDialog(title, message, confirmText, isDestructive: false, hasCancel: true, choices, chosen);
        return await ShowAsync(dialog, owner) ? dialog._choices.FindIndex(c => c.IsChecked == true) : null;
    }

    /// <summary>A message with only an "OK" button.</summary>
    public static Task ShowMessageAsync(Window? owner, string title, string message) =>
        ShowAsync(new ConfirmDialog(title, message, "OK", isDestructive: false, hasCancel: false), owner);

    private static async Task<bool> ShowAsync(ConfirmDialog dialog, Window? owner)
    {
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
            return dialog._confirmed;
        }

        // No visible window (tray): an own window in the middle of the screen.
        var closed = new TaskCompletionSource();
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        dialog.ShowInTaskbar = true;
        dialog.Closed += (_, _) => closed.TrySetResult();
        dialog.Show();
        dialog.Activate();
        await closed.Task;
        return dialog._confirmed;
    }
}
