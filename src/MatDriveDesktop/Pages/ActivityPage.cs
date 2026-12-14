using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Platform;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Pages;

/// <summary>
/// "Aktivität": what the sync did since MatDrive started – downloaded, uploaded, moved, deleted here or there, conflict copies – and what failed (with the reason). The
/// toolbar above (search, filter, sort), the actions below (Im Ordner zeigen, Jetzt abgleichen). Live while the page is open.
/// </summary>
public sealed class ActivityPage : UserControl, IDrivePage
{
    private static readonly string[] Filters = ["Alle", "Übertragungen", "Gelöscht", "Konflikte", "Fehler"];
    private static readonly string[] Sorts = ["Neueste zuerst", "Älteste zuerst", "Nach Name"];

    private readonly ListToolbar _toolbar = new("Aktivität durchsuchen", Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _revealButton = PageLayout.Primary("folder-open", "Im Ordner zeigen");
    private readonly Button _syncButton = PageLayout.Button("refresh", "Jetzt abgleichen");
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(400) };

    public ActivityPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Datei oder Ordner", new GridLength(3, GridUnitType.Star), row => Cell((ActivityEntry)row)),
            new TableColumn("Was", new GridLength(170), row => DataTable.Badge(Texts.ActivityWord(((ActivityEntry)row).Kind))),
            new TableColumn("Zeit", new GridLength(130), row => DataTable.Text(Ui.FormatTime(((ActivityEntry)row).Time), muted: true), HorizontalAlignment.Right),
        ], "Aktivität")
        {
            EmptyText = "Noch nichts geschehen. Sobald Dateien zwischen diesem Computer und dem Server wandern, stehen sie hier – Fehler mit dem Grund.",
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => Reveal((ActivityEntry)row);
        _toolbar.Changed += (_, _) => Load();
        _revealButton.Click += (_, _) =>
        {
            if (_table.SelectedItem is ActivityEntry entry)
            {
                Reveal(entry);
            }
        };
        _syncButton.Click += (_, _) => SyncService.Kick();
        _refresh.Tick += (_, _) =>
        {
            _refresh.Stop();
            Load();
        };
        SyncService.ActivityAdded += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
            {
                _refresh.Start();
            }
        });
        Content = PageLayout.List("Aktivität",
            "Was zwischen diesem Computer und dem Server hin- und herging, seit MatDrive läuft – und was nicht geklappt hat. Gelöschtes liegt im Papierkorb: auf dem " +
            "Server oder hier im Papierkorb des Systems.",
            _toolbar, _message, _table, new ActionBar { Children = { _revealButton, _syncButton } }, _count);
        Load();
    }

    public ListToolbar Toolbar => _toolbar;

    public DataTable Table => _table;

    public void Refresh() => Load();

    private void Load()
    {
        var all = SyncService.Activity;
        IEnumerable<ActivityEntry> rows = all.Where(entry => _toolbar.FilterIndex switch
        {
            1 => entry.Kind is ActivityKind.Downloaded or ActivityKind.Uploaded or ActivityKind.Created or ActivityKind.Moved,
            2 => entry.Kind is ActivityKind.DeletedHere or ActivityKind.DeletedThere,
            3 => entry.Kind == ActivityKind.Conflict,
            4 => entry.IsError,
            _ => true,
        }).Where(entry => _toolbar.Matches(entry.Path, entry.Message));
        rows = _toolbar.SortIndex switch
        {
            1 => rows.Reverse(),
            2 => rows.OrderBy(entry => entry.Path, StringComparer.CurrentCultureIgnoreCase),
            _ => rows,
        };
        var list = rows.ToList();
        _table.Items = list.Cast<object>().ToList();
        _count.Text = list.Count == all.Count ? Texts.Count(all.Count, "Eintrag", "Einträge") : $"{list.Count} von {all.Count}";
        var errors = all.Count(entry => entry.IsError);
        if (errors > 0 && SyncService.Status.ErrorCount > 0)
        {
            _message.Show($"{Texts.Count(SyncService.Status.ErrorCount, "Element wird", "Elemente werden")} gerade nicht abgeglichen – der Grund steht bei jedem Eintrag.",
                InfoSeverity.Warning);
        }
        else
        {
            _message.Hide();
        }

        UpdateActions();
    }

    private void UpdateActions()
    {
        _revealButton.IsEnabled = _table.SelectedItem is ActivityEntry { Path.Length: > 0 };
        _syncButton.IsEnabled = SyncService.Engine is not null || SyncService.IsFileProvider;
    }

    private static Control Cell(ActivityEntry entry)
    {
        var name = entry.Path.Length > 0 ? SyncPath.Name(entry.Path) : "MatDrive";
        var lines = DataTable.TwoLines(name, entry.Path.Length > 0 && entry.Path != name ? $"{entry.Message} · {entry.Path}" : entry.Message, Texts.ActivityIcon(entry.Kind));
        if (lines.Children.FirstOrDefault() is Grid { Children: [MatIcon icon, ..] })
        {
            icon.Use(MatIcon.ForegroundProperty, Texts.ActivityToken(entry.Kind));
        }

        return lines;
    }

    private static void Reveal(ActivityEntry entry)
    {
        if (entry.Path.Length == 0)
        {
            return;
        }

        var full = SyncPath.Full(SyncService.Folder, entry.Path);
        if (File.Exists(full) || Directory.Exists(full))
        {
            FileSystemActions.Reveal(full);
        }
        else if (Path.GetDirectoryName(full) is { } folder && Directory.Exists(folder))
        {
            Ui.OpenExternal(folder);
        }
    }
}
