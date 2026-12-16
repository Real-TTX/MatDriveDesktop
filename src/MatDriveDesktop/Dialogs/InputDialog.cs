using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Dialogs;

/// <summary>
/// One name to enter ("Neuer Ordner", "Umbenennen"): the field, the primary button and "Abbrechen" (Esc). The button runs the action of the page; an error of the
/// business layer stays at the field (its <c>field</c> is <c>name</c>), the dialog closes only when the action went through.
/// </summary>
public sealed class InputDialog : MatWindow
{
    private readonly Func<string, Task> _accept;
    private readonly InfoBar _message = new();
    private bool _done;

    public InputDialog(string title, string label, string value, string confirmText, Func<string, Task> accept, string? hint = null)
    {
        _accept = accept;
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        Box = new TextBox { Text = value };
        Field = FormFields.Field(label, Box, "name", hint);
        ConfirmButton = PageLayout.Primary("check", confirmText);
        ConfirmButton.IsDefault = true;
        ConfirmButton.Click += async (_, _) => await AcceptAsync();
        var cancel = new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true };
        cancel.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children =
            {
                new TextBlock { Text = title, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 12) },
                _message,
                Field,
                new ActionBar { Margin = new Thickness(0, 14, 0, 0), Children = { ConfirmButton, cancel } },
            },
        };
        Opened += (_, _) =>
        {
            Box.Focus();
            // the name without its extension is selected: typing replaces it ("Bericht" of "Bericht.pdf")
            var stem = Path.GetExtension(value) is { Length: > 0 } extension && extension.Length < value.Length ? value.Length - extension.Length : value.Length;
            Box.SelectionStart = 0;
            Box.SelectionEnd = stem;
        };
        Box.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await AcceptAsync();
            }
        };
    }

    public TextBox Box { get; }

    public MatFormField Field { get; }

    public Button ConfirmButton { get; }

    /// <summary>The action went through (the dialog closed with it).</summary>
    public bool IsDone => _done;

    /// <summary>Shows the dialog in front of <paramref name="owner"/>; true when the action went through.</summary>
    public static async Task<bool> AskAsync(Window? owner, string title, string label, string value, string confirmText, Func<string, Task> accept, string? hint = null)
    {
        var dialog = new InputDialog(title, label, value, confirmText, accept, hint);
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
        }
        else
        {
            var closed = new TaskCompletionSource();
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Closed += (_, _) => closed.TrySetResult();
            dialog.Show();
            await closed.Task;
        }

        return dialog._done;
    }

    /// <summary>Runs the action with what is in the field (the button, Enter).</summary>
    public async Task AcceptAsync()
    {
        ConfirmButton.IsEnabled = false;
        try
        {
            Field.Error = null;
            _message.Hide();
            await _accept(Box.Text ?? "");
            _done = true;
            Close();
        }
        catch (BusinessException exception)
        {
            if (exception.Field is null || !FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            ConfirmButton.IsEnabled = true;
        }
    }
}
