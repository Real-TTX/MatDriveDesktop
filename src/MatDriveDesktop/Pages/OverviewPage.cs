using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Pages;

/// <summary>
/// "Übersicht": the state of the sync (a word, what is on its way), the space used of the account, the account and the folder – and the question of the mass-delete
/// guard when it waits. Not signed in: the way to the sign-in. Actions below: MatDrive-Ordner öffnen, Im Browser öffnen, Jetzt abgleichen, Pausieren / Fortsetzen.
/// </summary>
public sealed class OverviewPage : UserControl, IDrivePage
{
    private const int TransfersShown = 6;

    private readonly StatTile _stateTile = new("activity", T("Status", "Status"));
    private readonly StatTile _spaceTile = new("hard-drive", T("Speicherplatz", "Storage"));
    private readonly StatTile _accountTile = new("user", T("Konto", "Account"));
    private readonly StatTile _folderTile = new("folder", T("Ordner", "Folder"));
    private readonly ProgressBar _spaceBar = new ProgressBar { Maximum = 1, Height = 6, MinHeight = 6 }.Themed("MatProgress");
    private readonly InfoBar _message = new();
    private readonly Border _massDelete = new Border { IsVisible = false, Margin = new Thickness(0, 0, 0, 14) }.Themed("MatCard");
    private readonly TextBlock _massDeleteText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _signIn = new Border { IsVisible = false, Margin = new Thickness(0, 0, 0, 14) }.Themed("MatCard");
    private readonly Border _finder = new Border { IsVisible = false, Margin = new Thickness(0, 0, 0, 14) }.Themed("MatCard");
    private readonly Border _setup = new Border { IsVisible = false, Margin = new Thickness(0, 0, 0, 14) }.Themed("MatCard");
    private readonly StackPanel _transfers = new() { Spacing = 8 };
    private readonly StackPanel _recent = new() { Spacing = 6 };
    private readonly TextBlock _transfersTitle = new TextBlock { Text = T("Gerade unterwegs", "In progress"), Margin = new Thickness(0, 18, 0, 8) }.Themed("MatText.SectionTitle");
    private readonly TextBlock _recentTitle = new TextBlock { Text = T("Zuletzt geändert", "Recently changed"), Margin = new Thickness(0, 18, 0, 8) }.Themed("MatText.SectionTitle");
    private readonly Button _openFolderButton = PageLayout.Primary("folder-open", T("MatDrive-Ordner öffnen", "Open MatDrive folder"));
    private readonly Button _browserButton = PageLayout.Button("globe", T("Im Browser öffnen", "Open in browser"));
    private readonly Button _syncButton = PageLayout.Button("refresh", T("Jetzt abgleichen", "Sync now"));
    private readonly Button _pauseButton = PageLayout.Button("pause", T("Pausieren", "Pause"));
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly TextBlock _subtitle = new TextBlock { Text = Subtitle, TextWrapping = TextWrapping.Wrap }.Themed("MatText.Muted");

    private static string Subtitle => T("Dein MatDrive als Ordner auf diesem Computer – was hier geändert wird, ist gleich auf dem Server, und umgekehrt.",
        "Your MatDrive as a folder on this computer – what changes here changes on the server too, and the other way round.");

    public OverviewPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _spaceTile.Extra = _spaceBar;
        BuildMassDelete();
        BuildSignIn();
        BuildFinder();
        BuildSetup();
        _openFolderButton.Click += (_, _) => OpenFolder();
        _browserButton.Click += (_, _) => Ui.OpenExternal(AccountService.WebAddress(AccountService.Current));
        _syncButton.Click += (_, _) => SyncService.Kick();
        _pauseButton.Click += (_, _) =>
        {
            if (SyncService.IsPaused)
            {
                SyncService.Resume();
            }
            else
            {
                SyncService.Pause(TimeSpan.FromMinutes(30));
            }
        };

