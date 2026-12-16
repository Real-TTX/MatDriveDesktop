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
    private static string[] Filters => [T("Alle", "All"), T("Übertragungen", "Transfers"), T("Gelöscht", "Deleted"), T("Konflikte", "Conflicts"), T("Fehler", "Errors")];
    private static string[] Sorts => [T("Neueste zuerst", "Newest first"), T("Älteste zuerst", "Oldest first"), T("Nach Name", "By name")];

    private readonly ListToolbar _toolbar = new(T("Aktivität durchsuchen", "Search activity"), Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _revealButton = PageLayout.Primary("folder-open", T("Im Ordner zeigen", "Show in folder"));
    private readonly Button _syncButton = PageLayout.Button("refresh", T("Jetzt abgleichen", "Sync now"));
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(400) };

    public ActivityPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Datei oder Ordner", "File or folder"), new GridLength(3, GridUnitType.Star), row => Cell((ActivityEntry)row)),
            new TableColumn(T("Was", "What"), new GridLength(170), row => DataTable.Badge(Texts.ActivityWord(((ActivityEntry)row).Kind))),
            new TableColumn(T("Zeit", "Time"), new GridLength(130), row => DataTable.Text(Ui.FormatTime(((ActivityEntry)row).Time), muted: true), HorizontalAlignment.Right),
        ], T("Aktivität", "Activity"))
        {
            EmptyText = T("Noch nichts geschehen. Sobald Dateien zwischen diesem Computer und dem Server wandern, stehen sie hier – Fehler mit dem Grund.",
                "Nothing has happened yet. As soon as files move between this computer and the server, they show here – errors with the reason."),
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
        Content = PageLayout.List(T("Aktivität", "Activity"),
            T("Was zwischen diesem Computer und dem Server hin- und herging, seit MatDrive läuft – und was nicht geklappt hat. Gelöschtes liegt im Papierkorb: auf dem " +
              "Server oder hier im Papierkorb des Systems.",
              "What went back and forth between this computer and the server since MatDrive started – and what didn’t work. Deleted items are in the trash: on the " +
              "server or here in the system’s trash."),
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
        _count.Text = list.Count == all.Count
            ? all.Count == 1 ? T("1 Eintrag", "1 entry") : F("{0} Einträge", "{0} entries", all.Count)
            : F("{0} von {1}", "{0} of {1}", list.Count, all.Count);
        var errors = all.Count(entry => entry.IsError);
        if (errors > 0 && SyncService.Status.ErrorCount > 0)
        {
            var failing = SyncService.Status.ErrorCount;
            _message.Show(failing == 1
                    ? T("1 Element wird gerade nicht abgeglichen – der Grund steht bei jedem Eintrag.", "1 item isn’t being synced right now – each entry shows the reason.")
                    : F("{0} Elemente werden gerade nicht abgeglichen – der Grund steht bei jedem Eintrag.", "{0} items aren’t being synced right now – each entry shows the reason.", failing),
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
