using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Dialogs;

namespace MatDriveDesktop.Pages;

/// <summary>
/// "Auswahl" (selective sync): the folder tree of the server (<see cref="FolderTree"/>, the same as in the setup) with a tri-state tick per folder – ticked: on this
/// computer, not ticked: only on the server, partly: some folders inside are not here – and the switch "Neue Ordner automatisch synchronisieren" below it. "Übernehmen"
/// saves the selection (SettingsService.SetSelection: the minimal set of excluded folders, or with the switch off of included folders); the next pass removes unchanged copies of folders no longer ticked and brings ticked ones. Before folders with files that are
/// not uploaded yet are deselected it asks (those files stay here, but are no longer synced).
/// </summary>
public sealed class SelectionPage : UserControl, IDrivePage
{
    private readonly FolderTree _tree = new();
    private readonly InfoBar _message = new();
    private readonly InfoBar _modeHint = new();
    private readonly TextBlock _empty = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false }.Themed("MatText.Muted");
    private readonly Button _applyButton = PageLayout.Primary("check", "Übernehmen");
    private readonly Border _card;
    private string? _loadedFor;

    public SelectionPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _card = new Border { Margin = new Thickness(0, 16, 0, 0), Child = _tree };
        _applyButton.Click += async (_, _) => await ApplyAsync();
        _tree.SelectionChanged += (_, _) =>
        {
            _message.Hide();
            UpdateApply();
        };
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = PageLayout.PageMargin,
                MaxWidth = 820,
                HorizontalAlignment = HorizontalAlignment.Left,
                Children =
                {
                    PageLayout.Header(new TextBlock { Text = "Auswahl" }.Themed("MatText.PageTitle"),
                        new TextBlock
                        {
                            Text = "Welche Ordner auf diesem Computer liegen. Ein Ordner ohne Haken bleibt nur auf dem Server – Platz gespart, im Browser weiter erreichbar; " +
                                   "ein gefülltes Kästchen heißt: nur ein Teil liegt hier. Was mit neuen Ordnern geschieht, sagt der Schalter unter dem Baum.",
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        }.Themed("MatText.Muted")),
                    _modeHint,
                    _message,
                    _empty,
                    _card,
                    new ActionBar { Margin = new Thickness(0, 16, 0, 0), Children = { _applyButton } },
                },
            },
        };
        Load();
    }

    public FolderTree Tree => _tree;

    public Button ApplyButton => _applyButton;

    public InfoBar Message => _message;

    /// <summary>Reads the stored selection again (switching to the page, F5) – unless ticks were changed and not applied yet.</summary>
    public void Refresh()
    {
        if (LoadKey() == _loadedFor && IsChanged)
        {
            ShowHints();
            LoadSizes();
            return;
        }

        Load();
    }

    /// <summary>What the tree shows: the account, its saved selection, the mode – when one of them changed, the tree is loaded again.</summary>
    private static string LoadKey()
    {
        var account = AccountService.Current;
        return $"{account.Key}|{account.SelectionMode}:{string.Join(',', account.Selection.FolderIds)}|{SyncService.IsFileProvider}|{SyncService.IsAppOnly}|{SyncService.SampleForSnapshots is not null}";
    }

    /// <summary>The ticks differ from what is saved.</summary>
    public bool IsChanged => !_tree.Value.Equals(AccountService.Current.Selection);

    private void Load()
    {
        var account = AccountService.Current;
        _loadedFor = LoadKey();
        ShowHints();
        if (SyncService.IsFileProvider || SyncService.IsAppOnly)
        {
            _tree.Clear();
            _card.IsVisible = _applyButton.IsVisible = false;
            _empty.IsVisible = false;
            return;
        }

        _card.IsVisible = _applyButton.IsVisible = true;
        if (!account.IsSignedIn || SyncService.FolderSource() is not { } source)
        {
            _tree.Clear();
            _card.IsVisible = false;
            _empty.Text = "Nach der Anmeldung stehen hier die Ordner deines Drives.";
            _empty.IsVisible = true;
            UpdateApply();
            return;
        }

        _empty.IsVisible = false;
        _tree.IsLocked = AccessPolicy.IsConfigurationLocked;
        LoadSizes();
        _ = _tree.LoadAsync(source, account.Selection);
        UpdateApply();
    }

    /// <summary>The sizes of the folders from the engine's mirror (read in the background: a big drive has many rows).</summary>
    private async void LoadSizes()
    {
        if (SyncService.SampleForSnapshots is not null)
        {
            _tree.Sizes = SyncService.FolderSizes();
            return;
        }

        try
        {
            _tree.Sizes = await Task.Run(SyncService.FolderSizes);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException)
        {
            Core.Infrastructure.Log.Info($"The sizes of the folders are not known: {exception.Message}");
        }
    }

    private void ShowHints()
    {
        if (SyncService.IsAppOnly)
        {
            _modeHint.Show("MatDrive ist nur in der App: es gibt keinen Ordner auf diesem Computer, der abgeglichen wird – also nichts auszuwählen. Die Auswahl " +
                           "gilt wieder, sobald MatDrive unter Einstellungen › Einbindung einen Ordner bekommt.", InfoSeverity.Info);
        }
        else if (SyncService.IsFileProvider)
        {
            // macOS File Provider: Finder decides what lies on this Mac – there is nothing to tick here
            _modeHint.Show("Im Finder entscheidest du selbst, was auf diesem Mac liegt: Rechtsklick › „Herunterladen“ hält eine Datei oder einen Ordner hier, " +
                           "„Download entfernen“ gibt den Platz wieder frei. Alle Ordner bleiben im Finder sichtbar, ihre Dateien kommen beim Öffnen.", InfoSeverity.Info);
        }
        else if (SyncService.LocalMode.Mode == LocalMode.OnDemand)
        {
            _modeHint.Show("Dateien bei Bedarf sind an: ausgewählte Ordner stehen im Explorer, ihre Dateien werden erst beim Öffnen geladen. " +
                           "Im Explorer hält „Immer auf diesem Gerät behalten“ einen Ordner hier, „Speicherplatz freigeben“ gibt ihn wieder frei.", InfoSeverity.Info);
        }
        else
        {
            _modeHint.Hide();
        }
    }

    private static string AppliedText(SyncSelection selection) => selection switch
    {
        { IsEverything: true } => "Alle Ordner liegen auf diesem Computer, auch neue.",
        { Mode: FolderSelectionMode.Exclude } => $"{Texts.Count(selection.FolderIds.Count, "Ordner bleibt", "Ordner bleiben")} nur auf dem Server; neue Ordner kommen dazu. " +
                                                 "Unveränderte Kopien hier werden entfernt.",
        _ => selection.FolderIds.Count == 0
            ? "Kein Ordner liegt auf diesem Computer, nur die Dateien direkt in MatDrive. Unveränderte Kopien hier werden entfernt."
            : $"Nur {Texts.Count(selection.FolderIds.Count, "ausgewählter Ordner", "ausgewählte Ordner")} {(selection.FolderIds.Count == 1 ? "liegt" : "liegen")} auf diesem Computer; neue Ordner daneben " +
              "bleiben auf dem Server. Unveränderte Kopien hier werden entfernt.",
    };

    private void UpdateApply() =>
        _applyButton.IsEnabled = AccountService.IsSignedIn && !AccessPolicy.IsConfigurationLocked && _card.IsVisible;

    /// <summary>
    /// Saves the minimal set of unticked folders. Folders that are newly unticked and hold files not uploaded yet: asked first – the engine keeps such files here
    /// (it removes only unchanged copies), but they are no longer synced.
    /// </summary>
    private async Task ApplyAsync()
    {
        var selection = _tree.Value;
        var unsynced = SyncService.UnsyncedLocalFiles(selection);
        if (unsynced.Count > 0)
        {
            var examples = string.Join(", ", unsynced.Take(3));
            var more = unsynced.Count > 3 ? $" und {unsynced.Count - 3} weitere" : "";
            var ask = $"{Texts.Count(unsynced.Count, "Datei ist", "Dateien sind")} in den abgewählten Ordnern noch nicht hochgeladen ({examples}{more}). Sie bleiben auf " +
                      "diesem Computer, werden aber nicht mehr abgeglichen – auf dem Server fehlen sie. Lieber erst warten, bis MatDrive aktuell ist?";
            if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Nicht hochgeladene Dateien", ask, "Trotzdem übernehmen"))
            {
                return;
            }
        }

        try
        {
            SettingsService.SetSelection(selection);
            _loadedFor = LoadKey();
            SyncService.Kick();
            _message.Show(AppliedText(selection), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }
}
