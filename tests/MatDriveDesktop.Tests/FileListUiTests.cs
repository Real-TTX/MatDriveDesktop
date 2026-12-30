using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform;
using MatDriveDesktop.Pages;
using Xunit.Abstractions;
using static MatDriveDesktop.Tests.UiLoop;
using static MatDriveDesktop.Tests.UiTests;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The smooth "Dateien" page headless against <see cref="FakeDriveServer"/>: 5,000 items virtualized (few row containers, a fast first paint, the scroll position kept
/// over back / forward – keys and the mouse's side button), a folder seen before shown at once and updated in place (the same row objects, the selection kept),
/// type-ahead, the headers sorting, files dropped onto a folder row, a crumb and the list (with the progress strip, Abbrechen and a name conflict), rows dragged
/// onto a folder row and a crumb (moved, "Rückgängig", copied with Strg / ⌥, a folder never into itself), cut and paste, a paste of the system's files, Strg+A and
/// the empty folder.
/// </summary>
public sealed class FileListUiTests(ITestOutputHelper output)
{
    private static RawInputModifiers Command => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    private static RawInputModifiers CopyModifier => OperatingSystem.IsMacOS() ? RawInputModifiers.Alt : RawInputModifiers.Control;

    private static async Task<FakeDriveServer> SignInAsync(TestData data)
    {
        var server = new FakeDriveServer();
        AccountService.HandlerForTests = () => server;
        SettingsService.SetFolder(Path.Combine(data.Folder, "MatDrive"));
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        data.FinishSetup();
        SettingsService.SetIntegration(IntegrationMode.AppOnly);
        return server;
    }

    private static (MainWindow Window, FilesPage Page) OpenFiles()
    {
        SyncService.Start();
        var window = Open();
        window.ShowFiles();
        var page = window.FilesPage;
        WaitFor(page.Loading);
        Settle(window);
        return (window, page);
    }

    private static void Close(MainWindow window)
    {
        window.IsExiting = true;
        window.Close();
        WaitFor(SyncService.StopAsync());
    }

    private static Point Center(Visual visual, Window window) => visual.TranslatePoint(new Point(visual.Bounds.Width / 2, visual.Bounds.Height / 2), window)!.Value;

    private static Point RowPoint(FilesPage page, string name, Window window)
    {
        var row = page.Rows.Single(r => r.Item.Name == name);
        page.Table.List.ScrollIntoView(row);
        Settle(window);
        return Center(page.Table.ContainerOf(row)!, window);
    }

    private static string[] Names(FilesPage page) => page.Rows.Select(r => r.Item.Name).ToArray();

    private static Border FrameOf(ListBoxItem container) => container.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Frame");

    private static object? Resource(Control control, string key) => control.TryFindResource(key, control.ActualThemeVariant, out var value) ? value : null;

    /// <summary>
    /// Waits for a condition while the dispatcher runs its timers and the window its animation frames (<see cref="UiTests.Pump"/> draws none).
    /// </summary>
    private static async Task UntilAsync(Func<bool> condition, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "the condition did not come true in time");
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
    }

    private static async Task<DataTransfer> FilesTransfer(Window window, params string[] paths)
    {
        var transfer = new DataTransfer();
        foreach (var path in paths)
        {
            IStorageItem? item = Directory.Exists(path) ? await window.StorageProvider.TryGetFolderFromPathAsync(path) : await window.StorageProvider.TryGetFileFromPathAsync(path);
            transfer.Add(DataTransferItem.CreateFile(item!));
        }

        return transfer;
    }

    private static void DragOver(Window window, Point point, IDataTransfer transfer, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy | DragDropEffects.Move, modifiers);
        window.DragDrop(point, RawDragEventType.DragOver, transfer, DragDropEffects.Copy | DragDropEffects.Move, modifiers);
        Settle(window);
    }

    private static void Drop(Window window, Point point, IDataTransfer transfer, RawInputModifiers modifiers = RawInputModifiers.None) =>
        window.DragDrop(point, RawDragEventType.Drop, transfer, DragDropEffects.Copy | DragDropEffects.Move, modifiers);

    [AvaloniaFact]
    public async Task A_folder_of_5000_items_is_virtualized_paints_fast_and_keeps_its_place_over_back_and_forward()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var big = server.AddFolder("Groß");
        var sub = server.AddFolder("Groß/Unterordner");
        for (var index = 0; index < 5000; index++)
        {
            server.AddFile($"Groß/Datei {index:0000}.txt", "x");
        }

        var (window, page) = OpenFiles();

        // the listing arrived (fetched, in the cache): the page shows it at once
        WaitFor(FilesService.LoadFolderAsync(big));
        var watch = Stopwatch.StartNew();
        var navigation = page.Navigate(big);
        window.UpdateLayout();
        watch.Stop();
        var firstPaint = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(5001, page.Rows.Count);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        WaitFor(navigation);
        Settle(window);
        var realized = page.Table.RealizedCount;
        output.WriteLine($"5,001 rows: first paint {firstPaint:0} ms after the listing arrived, {realized} row containers realized");
        Assert.InRange(realized, 1, 60);
        Assert.True(firstPaint < 1000, $"the first paint took {firstPaint:0} ms"); // 150 ms on a desktop; the CI's runners are slower

        // a refresh in place (one row changed on the server) keeps the rows, the selection and the scroll position
        page.Table.Offset = new Vector(0, 60_000);
        Settle(window);
        Assert.InRange(page.Table.RealizedCount, 1, 60);
        var visible = page.Table.List.GetRealizedContainers().Select(c => c.DataContext).OfType<FileRow>().First();
        Assert.True(page.Rows.ToList().IndexOf(visible) > 500);
        page.SelectByName(visible.Item.Name);
        page.Table.Offset = new Vector(0, 60_000);
        Settle(window);
        var offset = page.Table.Offset;
        server.Rename($"Groß/{page.Rows[^1].Item.Name}", "zzz letzte.txt");
        watch.Restart();
        page.Refresh();
        window.UpdateLayout();
        var refresh = watch.Elapsed.TotalMilliseconds;
        WaitFor(page.Loading);
        Settle(window);
        output.WriteLine($"refresh in place: {refresh:0} ms shown from the cache, offset {page.Table.Offset.Y:0} (was {offset.Y:0})");
        Assert.Equal("zzz letzte.txt", page.Rows[^1].Item.Name);
        Assert.Same(visible, Assert.Single(page.Table.SelectedRows));
        Assert.Equal(offset.Y, page.Table.Offset.Y, 1);

        // into the subfolder and back with Alt+←: the place of the folder again; Alt+→ forward; the mouse's back button; Rücktaste up
        WaitFor(page.Navigate(sub));
        Settle(window);
        Assert.Empty(page.Rows);
        Assert.Contains("Ziehe Dateien", page.Table.EmptyText);
        Assert.Equal("upload", page.Table.EmptyIcon);
        page.Focus();
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
        WaitFor(page.LastAction);
        Settle(window);
        Assert.Equal(big, page.FolderId);
        Assert.Equal(offset.Y, page.Table.Offset.Y, 1);
        Assert.Equal(visible.Id, Assert.Single(page.Table.SelectedRows).Id); // its row selected again
        Assert.InRange(page.Table.RealizedCount, 1, 60);
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Alt);
        WaitFor(page.LastAction);
        Assert.Equal(sub, page.FolderId);
        window.MouseDown(Center(page.Table, window), MouseButton.XButton1);
        window.MouseUp(Center(page.Table, window), MouseButton.XButton1);
        WaitFor(page.LastAction);
        Assert.Equal(big, page.FolderId);
        Assert.True(page.ForwardButton.IsEnabled);
        page.FocusList();
        window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        WaitFor(page.LastAction);
        Assert.Null(page.FolderId);
        Assert.Equal(["Groß"], Names(page));
        Save(window, "FileList-Top");
        Close(window);
    }

    [AvaloniaFact]
    public async Task A_folder_seen_before_shows_at_once_and_its_fresh_listing_updates_it_in_place()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var projects = server.AddFolder("Projekte");
        server.AddFile("Projekte/Alt.txt", "alt");
        server.AddFile("Projekte/Plan.txt", "plan");
        var (window, page) = OpenFiles();
        WaitFor(page.Prefetching); // the subfolders of the top were fetched ahead
        Assert.NotNull(FilesService.CachedFolder(projects));

        WaitFor(page.Navigate(projects));
        Settle(window);
        page.SelectByName("Plan.txt");
        var plan = Assert.Single(page.Table.SelectedRows);
        var old = page.Rows.Single(r => r.Item.Name == "Alt.txt");
        WaitFor(page.Navigate(null));

        // changed elsewhere meanwhile
        server.Rename("Projekte/Alt.txt", "Neu.txt");
        server.AddFile("Projekte/Zusatz.txt", "zusatz");
        var navigation = page.Navigate(projects);
        Assert.Equal(["Alt.txt", "Plan.txt"], Names(page)); // at once, from the cache
        Assert.True(page.Table.IsLoading); // the thin line while the fresh listing comes
        Assert.Equal(["Meine Ablage", "Projekte"], page.PathNames);
        Assert.Equal(plan.Id, Assert.Single(page.Table.SelectedRows).Id); // the place of the folder: its row selected again
        plan = page.Rows.Single(r => r.Item.Name == "Plan.txt");
        old = page.Rows.Single(r => r.Item.Name == "Alt.txt");
        WaitFor(navigation);
        Settle(window);
        Assert.Equal(["Neu.txt", "Plan.txt", "Zusatz.txt"], Names(page));
        Assert.False(page.Table.IsLoading);
        Assert.Same(old, page.Rows[0]); // the same row, renamed in place
        Assert.Same(plan, page.Rows[1]);
        Assert.Same(plan, Assert.Single(page.Table.SelectedRows));

        // a folder never seen: "Lädt …" until it is there (no rows of the folder before)
        var fresh = server.AddFolder("Projekte/Neu");
        server.AddFile("Projekte/Neu/a.txt", "a");
        FolderCache.Clear();
        navigation = page.Navigate(fresh);
        Assert.Empty(page.Rows);
        Assert.Equal("Lädt …", page.Table.EmptyText);
        WaitFor(navigation);
        Assert.Equal(["a.txt"], Names(page));
        Close(window);
    }

    [AvaloniaFact]
    public async Task Typing_letters_jumps_to_a_name_and_the_headers_sort()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        server.AddFolder("Zeug");
        server.AddFile("Anna.txt", "abc");
        server.AddFile("Bert.txt", new string('b', 30));
        server.AddFile("Berta.txt", new string('b', 10));
        var (window, page) = OpenFiles();
        Assert.Equal(["Zeug", "Anna.txt", "Bert.txt", "Berta.txt"], Names(page));

        page.FocusList();
        Settle(window);
        window.KeyTextInput("b");
        Settle(window);
        Assert.Equal("Bert.txt", Assert.Single(page.Table.SelectedRows).Item.Name);
        window.KeyTextInput("e");
        window.KeyTextInput("r");
        window.KeyTextInput("t");
        window.KeyTextInput("a");
        Settle(window);
        Assert.Equal("Berta.txt", Assert.Single(page.Table.SelectedRows).Item.Name);
        Thread.Sleep(1100); // a pause starts over
        page.TypeAhead("z");
        Assert.Equal("Zeug", Assert.Single(page.Table.SelectedRows).Item.Name);

        // the headers: Größe (the largest first), again (the smallest first), Name; folders stay first; the toolbar has no sort of its own
        Assert.Null(page.Toolbar.Sort);
        Click(page.Table.HeaderButtons[FileSortColumn.Size]);
        Assert.Equal(["Zeug", "Bert.txt", "Berta.txt", "Anna.txt"], Names(page));
        Click(page.Table.HeaderButtons[FileSortColumn.Size]);
        Assert.Equal(["Zeug", "Anna.txt", "Berta.txt", "Bert.txt"], Names(page));
        Click(page.Table.HeaderButtons[FileSortColumn.Name]);
        Assert.Equal(["Zeug", "Anna.txt", "Bert.txt", "Berta.txt"], Names(page));
        Click(page.Table.HeaderButtons[FileSortColumn.Name]);
        Assert.Equal(["Zeug", "Berta.txt", "Bert.txt", "Anna.txt"], Names(page));
        Assert.Equal("Zeug", Assert.Single(page.Table.SelectedRows).Item.Name); // the selection stays over a new order

        // the right-click menu of the list: "Sortieren nach" with the column ticked; Größe from there, then Name again
        var sortMenu = page.BuildListMenu().Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Sortieren nach"));
        var sortEntries = sortMenu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Name (absteigend)", "Geändert", "Größe"], sortEntries.Select(i => i.Header as string));
        sortEntries[2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(["Zeug", "Bert.txt", "Berta.txt", "Anna.txt"], Names(page));
        Click(page.Table.HeaderButtons[FileSortColumn.Name]);
        Assert.Equal(["Zeug", "Anna.txt", "Bert.txt", "Berta.txt"], Names(page));

        // Strg+A selects every row
        page.FocusList();
        window.KeyPressQwerty(PhysicalKey.A, Command);
        WaitFor(page.LastAction);
        Assert.Equal(4, page.Table.SelectedRows.Count);
        Save(window, "FileList-Sorted");
        Close(window);
    }

    [AvaloniaFact]
    public async Task A_notch_of_the_wheel_scrolls_three_rows_and_a_touchpad_its_fine_steps()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var big = server.AddFolder("Groß");
        for (var index = 0; index < 1500; index++)
        {
            server.AddFile($"Groß/Datei {index:0000}.txt", "x");
        }

        var (window, page) = OpenFiles();
        WaitFor(page.Navigate(big));
        Settle(window);
        var pitch = page.Table.RowPitch;
        var lines = WheelSettings.ScrollLines();
        var notch = lines == WheelSettings.PageScroll ? (double?)null : lines * pitch;
        output.WriteLine($"row pitch {pitch:0.#} px, {lines} rows per notch");
        Assert.Equal(0, page.Table.Offset.Y);

        // one notch down: the system's rows (the Explorer's 3), gliding there
        var point = Center(page.Table.List, window);
        window.MouseWheel(point, new Vector(0, -1));
        Assert.True(page.Table.IsGliding);
        await UntilAsync(() => !page.Table.IsGliding);
        Settle(window);
        var one = page.Table.Offset.Y;
        if (notch is { } expected)
        {
            Assert.Equal(expected, one, 1);
            Assert.InRange(one, 2.5 * pitch, 100 * pitch); // never the one row of a plain ScrollViewer
        }

        // two notches at once add up; one up goes back
        window.MouseWheel(point, new Vector(0, -1));
        window.MouseWheel(point, new Vector(0, -1));
        await UntilAsync(() => !page.Table.IsGliding);
        Assert.Equal(3 * one, page.Table.Offset.Y, 1);
        window.MouseWheel(point, new Vector(0, 1));
        await UntilAsync(() => !page.Table.IsGliding);
        Assert.Equal(2 * one, page.Table.Offset.Y, 1);

        // a touchpad's fine step: at once, in proportion, no glide
        var before = page.Table.Offset.Y;
        window.MouseWheel(point, new Vector(0, -0.1));
        Assert.False(page.Table.IsGliding);
        Settle(window);
        var fine = page.Table.Offset.Y - before;
        output.WriteLine($"a notch {one:0.#} px, a touchpad step of 0.1 {fine:0.#} px");
        Assert.InRange(fine, 0.5, one / 3);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(one * 0.1, fine, 1); // the Explorer's measure: a tenth of a notch
        }

        // the top stops the wheel
        page.Table.Offset = new Vector(0, 0);
        Settle(window);
        window.MouseWheel(point, new Vector(0, 1));
        await UntilAsync(() => !page.Table.IsGliding);
        Assert.Equal(0, page.Table.Offset.Y);
        Close(window);
    }

    [AvaloniaFact]
    public async Task Compact_rows_are_flat_and_32_px_and_Normal_keeps_the_cards()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        server.AddFolder("Projekte");
        for (var index = 0; index < 40; index++)
        {
            server.AddFile($"Datei {index:00}.txt", "x");
        }

        Assert.Equal(ListDensity.Compact, SettingsService.Get().FileListDensity); // the default
        var (window, page) = OpenFiles();
        Assert.Equal(ListDensity.Compact, page.Table.Density);
        var compact = page.Table.RowPitch;
        var first = page.Table.ContainerOf(page.Rows[0])!;
        Assert.InRange(compact, 31, 35);
        Assert.Equal(default, first.Margin); // no gap between the rows
        Assert.InRange(page.Table.RealizedCount, 1, 60);

        // what a row shows works compact: the drop target, the name edited in place inside the row
        page.Table.HighlightRow(page.Rows[0]);
        Settle(window);
        Assert.Contains("drop-target", first.Classes);
        Assert.Equal(Resource(first, "Mat.AccentSoft"), FrameOf(first).Background);
        Assert.Equal(Resource(first, "Mat.Accent"), FrameOf(first).BorderBrush);
        page.Table.HighlightRow(null);
        Settle(window);
        Assert.Equal(Resource(first, "Mat.Surface"), FrameOf(first).Background);
        page.SelectByName("Datei 03.txt");
        var row = Assert.Single(page.Table.SelectedRows);
        Settle(window);
        var chosen = page.Table.ContainerOf(row)!;
        Assert.Equal(Resource(chosen, "Mat.AccentSoft"), FrameOf(chosen).Background); // the chosen row: the tint and line of the accent
        Assert.Equal(Resource(chosen, "Mat.Accent"), FrameOf(chosen).BorderBrush);
        Assert.True(page.Table.BeginRename(row));
        Settle(window);
        Assert.InRange(page.Table.RenameBox!.Bounds.Height, 10, compact);
        Assert.Equal("Datei 03", page.Table.RenameBox.SelectedText);
        page.Table.EndRename();
        Save(window, "FileList-Compact");

        // Einstellungen › Allgemein › Dichte: Normal = the cards again (the selection stays)
        SettingsService.Update(settings => settings with { FileListDensity = ListDensity.Normal });
        Settle(window);
        Assert.Equal(ListDensity.Normal, page.Table.Density);
        var cards = page.Table.RowPitch;
        output.WriteLine($"compact {compact:0.#} px a row, normal {cards:0.#} px");
        Assert.True(cards > compact + 10, $"cards {cards}, compact {compact}");
        Assert.True(page.Table.ContainerOf(page.Rows[0])!.Margin.Bottom > 0);
        Assert.Same(row, Assert.Single(page.Table.SelectedRows));
        Save(window, "FileList-Normal");
        SettingsService.Update(settings => settings with { FileListDensity = ListDensity.Compact });
        Settle(window);
        Assert.Equal(compact, page.Table.RowPitch, 1);
        Close(window);
    }

    [AvaloniaFact]
    public async Task A_message_floats_over_the_list_and_never_moves_it()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        server.AddFolder("Ziel");
        server.AddFile("eins.txt", "1");
        var (window, page) = OpenFiles();
        var top = page.Table.Bounds.Y;
        var listTop = page.Table.TranslatePoint(default, window)!.Value.Y;

        // a result ("… ausgeschnitten"): over the foot of the list, the list stays where it was
        page.SelectByName("eins.txt");
        page.FocusList();
        window.KeyPressQwerty(PhysicalKey.X, Command);
        WaitFor(page.LastAction);
        Settle(window);
        Assert.Contains("ausgeschnitten", page.Snackbar.Text);
        Assert.False(page.Message.IsVisible);
        Assert.Equal(top, page.Table.Bounds.Y);
        Assert.Equal(listTop, page.Table.TranslatePoint(default, window)!.Value.Y);
        var bar = page.Snackbar.TranslatePoint(default, window)!.Value;
        var list = page.Table.TranslatePoint(default, window)!.Value;
        Assert.InRange(bar.Y + page.Snackbar.Bounds.Height, list.Y + page.Table.Bounds.Height / 2, list.Y + page.Table.Bounds.Height);
        Save(window, "FileList-Snackbar");

        // moved with "Rückgängig": clickable while shown, the list still in its place
        var ziel = page.Rows.Single(r => r.Item.Name == "Ziel");
        WaitFor(page.Navigate(ziel.Item.Id));
        page.FocusList();
        window.KeyPressQwerty(PhysicalKey.V, Command);
        WaitFor(page.LastAction);
        Settle(window);
        Assert.Contains("verschoben", page.Snackbar.Text);
        Assert.True(page.Snackbar.ActionButton.IsVisible);
        Assert.Equal(top, page.Table.Bounds.Y);

        // it fades after its time and goes; the list never moved (a short time only now: a busy runner needed longer than that for the checks above)
        page.Snackbar.Duration = TimeSpan.FromMilliseconds(300);
        page.Snackbar.Show(page.Snackbar.Text!, InfoSeverity.Success);
        await UntilAsync(() => !page.Snackbar.IsVisible, seconds: 20);
        Assert.Null(page.Snackbar.Text);
        Assert.Equal(top, page.Table.Bounds.Y);
        Close(window);
    }

    [AvaloniaFact]
    public async Task The_toolbar_keeps_one_line_in_a_narrow_window_and_the_count_is_never_cut()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        for (var index = 0; index < 12; index++)
        {
            server.AddFolder($"Ordner {index:00}");
            server.AddFile($"Datei {index:00}.txt", "x");
        }

        foreach (var width in new[] { 880.0, 760.0 })
        {
            SyncService.Start();
            var window = Open(width, 819);
            window.ShowFiles();
            var page = window.FilesPage;
            WaitFor(page.Loading);
            Settle(window);
            Assert.Equal("12 Ordner, 12 Dateien", page.CountLabel.Text);

            // the search and the view on one line, the search giving way; no sort in the toolbar
            var search = page.Toolbar.Search;
            var view = page.Toolbar.Filter!;
            Assert.Null(page.Toolbar.Sort);
            var searchAt = search.TranslatePoint(default, window)!.Value;
            var viewAt = view.TranslatePoint(default, window)!.Value;
            var countAt = page.CountLabel.TranslatePoint(default, window)!.Value;
            output.WriteLine($"window {width}: content {page.Bounds.Width:0} px, search {search.Bounds.Width:0} px, count {page.CountLabel.Bounds.Width:0}/{page.CountLabel.DesiredSize.Width:0} px");
            Assert.Equal(searchAt.Y, viewAt.Y, 1);
            Assert.True(viewAt.X > searchAt.X + search.Bounds.Width - 1);
            Assert.InRange(search.Bounds.Width, ListToolbar.SearchMinWidth, ListToolbar.SearchWidth);
            Assert.True(page.Toolbar.Bounds.Height < 2 * view.Bounds.Height, "the toolbar wrapped");

            // the count: whole, at the right of the view, inside the page
            Assert.True(page.CountLabel.Bounds.Width >= page.CountLabel.DesiredSize.Width - page.CountLabel.Margin.Left - page.CountLabel.Margin.Right - 0.5, "the count is cut");
            Assert.True(countAt.X >= viewAt.X + view.Bounds.Width - 1, "the count lies over the view");
            var pageRight = page.TranslatePoint(new Point(page.Bounds.Width, 0), window)!.Value.X;
            Assert.True(countAt.X + page.CountLabel.Bounds.Width <= pageRight, "the count is cut at the right");
            Assert.InRange(countAt.Y, searchAt.Y - 2, searchAt.Y + search.Bounds.Height);
            Save(window, $"FileList-Toolbar-{width:0}");
            Close(window);
        }
    }

    [AvaloniaFact]
    public async Task Files_dropped_onto_a_folder_row_a_crumb_or_the_list_go_into_that_folder_with_a_progress_strip()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var projects = server.AddFolder("Projekte");
        server.AddFolder("Projekte/Archiv");
        server.AddFile("Projekte/x.txt", "x alt");
        var (window, page) = OpenFiles();
        WaitFor(page.Navigate(projects));
        Settle(window);
        var a = Path.Combine(data.Folder, "a.txt");
        File.WriteAllText(a, "a");

        // onto a folder row: into it, the row highlighted
        var transfer = await FilesTransfer(window, a);
        var archive = RowPoint(page, "Archiv", window);
        DragOver(window, archive, transfer);
        Assert.Equal("Hier ablegen: in „Archiv“ hochladen", page.DropText);
        Assert.Equal("Archiv", page.Table.DropTarget?.Item.Name);
        Assert.Equal(DragDropEffects.Copy, page.LastDragEffects);
        Save(window, "FileList-DropOnFolder");
        Drop(window, archive, transfer);
        WaitFor(page.LastAction);
        Assert.True(server.Exists("Projekte/Archiv/a.txt"));
        Assert.Null(page.DropText);
        Assert.Null(page.Table.DropTarget);

        // onto a crumb: into that folder
        var crumb = Center(page.Crumbs[0], window);
        DragOver(window, crumb, transfer);
        Assert.Equal("Hier ablegen: in „Meine Ablage“ hochladen", page.DropText);
        Drop(window, crumb, transfer);
        WaitFor(page.LastAction);
        Assert.True(server.Exists("a.txt"));

        // onto the list below the rows: the folder shown – a whole folder, the new rows appear; a taken name gets a number (said)
        var folder = Path.Combine(data.Folder, "Ordner");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "eins.txt"), "1");
        File.WriteAllText(Path.Combine(folder, "zwei.txt"), "2");
        var x = Path.Combine(data.Folder, "x.txt");
        File.WriteAllText(x, "x neu");
        var list = page.Table.List;
        var below = list.TranslatePoint(new Point(list.Bounds.Width / 2, list.Bounds.Height - 20), window)!.Value;
        var both = await FilesTransfer(window, folder, x);
        DragOver(window, below, both);
        Assert.Equal("Hier ablegen: in „Projekte“ hochladen", page.DropText);
        Assert.Null(page.Table.DropTarget);
        Drop(window, below, both);
        WaitFor(page.LastAction);
        WaitFor(page.Loading);
        Assert.True(server.Exists("Projekte/Ordner/zwei.txt"));
        Assert.Equal("x alt", server.Read("Projekte/x.txt"));
        Assert.Equal("x neu", server.Read("Projekte/x (2).txt"));
        Assert.Contains("3 Dateien nach „Projekte“ hochgeladen", page.Snackbar.Text);
        Assert.Contains("Nummer", page.Snackbar.Text);
        Assert.Contains("Ordner", Names(page));
        Assert.Contains("x (2).txt", Names(page));

        // the strip while it runs: file n of m, the bytes, Abbrechen stops after what is up
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        server.BeforeCreateFile = ct => Interlocked.Increment(ref count) == 2 ? hold.Task.WaitAsync(ct) : Task.CompletedTask;
        var three = Enumerable.Range(1, 3).Select(i => Path.Combine(data.Folder, $"stapel {i}.txt")).ToList();
        three.ForEach(path => File.WriteAllText(path, "stapel"));
        var upload = page.UploadPathsAsync(three);
        Pump(() => page.UploadProgress.IsVisible && page.UploadProgress.Title.Contains("Datei 2 von 3", StringComparison.Ordinal));
        Assert.Contains("„stapel 2.txt“", page.UploadProgress.Title);
        Assert.Contains("von 18 B", page.UploadProgress.Bytes);
        Pump(() => Names(page).Contains("stapel 1.txt")); // the first is there: its row shows at once
        Save(window, "FileList-Upload");
        Click(page.UploadProgress.CancelButton);
        WaitFor(upload);
        Assert.False(page.UploadProgress.IsVisible);
        Assert.StartsWith("Abgebrochen – 1 von 3 Dateien", page.Snackbar.Text);
        Assert.False(server.Exists("Projekte/stapel 3.txt"));
        Close(window);
    }

    [AvaloniaFact]
    public async Task Rows_dragged_onto_a_folder_row_or_a_crumb_are_moved_or_copied_and_a_folder_never_into_itself()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var target = server.AddFolder("Ziel");
        server.AddFolder("A");
        server.AddFile("eins.txt", "1");
        server.AddFile("zwei.txt", "2");
        var (window, page) = OpenFiles();

        // two rows onto the folder "Ziel": moved, with the ghost "2 Elemente" and "Rückgängig"
        page.SelectByName("eins.txt", "zwei.txt");
        var transfer = FilesPage.RowsTransfer(page.Table.SelectedRows.Select(r => r.Item).ToList());
        var ziel = RowPoint(page, "Ziel", window);
        DragOver(window, ziel, transfer);
        Assert.Equal("Hierher verschieben: nach „Ziel“", page.DropText);
        Assert.Equal(DragDropEffects.Move, page.LastDragEffects);
        Assert.Equal("2 Elemente", page.GhostText);
        Assert.Equal("Ziel", page.Table.DropTarget?.Item.Name);
        Save(window, "FileList-MoveOnFolder");
        Drop(window, ziel, transfer);
        WaitFor(page.LastAction);
        Assert.True(server.Exists("Ziel/eins.txt") && server.Exists("Ziel/zwei.txt"));
        Assert.Equal(["A", "Ziel"], Names(page));
        Assert.Equal("2 Elemente nach „Ziel“ verschoben.", page.Snackbar.Text);
        Assert.True(page.Snackbar.ActionButton.IsVisible);
        Click(page.Snackbar.ActionButton); // Rückgängig
        WaitFor(page.LastAction);
        Assert.True(server.Exists("eins.txt") && server.Exists("zwei.txt"));
        Assert.Equal(["A", "Ziel", "eins.txt", "zwei.txt"], Names(page));

        // a folder onto itself: the forbidden cursor and why; dropping does nothing
        var folder = FilesPage.RowsTransfer([page.Rows.Single(r => r.Item.Name == "A").Item]);
        var a = RowPoint(page, "A", window);
        DragOver(window, a, folder);
        Assert.Equal(DragDropEffects.None, page.LastDragEffects);
        Assert.Contains("nicht in sich selbst", page.DropText);
        Drop(window, a, folder);
        WaitFor(page.LastAction);
        Assert.True(server.Exists("A"));
        Assert.Contains("nicht in sich selbst", page.Message.Text);

        // Strg (⌥ on the Mac): copied
        var one = FilesPage.RowsTransfer([page.Rows.Single(r => r.Item.Name == "eins.txt").Item]);
        ziel = RowPoint(page, "Ziel", window);
        DragOver(window, ziel, one, CopyModifier);
        Assert.Equal("Hierher kopieren: nach „Ziel“", page.DropText);
        Assert.Equal(DragDropEffects.Copy, page.LastDragEffects);
        Drop(window, ziel, one, CopyModifier);
        WaitFor(page.LastAction);
        Assert.True(server.Exists("Ziel/eins.txt") && server.Exists("eins.txt"));

        // in the folder: a row onto the crumb "Meine Ablage" goes up; onto the folder shown it is already there
        server.AddFile("Ziel/drei.txt", "3");
        WaitFor(page.Navigate(target));
        Settle(window);
        var copy = FilesPage.RowsTransfer([page.Rows.Single(r => r.Item.Name == "drei.txt").Item]);
        var list = page.Table.List;
        var below = list.TranslatePoint(new Point(list.Bounds.Width / 2, list.Bounds.Height - 20), window)!.Value;
        DragOver(window, below, copy);
        Assert.Equal(DragDropEffects.None, page.LastDragEffects);
        Assert.Equal("Schon in „Ziel“", page.DropText);
        var top = Center(page.Crumbs[0], window);
        DragOver(window, top, copy);
        Assert.Equal("Hierher verschieben: nach „Meine Ablage“", page.DropText);
        Drop(window, top, copy);
        WaitFor(page.LastAction);
        Assert.True(server.Exists("drei.txt"));
        Assert.Equal(["eins.txt"], Names(page));
        Close(window);
    }

    [AvaloniaFact]
    public async Task Cut_and_paste_move_rows_and_a_paste_of_the_systems_files_uploads_them()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var target = server.AddFolder("Ziel");
        server.AddFile("eins.txt", "1");
        var (window, page) = OpenFiles();

        page.SelectByName("eins.txt");
        page.FocusList();
        Settle(window);
        window.KeyPressQwerty(PhysicalKey.X, Command);
        WaitFor(page.LastAction);
        Assert.True(page.Rows.Single(r => r.Item.Name == "eins.txt").IsCut);
        Assert.Contains("ausgeschnitten", page.Snackbar.Text);
        WaitFor(page.Navigate(target));
        page.FocusList();
        Settle(window);
        window.KeyPressQwerty(PhysicalKey.V, Command);
        WaitFor(page.LastAction);
        WaitFor(page.Loading);
        Assert.True(server.Exists("Ziel/eins.txt"), page.Message.Text ?? page.Snackbar.Text);
        Assert.Equal(["eins.txt"], Names(page));
        Assert.False(page.Rows[0].IsCut);

        // files copied in Explorer / Finder: Strg+V uploads them into the folder shown
        var copied = Path.Combine(data.Folder, "kopiert.txt");
        File.WriteAllText(copied, "kopiert");
        Ui.ClipboardFilesForTests = () => [copied];
        page.FocusList();
        window.KeyPressQwerty(PhysicalKey.V, Command);
        WaitFor(page.LastAction);
        WaitFor(page.Loading);
        Assert.Equal("kopiert", server.Read("Ziel/kopiert.txt"));
        Assert.Equal(["eins.txt", "kopiert.txt"], Names(page));
        Close(window);
    }

    /// <summary>
    /// The page against a real standalone MatDrive (skipped without <c>MATDRIVE_E2E_URL</c> / <c>_EMAIL</c> / <c>_PASSWORD</c>; CLAUDE.md "End-to-end check"): the
    /// biggest folder of the top fetched and shown (timed: the request, then the first paint after it arrived; again from the cache), files dropped onto a folder
    /// row of a folder of the test, one row dragged onto a subfolder, a drag out prepared (downloaded into the cache) – the test's folder goes into the trash at
    /// the end. <c>MATDRIVE_SCREENSHOTS</c> keeps the pictures.
    /// </summary>
    [AvaloniaFact]
    public async Task The_page_works_smoothly_on_a_real_MatDrive()
    {
        if (LiveServer.Url is not { } url)
        {
            output.WriteLine("no live server (MATDRIVE_E2E_URL, MATDRIVE_E2E_EMAIL, MATDRIVE_E2E_PASSWORD): nothing to check"); // AvaloniaFact is sealed: no skip of its own
            return;
        }

        using var data = new TestData();
        AccountService.HandlerForTests = null;
        SettingsService.SetFolder(Path.Combine(data.Folder, "MatDrive"));
        await AccountService.SignInWithAppPasswordAsync(url, LiveServer.Email, LiveServer.Password, "E2E-PC");
        data.FinishSetup();
        SettingsService.SetIntegration(IntegrationMode.AppOnly);
        var (window, page) = OpenFiles();
        DriveItem? test = null;
        try
        {
            // the biggest folder of the top: fetched (the network), then painted
            var top = (await FilesService.LoadFolderAsync(null)).Listing.Items.Where(i => i.Kind == DriveItemKind.Folder).ToList();
            var sizes = new List<(DriveItem Folder, int Count)>();
            foreach (var folder in top)
            {
                sizes.Add((folder, (await FilesService.LoadFolderAsync(folder.Id)).Listing.Items.Count));
            }

            var (biggest, count) = sizes.OrderByDescending(s => s.Count).First();
            FolderCache.Clear();
            var watch = Stopwatch.StartNew();
            var fetched = await FilesService.LoadFolderAsync(biggest.Id);
            var request = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var navigation = page.Navigate(biggest.Id);
            window.UpdateLayout();
            var paint = watch.Elapsed.TotalMilliseconds;
            WaitFor(navigation);
            Settle(window);
            output.WriteLine($"„{biggest.Name}“: {count} items – fetched in {request:0} ms, painted {paint:0} ms after it arrived, {page.Table.RealizedCount} row containers");
            Assert.Equal(fetched.Listing.Items.Count, page.Rows.Count);
            Assert.InRange(page.Table.RealizedCount, 1, 60);
            Save(window, "Live-Biggest");
            WaitFor(page.Navigate(null));
            watch.Restart();
            navigation = page.Navigate(biggest.Id);
            window.UpdateLayout();
            output.WriteLine($"again from the cache: {watch.Elapsed.TotalMilliseconds:0} ms, then fetched in the background");
            WaitFor(navigation);

            // a folder of the test: files dropped onto its subfolder row, a row dragged onto it, a drag out prepared
            test = await FilesService.CreateFolderAsync(null, $"E2E Dateien {DateTime.Now:yyyyMMdd-HHmmss}");
            var sub = await FilesService.CreateFolderAsync(test.Id, "Unterordner");
            WaitFor(page.Navigate(test.Id));
            Settle(window);
            var files = Enumerable.Range(1, 3).Select(i => Path.Combine(data.Folder, $"e2e {i}.txt")).ToList();
            files.ForEach(path => File.WriteAllText(path, $"e2e {path}"));
            var transfer = await FilesTransfer(window, [.. files]);
            var row = RowPoint(page, "Unterordner", window);
            DragOver(window, row, transfer);
            Assert.Equal("Hier ablegen: in „Unterordner“ hochladen", page.DropText);
            Save(window, "Live-Drop");
            Drop(window, row, transfer);
            WaitFor(page.LastAction, 60);
            Assert.Equal(3, (await FilesService.LoadFolderAsync(sub.Id)).Listing.Items.Count);
            WaitFor(page.UploadPathsAsync([files[0]]), 60);
            WaitFor(page.UploadPathsAsync([files[0]]), 60);
            Assert.Contains("Nummer", page.Snackbar.Text); // the name was taken: the server gave a number
            var moved = page.Rows.Single(r => r.Item.Name == "e2e 1 (2).txt");
            var drag = FilesPage.RowsTransfer([moved.Item]);
            row = RowPoint(page, "Unterordner", window);
            DragOver(window, row, drag);
            Drop(window, row, drag);
            WaitFor(page.LastAction, 60);
            Assert.Equal(4, (await FilesService.LoadFolderAsync(sub.Id)).Listing.Items.Count);
            var export = await FilesService.PrepareExportAsync([.. (await FilesService.LoadFolderAsync(sub.Id)).Listing.Items.Take(2)]);
            Assert.All(export.Paths, path => Assert.True(File.Exists(path)));
            Save(window, "Live-Moved");
        }
        finally
        {
            if (test is not null)
            {
                await FilesService.TrashItemsAsync([test]);
            }

            Close(window);
        }
    }
}