        var tiles = new TilePanel { MinTileWidth = 220, Children = { _stateTile, _spaceTile, _accountTile, _folderTile } };
        var body = new StackPanel
        {
            Margin = new Thickness(0, 16, 0, 0),
            Children =
            {
                _message, _signIn, _setup, _finder, _massDelete, tiles, _transfersTitle, _transfers, _recentTitle, _recent,
                new ActionBar { Margin = new Thickness(0, 22, 0, 0), Children = { _openFolderButton, _browserButton, _syncButton, _pauseButton } },
            },
        };
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = PageLayout.PageMargin,
                MaxWidth = 1000,
                HorizontalAlignment = HorizontalAlignment.Left,
                Children =
                {
                    PageLayout.Header(new TextBlock { Text = T("Übersicht", "Overview") }.Themed("MatText.PageTitle"),
                        _subtitle),
                    body,
                },
            },
        };

        _refresh.Tick += (_, _) =>
        {
            _refresh.Stop();
            Load();
        };
        SyncService.StatusChanged += (_, _) => Dispatcher.UIThread.Post(Soon);
        SyncService.ActivityAdded += (_, _) => Dispatcher.UIThread.Post(Soon);
        SettingsService.Changed += (_, _) => Dispatcher.UIThread.Post(Soon);
        Load();
    }

    public StatTile StateTile => _stateTile;

    public StatTile SpaceTile => _spaceTile;

    public Border MassDeleteCard => _massDelete;

    public Border SignInCard => _signIn;

    /// <summary>Signed in, the setup not done: "Einrichtung fortsetzen".</summary>
    public Border SetupCard => _setup;

    /// <summary>macOS: the File Provider is switched off – how to turn it on.</summary>
    public Border FinderCard => _finder;

    public Button PauseButton => _pauseButton;

    public void Refresh() => Load();

    private void Soon()
    {
        if (!_refresh.IsEnabled)
        {
            _refresh.Start();
        }
    }

    private void Load()
    {
        var account = AccountService.Current;
        var status = SyncService.Status;
        var setupRequired = SetupService.IsRequired(account);
        var paused = SyncService.IsPaused && account.IsSignedIn && !setupRequired;
        var state = paused ? SyncState.Paused : status.State;
        _signIn.IsVisible = !account.IsSignedIn || account.IsExpired;
        _finder.IsVisible = account.IsSignedIn && SyncService.FinderNeedsEnabling;
        _setup.IsVisible = setupRequired;

        var appOnly = SyncService.IsAppOnly && account.IsSignedIn && !setupRequired;
        _stateTile.Value = appOnly && state == SyncState.UpToDate ? T("Nur in der App", "Only in the app") : Texts.StateWord(state);
        _stateTile.SetDetail(paused ? SyncService.PausedMessage() : appOnly ? status.Message : StateDetail(status), Texts.StateIcon(state), Texts.StateToken(state));
        _subtitle.Text = appOnly
            ? T("Dein MatDrive in der App – auf diesem Computer wird kein Ordner abgeglichen; eine geöffnete Datei liegt im Zwischenspeicher, was du speicherst, geht gleich hoch.",
                "Your MatDrive in the app – no folder is synced on this computer; a file you open lies in the cache, and what you save goes up right away.")
            : Subtitle;

        if (status.UsedBytes is { } used)
        {
            _spaceTile.Value = Ui.FormatSize(used);
            _spaceTile.Detail = status.QuotaBytes is { } quota ? F("von {0} ({1})", "of {0} ({1})", Ui.FormatSize(quota), Ui.FormatShare(used, quota)) : T("ohne Grenze", "no limit");
            _spaceBar.IsVisible = status.QuotaBytes is > 0;
            _spaceBar.Value = status.QuotaBytes is > 0 and var total ? Math.Min(1, used / (double)total) : 0;
        }
        else
        {
            _spaceTile.Value = "–";
            _spaceTile.Detail = setupRequired ? T("Nach der Einrichtung", "After setup") : account.IsSignedIn ? T("Wird abgefragt …", "Checking …") : T("Nicht angemeldet", "Not signed in");
            _spaceBar.IsVisible = false;
        }

        _accountTile.Value = account.IsSignedIn ? (account.DisplayName.Length > 0 ? account.DisplayName : account.UserName) : T("Nicht angemeldet", "Not signed in");
        _accountTile.Detail = account.IsSignedIn ? $"{Texts.ServerKindName(account.Kind)} · {Host(account.ServerUrl)}" : T("MatCloud oder MatDrive", "MatCloud or MatDrive");
        var folder = SyncService.Folder;
        if (appOnly)
        {
            var files = SyncService.Files;
            _folderTile.Value = T("Kein Ordner", "No folder");
            _folderTile.Detail = files is null
                ? T("Nur in der App", "Only in the app")
                : F("Zwischenspeicher: {0} von höchstens {1}", "Cache: {0} of at most {1}", Ui.FormatSize(files.CacheBytes), Ui.FormatSize(SettingsService.Get().AppCacheLimitMegabytes * (1L << 20)));
        }
        else
        {
            _folderTile.Value = SyncService.IsFileProvider ? T("Im Finder", "In Finder") : Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
            _folderTile.Detail = folder;
        }

        if (status.MassDelete is { } prompt)
        {
            _massDelete.IsVisible = true;
            _massDeleteText.Text = MassDeleteText(prompt);
        }
        else
        {
            _massDelete.IsVisible = false;
        }

        if (status.HasNoFeed && account.IsSignedIn)
        {
            _message.Show(T("Dieser Server meldet Änderungen noch nicht sofort – MatDrive fragt alle 5 Minuten nach.",
                "This server doesn’t report changes right away yet – MatDrive asks every 5 minutes."), InfoSeverity.Info);
        }
        else
        {
            _message.Hide();
        }

        ShowTransfers(status);
        ShowRecent();
        _openFolderButton.IsEnabled = Directory.Exists(folder);
        _openFolderButton.IsVisible = _syncButton.IsVisible = _pauseButton.IsVisible = !appOnly; // no folder, nothing to sync or to pause
        _browserButton.IsEnabled = account.IsSignedIn;
        _syncButton.IsEnabled = _pauseButton.IsEnabled = account.IsSignedIn && !setupRequired;
        if (_pauseButton.Content is IconLabel label)
        {
            label.Icon = paused ? "play" : "pause";
            label.Text = paused ? T("Fortsetzen", "Resume") : T("Pausieren", "Pause");
        }
    }

    private void ShowTransfers(SyncStatus status)
    {
        _transfers.Children.Clear();
        foreach (var transfer in status.Transfers.Take(TransfersShown))
        {
            var bar = new ProgressBar { Maximum = 1, Value = transfer.Size > 0 ? transfer.Done / (double)transfer.Size : 0, Height = 4, MinHeight = 4 }.Themed("MatProgress");
            var line = DataTable.TwoLines(SyncPath.Name(transfer.Path),
                $"{(transfer.Direction == TransferDirection.Upload ? T("Hochladen", "Upload") : T("Herunterladen", "Download"))} · " +
                F("{0} von {1}", "{0} of {1}", Ui.FormatSize(transfer.Done), Ui.FormatSize(transfer.Size)),
                transfer.Direction == TransferDirection.Upload ? "upload" : "download");
            line.Children.Add(bar);
            _transfers.Children.Add(line);
        }

        var more = status.Pending - status.Transfers.Count;
        if (more > 0)
        {
            _transfers.Children.Add(new TextBlock
            {
                Text = more == 1 ? T("… und 1 weiteres Element", "… and 1 more item") : F("… und {0} weitere Elemente", "… and {0} more items", more),
            }.Themed("MatText.Muted"));
        }

        _transfersTitle.IsVisible = _transfers.IsVisible = _transfers.Children.Count > 0;
    }

    private void ShowRecent()
    {
        _recent.Children.Clear();
        foreach (var entry in SyncService.RecentChanges())
        {
            var row = new DockPanel();
            var time = new TextBlock { Text = Ui.FormatTime(entry.Time), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted");
            DockPanel.SetDock(time, Dock.Right);
            row.Children.Add(time);
            row.Children.Add(DataTable.TwoLines(SyncPath.Name(entry.Path), $"{Texts.ActivityWord(entry.Kind)} · {entry.Path}", Texts.ActivityIcon(entry.Kind)));
            _recent.Children.Add(row);
        }

        _recentTitle.IsVisible = _recent.IsVisible = _recent.Children.Count > 0;
    }

    private void BuildMassDelete()
    {
        var delete = PageLayout.Button("trash", T("Ja, löschen", "Yes, delete")).Themed("MatButton.Danger");
        var restore = PageLayout.Primary("restore", T("Wiederherstellen", "Restore"));
        delete.Click += (_, _) => SyncService.AnswerMassDelete(delete: true);
        restore.Click += (_, _) => SyncService.AnswerMassDelete(delete: false);
        _massDelete.Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Heading("alert", T("Sehr viele Dateien sollen gelöscht werden", "A great many files are about to be deleted")),
                _massDeleteText,
                new ActionBar { Children = { restore, delete } },
            },
        };
    }

    private void BuildSignIn()
    {
        var signIn = PageLayout.Primary("login", T("Anmelden …", "Sign in …"));
        signIn.Click += (_, _) =>
        {
            if (Ui.WindowOf(this) is MainWindow window)
            {
                window.ShowSettings(SettingsPage.AccountTab);
            }
        };
        _signIn.Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Heading("cloud", T("Willkommen bei MatDrive", "Welcome to MatDrive")),
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = T("Melde dich mit deiner MatCloud (matcloud.info oder deine eigene) oder bei deinem MatDrive an – im Browser, mit deinem Konto. Danach liegt dein " +
                             "Drive als Ordner auf diesem Computer und bleibt auf allen Geräten gleich.",
                             "Sign in with your MatCloud (matcloud.info or your own) or to your MatDrive – in the browser, with your account. Then your " +
                             "drive lies as a folder on this computer and stays the same on all your devices."),
                },
                new ActionBar { Children = { signIn } },
            },
        };
    }

    private void BuildSetup()
    {
        var resume = PageLayout.Primary("settings", T("Einrichtung fortsetzen", "Continue setup"));
        resume.Click += (_, _) => Setup.SetupCoordinator.Show(Ui.WindowOf(this));
        _setup.Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Heading("alert", SetupService.NotCompletedMessage),
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = T("Du bist angemeldet, aber MatDrive gleicht noch nichts ab: lege fest, wo dein MatDrive-Ordner liegt und welche Ordner auf diesem Computer " +
                             "liegen sollen. Danach startet der Abgleich.",
                             "You’re signed in, but MatDrive isn’t syncing anything yet: choose where your MatDrive folder lies and which folders should be on this " +
                             "computer. Then syncing starts."),
                },
                new ActionBar { Children = { resume } },
            },
        };
    }

    private void BuildFinder()
    {
        var open = PageLayout.Primary("settings", T("Systemeinstellungen öffnen", "Open System Settings"));
        open.Click += (_, _) => Ui.OpenExternal(FileProviderMode.SettingsUrl);
        _finder.Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Heading("alert", T("MatDrive im Finder einschalten", "Turn on MatDrive in Finder")),
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = T("macOS hat MatDrive als Datei-Anbieter hinzugefügt, aber noch ausgeschaltet. Schalte MatDrive ein unter Systemeinstellungen › Allgemein › " +
                             "Anmeldeobjekte & Erweiterungen › Datei-Anbieter – danach erscheint dein Drive im Finder unter „Orte“.",
                             "macOS added MatDrive as a file provider but has it turned off. Turn MatDrive on in System Settings › General › " +
                             "Login Items & Extensions › File Providers – then your drive appears in Finder under “Locations”."),
                },
                new ActionBar { Children = { open } },
            },
        };
    }

    internal static string MassDeleteText(MassDeletePrompt prompt)
    {
        var parts = new List<string>();
        if (prompt.Local > 0)
        {
            parts.Add(prompt.Local == 1
                ? T("1 Datei wurde auf diesem Computer gelöscht (sie kämen auf dem Server in den Papierkorb)",
                    "1 file was deleted on this computer (it would go to the trash on the server)")
                : F("{0} Dateien wurden auf diesem Computer gelöscht (sie kämen auf dem Server in den Papierkorb)",
                    "{0} files were deleted on this computer (they would go to the trash on the server)", prompt.Local));
        }

        if (prompt.Remote > 0)
        {
            parts.Add(prompt.Remote == 1
                ? T("1 Datei wurde auf dem Server entfernt (sie kämen hier in den Papierkorb)",
                    "1 file was removed on the server (it would go to the trash here)")
                : F("{0} Dateien wurden auf dem Server entfernt (sie kämen hier in den Papierkorb)",
                    "{0} files were removed on the server (they would go to the trash here)", prompt.Remote));
        }

        var examples = prompt.Examples.Count > 0 ? F(" Zum Beispiel: {0}.", " For example: {0}.", string.Join(", ", prompt.Examples.Take(3))) : "";
        return string.Join("; ", parts) + T(". War das Absicht? MatDrive wartet, bis du entscheidest – „Wiederherstellen“ holt alles zurück.",
            ". Was that on purpose? MatDrive waits until you decide – “Restore” brings everything back.") + examples;
    }

    private static string StateDetail(SyncStatus status) => status.State switch
    {
        SyncState.UpToDate when status.LastSync is { } last => F("Abgeglichen {0}", "Synced {0}", Ui.FormatDateTime(last)),
        SyncState.Syncing when status.Pending > 0 => status.Pending == 1 ? T("Noch 1 Element", "1 item left") : F("Noch {0} Elemente", "{0} items left", status.Pending),
        _ => status.Message,
    };

    private static StackPanel Heading(string icon, string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        Children =
        {
            new MatIcon { Icon = icon, Size = 16, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.AccentText"),
            new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
        },
    };

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    private static void OpenFolder()
    {
        var folder = SyncService.Folder;
        if (Directory.Exists(folder))
        {
            Ui.OpenExternal(folder);
        }
    }
}
