using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MatDesktop;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Pages;

[assembly: AvaloniaTestApplication(typeof(MatDriveDesktop.Tests.UiTestApp))]

namespace MatDriveDesktop.Tests;

/// <summary>The real app (App.axaml, themes, pages) rendered headless with Skia: real pixels, no screen needed.</summary>
public static class UiTestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// The main window driven like a person would (the pages and their keys, the selection of folders, the question of the mass-delete guard, the sign-in when nobody is
/// signed in, the tray and its menu) and screenshots of every page in light and dark (set MATDRIVE_SCREENSHOTS to a folder to keep them; docs/images has the ones of
/// the README, from the snapshot command). The pages show <see cref="SampleData"/> instead of an engine.
/// </summary>
public sealed class UiTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("MATDRIVE_SCREENSHOTS");

    [AvaloniaFact]
    public void Anwendung_ins_Tray_minimieren_turned_off_takes_the_tray_icon_away_and_closing_ends_MatDrive()
    {
        using var data = new TestData();
        var icon = new Avalonia.Controls.TrayIcon();
        Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, [icon]);
        var window = Open();
        var exits = 0;
        window.ExitRequested += (_, _) => exits++;
        try
        {
            // on by default (the folder is synced only while MatDrive runs): the icon is there, the X only hides
            Assert.True(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.True(icon.IsVisible);
            window.CloseToTrayOrExit();
            Settle(window);
            Assert.False(window.IsVisible);
            Assert.Equal(0, exits);

            // turned off in Einstellungen › Allgemein: no icon, the X ends MatDrive
            window.ShowFromTray();
            window.ShowSettings(SettingsPage.GeneralTab);
            Settle(window);
            var page = window.SettingsPage;
            Assert.True(page.TraySwitch.IsChecked);
            Assert.Contains("Schließen beendet MatDrive", page.TrayRow.Description);
            page.TraySwitch.IsChecked = false;
            Settle(window);
            Assert.False(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.False(icon.IsVisible);
            window.Close();
            Settle(window);
            Assert.Equal(1, exits);

            page.TraySwitch.IsChecked = true;
            Settle(window);
            TrayBehavior.ApplyTrayIcon();
            Assert.True(icon.IsVisible);
        }
        finally
        {
            Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, []);
            icon.Dispose();
            window.IsExiting = true;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Every_page_renders_in_light_and_dark_and_the_keys_switch_the_pages()
    {
        using var data = new TestData();
        Sample(data);
        var window = Open();
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            Application.Current!.RequestedThemeVariant = theme;
            foreach (var (key, page) in new (PhysicalKey, Type)[] { (PhysicalKey.Digit1, typeof(OverviewPage)), (PhysicalKey.Digit2, typeof(FilesPage)), (PhysicalKey.Digit3, typeof(ActivityPage)), (PhysicalKey.Digit4, typeof(SelectionPage)) })
            {
                window.KeyPressQwerty(key, CommandModifier);
                Settle(window);
                Assert.IsType(page, window.CurrentPage);
                Save(window, $"{page.Name}-{theme}");
            }

            window.KeyPressQwerty(PhysicalKey.Comma, CommandModifier);
            Settle(window);
            Assert.IsType<SettingsPage>(window.CurrentPage);
            Save(window, $"SettingsPage-{theme}");
            window.ShowAbout();
            Settle(window);
            Assert.IsType<AboutPage>(window.CurrentPage);
        }

        Application.Current!.RequestedThemeVariant = null;
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void The_overview_shows_the_state_the_space_and_what_is_on_its_way()
    {
        using var data = new TestData();
        Sample(data);
        var window = Open();
        var overview = window.OverviewPage;
        Assert.Equal("Synchronisiert …", overview.StateTile.Value);
        Assert.Equal("3,40 GB", overview.SpaceTile.Value);
        Assert.Contains("von 10,0 GB", overview.SpaceTile.Detail);
        var texts = TextsOf(overview);
        Assert.Contains("Grundriss EG.pdf", texts);
        Assert.Contains("IMG_4711.jpg", texts);
        Assert.Contains("Angebot Küche.pdf", texts);
        Assert.False(overview.SignInCard.IsVisible);
        Assert.False(overview.MassDeleteCard.IsVisible);
        Assert.StartsWith("Synchronisiere 3 Elemente", window.StatusLine);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void The_mass_delete_guard_asks_on_the_overview()
    {
        using var data = new TestData();
        Sample(data);
        SyncService.SampleForSnapshots = SampleData.View(syncing: false, massDelete: new MassDeletePrompt(120, 3, ["Projekte/Plan.pdf"]));
        var window = Open();
        Assert.True(window.OverviewPage.MassDeleteCard.IsVisible);
        var texts = TextsOf(window.OverviewPage.MassDeleteCard);
        Assert.Contains(texts, text => text.Contains("120 Dateien wurden auf diesem Computer gelöscht", StringComparison.Ordinal));
        Assert.Contains("Wiederherstellen", texts);
        Assert.Contains("Ja, löschen", texts);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void Not_signed_in_the_window_leads_to_the_sign_in_in_the_browser()
    {
        using var data = new TestData();
        var window = Open();
        Assert.True(window.OverviewPage.SignInCard.IsVisible);
        Assert.Equal("Nicht angemeldet – anmelden", window.StatusLine);
        Click(window.PauseButton);
        Settle(window);
        Assert.IsType<SettingsPage>(window.CurrentPage);
        Assert.Equal(AccountService.DefaultServer, window.SettingsPage.ServerUrlBox.Text);
        Assert.Equal("ANNA-PC", window.SettingsPage.DeviceNameBox.Text);
        Assert.True(window.SettingsPage.SignInPanel.IsVisible);
        window.SettingsPage.ShowBrowserCode("KXQ4-7MPA");
        Settle(window);
        Assert.Equal("KXQ4-7MPA", window.SettingsPage.BrowserCodeText.Text);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void With_the_File_Provider_switched_off_the_overview_and_the_tray_say_how_to_switch_it_on_and_Auswahl_points_to_Finder()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        server.AddFolder("Projekte");
        var fake = new FakeFpctl();
        Task.Run(() => FileProviderTests.SignInAsync(server, fake)).GetAwaiter().GetResult();
        string? opened = null;
        Ui.OpenExternalForTests = target => opened = target;
        SyncService.Start();
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!SyncService.FinderNeedsEnabling)
        {
            Assert.True(DateTime.UtcNow < until, "the domain is not added");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(20);
        }

        var window = Open();
        Settle(window, waitLonger: true);
        var overview = window.OverviewPage;
        Assert.True(overview.FinderCard.IsVisible);
        Assert.Contains("MatDrive im Finder einschalten", TextsOf(overview.FinderCard));
        Assert.Equal("Fehler", overview.StateTile.Value);
        Click(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(overview.FinderCard).OfType<Button>().Single());
        Assert.Equal(FileProviderMode.SettingsUrl, opened);

        using (var tray = new Tray.TrayIcon(App.Instance))
        {
            var entry = Assert.Single(tray.Menu.Build(), e => e.Text == "MatDrive im Finder einschalten …");
            entry.Run!();
            Assert.Equal(FileProviderMode.SettingsUrl, opened);
        }

        window.ShowSelection();
        Settle(window);
        Assert.Empty(window.SelectionPage.Tree.Rows);
        Assert.False(window.SelectionPage.ApplyButton.IsVisible);
        Assert.Contains(TextsOf(window.SelectionPage), text => text.Contains("Download entfernen", StringComparison.Ordinal));
        window.IsExiting = true;
        window.Close();
        Task.Run(SyncService.StopAsync).GetAwaiter().GetResult(); // not on the UI thread
    }

    [AvaloniaFact]
    public void Auswahl_shows_the_folder_tree_with_partial_ticks_and_saves_only_the_top_most_unticked_folders()
    {
        using var data = new TestData();
        Sample(data); // "Fotos/Archiv 2019–2023" (7) is not on this computer
        var window = Open();
        window.ShowSelection();
        Settle(window);
        var tree = window.SelectionPage.Tree;
        WaitFor(tree.Loading);
        Settle(window);

        // the top, Fotos partly ticked (its archive is excluded) with its size; the folders inside load when opened
        Assert.Equal(["Fotos", "Projekte", "Rechnungen"], tree.Rows.Select(r => r.Path));
        Assert.Equal(CheckState.Partial, tree.RowOf(3)!.State);
        Assert.Null(tree.RowOf(3)!.Box.IsChecked);
        Assert.Equal(CheckState.Checked, tree.RowOf(1)!.State);
        Assert.NotNull(tree.RowOf(3)!.SizeText);
        WaitFor(tree.ExpandAsync(3));
        Assert.Equal(["Fotos", "Fotos/Archiv 2019–2023", "Fotos/Urlaub", "Projekte", "Rechnungen"], tree.Rows.Select(r => r.Path));
        Assert.Equal(CheckState.Unchecked, tree.RowOf(7)!.State);

        // a click on the partial Fotos ticks all of it, a second one unticks it (one exclusion, the archive inside); Projekte/Umbau 2026 off too
        tree.RowOf(3)!.Box.PerformClick();
        Assert.Equal(CheckState.Checked, tree.RowOf(7)!.State);
        Assert.Empty(tree.Excluded);
        tree.RowOf(3)!.Box.PerformClick();
        Assert.Equal(CheckState.Unchecked, tree.RowOf(4)!.State);
        WaitFor(tree.ExpandAsync(1));
        tree.RowOf(2)!.Box.PerformClick();
        Assert.Equal(CheckState.Partial, tree.RowOf(1)!.State);
        Assert.True(window.SelectionPage.IsChanged);
        Click(window.SelectionPage.ApplyButton);
        Settle(window);
        Assert.Equal([2L, 3L], AccountService.Current.ExcludedFolderIds);

        // Fotos/Urlaub alone again: Fotos partial, the archive stays away
        tree.RowOf(4)!.Box.PerformClick();
        Assert.Equal([2L, 7L], tree.Excluded);
        Assert.Equal(CheckState.Partial, tree.RowOf(3)!.State);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void The_folder_tree_answers_the_arrows_space_and_enter()
    {
        using var data = new TestData();
        Sample(data);
        SettingsService.SetExcludedFolders([]);
        var window = Open();
        window.ShowSelection();
        var tree = window.SelectionPage.Tree;
        WaitFor(tree.Loading);
        Settle(window);
        tree.FocusRow(3); // Fotos
        Settle(window);
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); // opens Fotos
        Pump(() => tree.IsExpanded(3));
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); // to the first folder inside
        Assert.Equal(7L, tree.Current);
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.Equal(4L, tree.Current); // Urlaub
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.Equal(CheckState.Unchecked, tree.Selection.StateOf(4));
        Assert.Equal(CheckState.Partial, tree.Selection.StateOf(3));
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None); // to Fotos
        Assert.Equal(3L, tree.Current);
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None); // closes it
        Assert.False(tree.IsExpanded(3));
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); // opens it again
        Pump(() => tree.IsExpanded(3));
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None); // partial → everything in Fotos
        Assert.Equal(CheckState.Checked, tree.Selection.StateOf(3));
        Assert.Empty(tree.Excluded);
        Click(tree.NoneButton);
        Assert.Equal([1L, 3L, 5L], tree.Excluded);
        Click(tree.AllButton);
        Assert.Empty(tree.Excluded);
        window.IsExiting = true;
        window.Close();
    }


    [AvaloniaFact]
    public void The_activity_lists_what_happened_and_filters_the_errors()
    {
        using var data = new TestData();
        Sample(data);
        var window = Open();
        window.ShowActivity();
        Settle(window);
        var page = window.ActivityPage;
        Assert.Equal(7, page.Table.Items.Count);
        page.Toolbar.FilterIndex = 4;
        Settle(window);
        var error = Assert.IsType<ActivityEntry>(Assert.Single(page.Table.Items));
        Assert.Equal("Projekte/Plan: Version 2.txt", error.Path);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void The_snapshot_draws_every_window_in_light_and_dark_at_its_natural_size()
    {
        using var data = new TestData();
        var folder = Path.Combine(data.Folder, "snapshot");
        var report = Snapshot.Render(folder);

        // Every picture is written – only the setup assistant is left out where it does not exist (macOS).
        Assert.Equal(Snapshot.FileNames.Order(), report.Written.Concat(report.Skipped.Select(skipped => skipped.File)).Order());
        Assert.All(report.Skipped, skipped => Assert.True(skipped.File.StartsWith("setup-", StringComparison.Ordinal) || skipped.File.StartsWith("wizard-files-", StringComparison.Ordinal), skipped.File));
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(report.Skipped);
        }

        foreach (var name in report.Written)
        {
            Assert.True(new FileInfo(Path.Combine(folder, name)).Length > 0, name);
        }

        Assert.Equal((1080, 740), PictureSize(folder, "main-overview-dark.png"));
        Assert.Equal((64, 64), PictureSize(folder, "tray-syncing-windows.png"));
        Assert.Null(AppClock.Pinned);
        Assert.NotEqual(Snapshot.Version, AppInfo.Version);
        Assert.Null(SyncService.SampleForSnapshots);
    }

    [AvaloniaFact]
    public void The_word_mark_reads_MatDrive_in_the_title_bar_on_Info_and_in_the_setup()
    {
        using var data = new TestData();
        var window = Open();
        Assert.Equal(["MatDrive"], WordMarks(window));
        window.ShowAbout();
        Settle(window);
        Assert.Equal(["MatDrive", "MatDrive"], WordMarks(window));
        window.IsExiting = true;
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            var setup = Setup.MatDriveSetup.Create(false, false, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\MatDrive", _ => Task.CompletedTask);
            setup.Show();
            Settle(setup);
            Assert.Equal(["MatDrive"], WordMarks(setup));
            setup.Close();
        }
    }

    [AvaloniaFact]
    public void The_version_reads_the_same_everywhere()
    {
        using var data = new TestData();
        var expected = MatVersion.Format(AppInfo.Version, AppInfo.Channel);
        var window = Open();
        Click(window.VersionButton);
        Settle(window);
        Assert.Equal(expected, Assert.IsType<AboutPage>(window.CurrentPage).VersionText.Text);
        window.IsExiting = true;
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            foreach (var (uninstall, update) in new[] { (false, false), (false, true), (true, false) })
            {
                var setup = Setup.MatDriveSetup.Create(uninstall, update, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\MatDrive", _ => Task.CompletedTask);
                Assert.Equal(expected, setup.VersionText.Text);
            }
        }
    }

    [AvaloniaFact]
    public void The_tray_menu_has_the_order_of_every_tray_with_the_folder_the_last_changes_and_the_pause()
    {
        using var data = new TestData();
        Sample(data);
        using var tray = new Tray.TrayIcon(App.Instance);
        var entries = tray.Menu.Build();
        var roles = entries.Select(entry => entry.Role).ToList();

        // TRAY-01: name and version, the state, Open, MatDrive's own items, Settings and the log folder, Quit last; no Uninstall.
        Assert.Equal([MatTrayRole.Title, MatTrayRole.State, MatTrayRole.Separator, MatTrayRole.Open, MatTrayRole.Separator], roles.Take(5));
        Assert.Equal([MatTrayRole.Settings, MatTrayRole.LogFolder, MatTrayRole.Separator, MatTrayRole.Quit], roles.TakeLast(4));
        Assert.Equal($"MatDrive {AppInfo.Version}", entries[0].Text);
        Assert.Equal("Synchronisiert …", entries[1].Text);
        Assert.Equal("MatDrive öffnen", entries[3].Text);
        var own = entries.Where(entry => entry.Role == MatTrayRole.Own).Select(entry => entry.Text).ToList();
        Assert.Equal("MatDrive-Ordner öffnen", own[0]);
        Assert.Equal("Im Browser öffnen", own[1]);
        Assert.Equal(5, own.Count(text => text.Contains(" – ", StringComparison.Ordinal)));
        Assert.Contains("Angebot Küche.pdf – Heruntergeladen", own);
        Assert.Equal(["Pausieren: 30 Minuten", "Pausieren: 2 Stunden", "Pausieren: bis morgen"], own.TakeLast(3));
        Assert.Equal("Beenden", entries[^1].Text);

        SyncService.Pause(TimeSpan.FromHours(2));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(SyncState.Paused, Tray.TrayIcon.State);
        Assert.Equal("Fortsetzen", tray.Menu.Build().Last(entry => entry.Role == MatTrayRole.Own).Text);
        SyncService.Resume();

        tray.SetUpdateAvailable(true);
        Assert.Equal(MatTrayRole.InstallUpdate, tray.Menu.Build()[^3].Role);
    }

    [AvaloniaFact]
    public void Every_state_has_its_own_tray_picture_and_syncing_turns()
    {
        using var data = new TestData();
        foreach (var template in new[] { false, true })
        {
            using var mark = Tray.TrayIcon.Mark(template);
            var pictures = new List<byte[]>();
            foreach (var state in new[] { SyncState.UpToDate, SyncState.Syncing, SyncState.Paused, SyncState.Offline, SyncState.Error, SyncState.SignedOut, SyncState.SetupRequired })
            {
                pictures.Add(Png(Tray.TrayIcons.Draw(mark, state, template)));
            }

            Assert.Equal(pictures.Count, pictures.Select(Convert.ToBase64String).Distinct().Count());
            var turned = Png(Tray.TrayIcons.Draw(mark, SyncState.Syncing, template, frame: 1));
            Assert.NotEqual(Convert.ToBase64String(pictures[1]), Convert.ToBase64String(turned));
        }
    }

    [Fact]
    public void No_window_writes_a_colour_of_its_own()
    {
        // DESK-02: every colour of the chrome comes from MatDesktop's theme; the one value MatDrive gives is its accent (App.Accent).
        var source = Path.Combine(Repository.Root, "src", "MatDriveDesktop");
        var files = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".axaml", StringComparison.Ordinal))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}MatDesktop{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var literal = new System.Text.RegularExpressions.Regex(@"#[0-9A-Fa-f]{6}\b|#[0-9A-Fa-f]{8}\b|\bColor\.(Parse|FromRgb|FromArgb)|\bColors\.\w+|\bBrushes\.\w+");
        var findings = files
            .SelectMany(file => File.ReadAllLines(file).Select((line, index) => (file, line, index)))
            .Where(item => literal.IsMatch(item.line) && !item.line.Contains("public const string Accent", StringComparison.Ordinal))
            .Select(item => $"{Path.GetRelativePath(source, item.file)}:{item.index + 1}: {item.line.Trim()}")
            .ToList();
        Assert.Empty(findings);
    }

    [Fact]
    public void The_copy_of_MatDesktop_is_unchanged()
    {
        // MatDesktop is copied from MatDesign and never edited here: every file matches the hash its manifest names.
        var folder = Path.Combine(Repository.Root, "src", "MatDriveDesktop", "MatDesktop");
        var lines = File.ReadAllLines(Path.Combine(folder, "matdesktop.version"));
        Assert.StartsWith("MatDesktop ", lines[0]);
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var (hash, file) = (line[..64], line[66..]);
            var text = File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.True(hash == actual, $"MatDesktop/{file} was changed: copy it again from MatDesign instead of editing it");
        }
    }

    [Fact]
    public void The_copy_of_the_MatCloud_contract_is_unchanged()
    {
        // The contract of MatCloud is copied from there (node ../MatCloud/tools/contract-copy.js src/MatDriveDesktop.Core) and never edited here.
        var folder = Path.Combine(Repository.Root, "src", "MatDriveDesktop.Core", "MatCloud");
        var lines = File.ReadAllLines(Path.Combine(folder, "matcloud.version"));
        Assert.StartsWith("MatCloud.Contract ", lines[0]);
        var listed = new List<string>();
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var (hash, file) = (line[..64], line[66..]);
            listed.Add(file);
            var text = File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.StartsWith("// MatCloud.Contract ", text);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.True(hash == actual, $"MatCloud/{file} was changed: copy the contract again from MatCloud instead of editing it");
        }

        var present = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/'));
        Assert.Equal(listed.Order(), present.Order());
    }

    internal static void Sample(TestData data)
    {
        SampleData.SignIn(Path.Combine(data.Folder, "MatDrive"));
        SyncService.SampleForSnapshots = SampleData.View();
    }

    private static byte[] Png(Avalonia.Media.Imaging.RenderTargetBitmap bitmap)
    {
        using (bitmap)
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream);
            return stream.ToArray();
        }
    }

    internal static void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    /// <summary>Waits for a task of the UI thread while the dispatcher keeps running.</summary>
    internal static void WaitFor(Task task, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!task.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < until, "the task did not end in time");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    /// <summary>Runs the dispatcher until <paramref name="condition"/> is true.</summary>
    internal static void Pump(Func<bool> condition, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "the condition did not come true in time");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    /// <summary>The texts shown in a control, in their order.</summary>
    internal static List<string> TextsOf(Visual root) =>
        new[] { root }.Concat(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root)).OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && text.Text is { Length: > 0 })
            .Select(text => text.Text!)
            .ToList();

    /// <summary>The texts of the word marks of a window: text blocks whose first run is "Mat" and the second "Drive".</summary>
    private static List<string> WordMarks(Window window) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBlock>()
            .Where(text => text.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text).SequenceEqual(["Mat", "Drive"]) == true)
            .Select(text => string.Concat(text.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text)))
            .ToList();

    private static (int Width, int Height) PictureSize(string folder, string name)
    {
        using var codec = SkiaSharp.SKCodec.Create(Path.Combine(folder, name));
        return (codec.Info.Width, codec.Info.Height);
    }

    private static RawInputModifiers CommandModifier => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    internal static MainWindow Open(double width = 1080, double height = 740)
    {
        SettingsService.Remember(settings => settings with { WindowWidth = width, WindowHeight = height });
        var window = new MainWindow { Width = width, Height = height };
        window.ShowFromTray();
        window.Width = width;
        window.Height = height;
        Settle(window);
        return window;
    }

    internal static void Settle(Window window, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 30 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 30 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    internal static void Save(Window window, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (ShotFolder is null)
        {
            return;
        }

        Directory.CreateDirectory(ShotFolder);
        frame.Save(Path.Combine(ShotFolder, $"{name}.png"));
    }
}
