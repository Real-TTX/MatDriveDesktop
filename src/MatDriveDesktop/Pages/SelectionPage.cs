using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Pages;

/// <summary>
/// "Auswahl" (selective sync): the folders of the server with a tick each – a ticked folder is on this computer, an unticked one only on the server (with everything
/// in it). "Übernehmen" saves the choice (SettingsService.SetExcludedFolders); the next pass removes unchanged copies of folders no longer ticked and brings ticked ones.
/// </summary>
public sealed class SelectionPage : UserControl, IDrivePage
{
    private readonly StackPanel _folders = new() { Spacing = 2 };
    private readonly InfoBar _message = new();
    private readonly InfoBar _modeHint = new();
    private readonly TextBlock _empty = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false }.Themed("MatText.Muted");
    private readonly Button _applyButton = PageLayout.Primary("check", "Übernehmen");
    private readonly Button _allButton = PageLayout.Button("list-checks", "Alle auswählen");
    private readonly Dictionary<long, CheckBox> _boxes = [];
    private IReadOnlyList<RemoteFolder> _list = [];
    private bool _loading;

    private readonly Border _card;

    public SelectionPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _card = new Border { Margin = new Thickness(0, 16, 0, 0), Child = new StackPanel { Children = { _empty, _folders } } }.Themed("MatCard");
        _applyButton.Click += (_, _) => Apply();
        _allButton.Click += (_, _) =>
        {
            foreach (var box in _boxes.Values)
            {
                box.IsChecked = true;
            }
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
                            Text = "Welche Ordner auf diesem Computer liegen. Ein Ordner ohne Haken bleibt nur auf dem Server – Platz gespart, im Browser weiter erreichbar. " +
                                   "Dateien direkt in MatDrive sind immer hier.",
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        }.Themed("MatText.Muted")),
                    _modeHint,
                    _message,
                    _card,
                    new ActionBar { Margin = new Thickness(0, 16, 0, 0), Children = { _applyButton, _allButton } },
                },
            },
        };
        Load();
    }

    public IReadOnlyDictionary<long, CheckBox> Boxes => _boxes;

    public Button ApplyButton => _applyButton;

    public void Refresh() => Load();

    private void Load()
    {
        _loading = true;
        try
        {
            var account = AccountService.Current;
            var excluded = account.ExcludedFolderIds.ToHashSet();
            if (SyncService.IsFileProvider)
            {
                // macOS File Provider: Finder decides what lies on this Mac – there is nothing to tick here
                _modeHint.Show("Im Finder entscheidest du selbst, was auf diesem Mac liegt: Rechtsklick › „Herunterladen“ hält eine Datei oder einen Ordner hier, " +
                               "„Download entfernen“ gibt den Platz wieder frei. Alle Ordner bleiben im Finder sichtbar, ihre Dateien kommen beim Öffnen.", InfoSeverity.Info);
                _list = [];
                _folders.Children.Clear();
                _boxes.Clear();
                _card.IsVisible = _applyButton.IsVisible = _allButton.IsVisible = false;
                return;
            }

            _card.IsVisible = _applyButton.IsVisible = _allButton.IsVisible = true;

            if (SyncService.LocalMode.Mode == LocalMode.OnDemand)
            {
                _modeHint.Show("Dateien bei Bedarf sind an: ausgewählte Ordner stehen im Explorer, ihre Dateien werden erst beim Öffnen geladen. " +
                               "Im Explorer hält „Immer auf diesem Gerät behalten“ einen Ordner hier, „Speicherplatz freigeben“ gibt ihn wieder frei.", InfoSeverity.Info);
            }
            else
            {
                _modeHint.Hide();
            }
            _list = SyncService.RemoteFolders();
            _folders.Children.Clear();
            _boxes.Clear();
            foreach (var folder in _list)
            {
                var depth = SyncPath.Depth(folder.Path);
                var box = new CheckBox
                {
                    Content = new IconLabel { Icon = "folder", Text = folder.Name },
                    IsChecked = !excluded.Contains(folder.Id),
                    Margin = new Thickness(depth * 22, 2, 0, 2),
                };
                Avalonia.Automation.AutomationProperties.SetName(box, folder.Path);
                box.IsCheckedChanged += (_, _) =>
                {
                    if (!_loading)
                    {
                        UpdateEnabled();
                    }
                };
                _boxes[folder.Id] = box;
                _folders.Children.Add(box);
            }

            _empty.IsVisible = _list.Count == 0;
            _empty.Text = account.IsSignedIn
                ? "Noch keine Ordner auf dem Server – oder der erste Abgleich läuft noch."
                : "Nach der Anmeldung stehen hier die Ordner deines Drives.";
            var locked = AccessPolicy.IsConfigurationLocked;
            _applyButton.IsEnabled = _allButton.IsEnabled = account.IsSignedIn && _list.Count > 0 && !locked;
            UpdateEnabled();
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>A folder below an unticked one is off too (and cannot be ticked on its own).</summary>
    private void UpdateEnabled()
    {
        var byId = _list.ToDictionary(f => f.Id);
        foreach (var folder in _list)
        {
            var parentOff = false;
            for (var parent = folder.ParentId; parent is { } id && byId.TryGetValue(id, out var above); parent = above.ParentId)
            {
                if (_boxes[id].IsChecked != true)
                {
                    parentOff = true;
                    break;
                }
            }

            _boxes[folder.Id].IsEnabled = !parentOff && !AccessPolicy.IsConfigurationLocked;
            _boxes[folder.Id].Opacity = parentOff ? 0.5 : 1;
        }
    }

    /// <summary>Saves the unticked folders whose folder above is ticked (what lies below an unticked folder is excluded with it).</summary>
    private void Apply()
    {
        try
        {
            var byId = _list.ToDictionary(f => f.Id);
            var excluded = _list.Where(f => _boxes[f.Id].IsChecked != true && !IsBelowUnticked(f, byId))
                .Select(f => f.Id).ToList();
            SettingsService.SetExcludedFolders(excluded);
            SyncService.Kick();
            _message.Show(excluded.Count == 0
                ? "Alle Ordner liegen auf diesem Computer."
                : $"{Texts.Count(excluded.Count, "Ordner bleibt", "Ordner bleiben")} nur auf dem Server. Unveränderte Kopien hier werden entfernt.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private bool IsBelowUnticked(RemoteFolder folder, Dictionary<long, RemoteFolder> byId)
    {
        for (var parent = folder.ParentId; parent is { } id && byId.TryGetValue(id, out var above); parent = above.ParentId)
        {
            if (_boxes[id].IsChecked != true)
            {
                return true;
            }
        }

        return false;
    }
}
