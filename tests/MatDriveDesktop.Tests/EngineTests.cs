using System.Net;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The sync engine against <see cref="FakeDriveServer"/> (the API of docs/DESIGN.md in memory) with real folders in the test's temporary folder: both ways, conflicts,
/// moves, deletes into the trash, the mass-delete guard, ignored and refused names, uploads in pieces resumed, 412 / 507 / 401, a reset of the feed, a server without
/// the feed, selective sync and a restart on the state database. Two <see cref="TestComputer"/>s are two computers of one account.
/// </summary>
public sealed class EngineTests : IAsyncLifetime
{
    private readonly TestData _data = new();
    private readonly FakeDriveServer _server = new();
    private readonly List<TestComputer> _computers = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var computer in _computers)
        {
            await computer.DisposeAsync();
        }

        _data.Dispose();
    }

    [Fact]
    public async Task The_first_pass_brings_the_server_here_and_this_folder_there()
    {
        _server.AddFolder("Projekte");
        _server.AddFile("Projekte/Plan.txt", "vom Server");
        _server.AddFile("Liesmich.txt", "hallo");
        var pc = Computer("PC");
        pc.Write("Notizen/Einkauf.txt", "Milch");
        pc.Write("Lokal.txt", "von hier");

        var result = await pc.SyncTwiceAsync();

        Assert.Equal("vom Server", pc.Read("Projekte/Plan.txt"));
        Assert.Equal("hallo", pc.Read("Liesmich.txt"));
        Assert.Equal("Milch", _server.Read("Notizen/Einkauf.txt"));
        Assert.Equal("von hier", _server.Read("Lokal.txt"));
        Assert.Equal(_server.Paths(), pc.Paths());
        Assert.Equal(2, result.Downloaded);
        Assert.Equal(2, result.Uploaded);
        Assert.Equal(SyncState.UpToDate, pc.Engine.Status.State);
        Assert.True(pc.Engine.HasFeed);
    }

    [Fact]
    public async Task Equal_files_on_both_sides_are_adopted_without_a_transfer_and_a_second_computer_gets_everything()
    {
        _server.AddFile("Gleich.txt", "derselbe Inhalt");
        var pc = Computer("PC");
        pc.Write("Gleich.txt", "derselbe Inhalt");
        var result = await pc.SyncTwiceAsync();
        Assert.Equal(0, result.Downloaded + result.Uploaded + result.Conflicts);
        Assert.Equal(1, _server.Versions("Gleich.txt"));

        pc.Write("Neu/Datei.txt", "neu auf dem PC");
        await pc.SyncTwiceAsync();
        var mac = Computer("MAC");
        await mac.SyncTwiceAsync();
        Assert.Equal("neu auf dem PC", mac.Read("Neu/Datei.txt"));
        Assert.Equal(pc.Paths(), mac.Paths());
    }

    [Fact]
    public async Task An_edit_on_either_side_goes_to_the_other_as_a_new_version()
    {
        _server.AddFile("Bericht.txt", "Fassung 1");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        _server.Update("Bericht.txt", "Fassung 2 vom Server");
        var down = await pc.SyncTwiceAsync();
        Assert.Equal(1, down.Downloaded);
        Assert.Equal("Fassung 2 vom Server", pc.Read("Bericht.txt"));

        pc.Write("Bericht.txt", "Fassung 3 von hier");
        var up = await pc.SyncTwiceAsync();
        Assert.Equal(1, up.Uploaded);
        Assert.Equal("Fassung 3 von hier", _server.Read("Bericht.txt"));
        Assert.Equal(3, _server.Versions("Bericht.txt"));
        Assert.Contains(pc.Engine.Activity, a => a.Kind == ActivityKind.Uploaded && a.Path == "Bericht.txt");
    }

    [Fact]
    public async Task A_file_only_touched_here_is_not_uploaded()
    {
        _server.AddFile("Fest.txt", "bleibt");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        File.SetLastWriteTimeUtc(pc.Full("Fest.txt"), DateTime.UtcNow.AddHours(-3));

        var result = await pc.SyncTwiceAsync();

        Assert.Equal(0, result.Uploaded);
        Assert.Equal(1, _server.Versions("Fest.txt"));
    }

    [Fact]
    public async Task Both_changed_keeps_both_the_server_wins_the_name_and_the_conflict_copy_goes_up()
    {
        _server.AddFile("Angebot.txt", "Anfang");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        _server.Update("Angebot.txt", "Fassung vom Handy");
        pc.Write("Angebot.txt", "Fassung vom PC");
        var result = await pc.SyncTwiceAsync();

        Assert.Equal(1, result.Conflicts);
        Assert.Equal("Fassung vom Handy", pc.Read("Angebot.txt"));
        var copy = Assert.Single(pc.Paths(), p => p.StartsWith("Angebot (Konflikt von PC ", StringComparison.Ordinal));
        Assert.EndsWith(").txt", copy);
        Assert.Equal("Fassung vom PC", pc.Read(copy));
        Assert.Equal("Fassung vom PC", _server.Read(copy));
        Assert.Equal(_server.Paths(), pc.Paths());
        Assert.Contains(pc.Engine.Activity, a => a.Kind == ActivityKind.Conflict);
    }

    [Fact]
    public async Task Both_changed_to_the_same_bytes_is_no_conflict()
    {
        _server.AddFile("Gleich.txt", "alt");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        _server.Update("Gleich.txt", "neu und gleich");
        pc.Write("Gleich.txt", "neu und gleich");

        var result = await pc.SyncTwiceAsync();

        Assert.Equal(0, result.Conflicts + result.Uploaded + result.Downloaded);
        Assert.DoesNotContain(pc.Paths(), p => p.Contains("Konflikt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_save_elsewhere_between_plan_and_upload_answers_412_and_ends_as_a_conflict_copy()
    {
        _server.AddFile("Liste.txt", "eins");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        pc.Write("Liste.txt", "zwei vom PC");
        _server.BeforeSave = () => _server.Update("Liste.txt", "zwei vom Mac");

        await pc.SyncAsync();
        await pc.SyncTwiceAsync();

        Assert.Equal("zwei vom Mac", pc.Read("Liste.txt"));
        Assert.Equal("zwei vom Mac", _server.Read("Liste.txt"));
        var copy = Assert.Single(pc.Paths(), p => p.Contains("Konflikt von PC", StringComparison.Ordinal));
        Assert.Equal("zwei vom PC", _server.Read(copy));
    }

    [Fact]
    public async Task A_rename_and_a_move_on_the_server_move_the_file_here()
    {
        _server.AddFolder("Archiv");
        _server.AddFile("Rechnung.txt", "42 Euro");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        var before = _server.Requests;

        _server.Rename("Rechnung.txt", "Rechnung Dezember.txt");
        _server.Move("Rechnung Dezember.txt", "Archiv");
        var result = await pc.SyncTwiceAsync();

        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Downloaded);
        Assert.False(pc.Exists("Rechnung.txt"));
        Assert.Equal("42 Euro", pc.Read("Archiv/Rechnung Dezember.txt"));
        Assert.DoesNotContain(_server.Log.Skip(before), line => line.EndsWith("/content", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_rename_and_a_move_here_rename_and_move_the_same_item_on_the_server()
    {
        _server.AddFolder("Fotos");
        var id = _server.AddFile("Bild.txt", "ein Bild");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        pc.Move("Bild.txt", "Fotos/Strand.txt");
        var result = await pc.SyncTwiceAsync();

        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Uploaded);
        Assert.Equal(id, _server.IdOf("Fotos/Strand.txt"));
        Assert.Equal(1, _server.Versions("Fotos/Strand.txt"));
        Assert.False(_server.Exists("Bild.txt"));
        Assert.Equal(_server.Paths(), pc.Paths());
    }

    [Fact]
    public async Task A_folder_moved_here_moves_with_everything_in_it_on_the_server()
    {
        _server.AddFolder("Kunden");
        _server.AddFolder("Kunden/Meier");
        var a = _server.AddFile("Kunden/Meier/Vertrag.txt", "Vertrag");
        var b = _server.AddFile("Kunden/Meier/Brief.txt", "Brief");
        _server.AddFolder("Alt");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        pc.Move("Kunden/Meier", "Alt/Meier GmbH");
        var result = await pc.SyncTwiceAsync();

        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Uploaded + result.Deleted);
        Assert.Equal(a, _server.IdOf("Alt/Meier GmbH/Vertrag.txt"));
        Assert.Equal(b, _server.IdOf("Alt/Meier GmbH/Brief.txt"));
        Assert.Equal(_server.Paths(), pc.Paths());
    }

    [Fact]
    public async Task A_folder_moved_on_the_server_moves_here_with_everything_in_it()
    {
        _server.AddFolder("Projekte");
        _server.AddFolder("Projekte/Umbau");
        _server.AddFile("Projekte/Umbau/Plan.txt", "Plan");
        _server.AddFolder("Erledigt");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        _server.Move("Projekte/Umbau", "Erledigt");
        var result = await pc.SyncTwiceAsync();

        Assert.Equal(0, result.Downloaded + result.Deleted);
        Assert.Equal("Plan", pc.Read("Erledigt/Umbau/Plan.txt"));
        Assert.Equal(_server.Paths(), pc.Paths());
    }

    [Fact]
    public async Task A_delete_here_goes_into_the_trash_on_the_server_and_one_there_into_the_trash_here()
    {
        var gone = _server.AddFile("Weg hier.txt", "1");
        _server.AddFile("Weg dort.txt", "2");
        _server.AddFolder("Ordner");
        _server.AddFile("Ordner/Drin.txt", "3");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        pc.Delete("Weg hier.txt");
        _server.Trash("Weg dort.txt");
        _server.Trash("Ordner");
        var result = await pc.SyncTwiceAsync();

        Assert.True(_server.IsTrashed(gone));
        Assert.False(pc.Exists("Weg dort.txt"));
        Assert.False(pc.Exists("Ordner"));
        Assert.Contains(pc.Trash.Recycled, path => path.EndsWith("Weg dort.txt", StringComparison.Ordinal));
        Assert.Contains(pc.Trash.Recycled, path => path.EndsWith("Ordner", StringComparison.Ordinal));
        Assert.Equal(3, result.Deleted);
        Assert.Equal(_server.Paths(), pc.Paths());
    }

    [Fact]
    public async Task A_file_changed_here_that_was_removed_there_is_kept_and_uploaded_again()
    {
        _server.AddFile("Wichtig.txt", "alt");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        _server.Trash("Wichtig.txt");
        pc.Write("Wichtig.txt", "gerade geändert");
        await pc.SyncTwiceAsync();

        Assert.Equal("gerade geändert", _server.Read("Wichtig.txt"));
        Assert.Empty(pc.Trash.Recycled);
    }

    [Fact]
    public async Task A_file_deleted_here_that_changed_there_comes_back()
    {
        _server.AddFile("Zurück.txt", "alt");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        pc.Delete("Zurück.txt");
        _server.Update("Zurück.txt", "neu dort");
        await pc.SyncTwiceAsync();

        Assert.Equal("neu dort", pc.Read("Zurück.txt"));
        Assert.False(_server.IsTrashed(_server.IdOf("Zurück.txt")));
    }

    [Fact]
    public async Task The_mass_delete_guard_waits_and_restoring_brings_everything_back()
    {
        _server.AddFolder("Viele");
        for (var i = 0; i < 60; i++)
        {
            _server.AddFile($"Viele/Datei {i:00}.txt", $"Inhalt {i}");
        }

        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        foreach (var file in Directory.GetFiles(pc.Full("Viele")))
        {
            File.Delete(file);
        }

        var guarded = await pc.SyncAsync();
        Assert.NotNull(guarded.MassDelete);
        Assert.Equal(60, guarded.MassDelete!.Local);
        Assert.Equal(SyncState.Error, pc.Engine.Status.State);
        Assert.NotNull(pc.Engine.Status.MassDelete);
        Assert.Equal(60, _server.Paths().Count(p => p.StartsWith("Viele/Datei", StringComparison.Ordinal)));

        pc.Engine.AnswerMassDelete(delete: false);
        await pc.SyncTwiceAsync();

        Assert.Equal(60, Directory.GetFiles(pc.Full("Viele")).Length);
        Assert.Equal(_server.Paths(), pc.Paths());
        Assert.Null(pc.Engine.Status.MassDelete);
    }

    [Fact]
    public async Task The_mass_delete_guard_deletes_once_the_person_says_yes()
    {
        for (var i = 0; i < 12; i++)
        {
            _server.AddFile($"Datei {i:00}.txt", $"Inhalt {i}");
        }

        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        _server.Trash("Datei 00.txt");
        for (var i = 1; i < 12; i++)
        {
            _server.Trash($"Datei {i:00}.txt");
        }

        var guarded = await pc.SyncAsync();
        Assert.Equal(12, guarded.MassDelete!.Remote);
        Assert.Equal(12, pc.Paths().Count);

        pc.Engine.AnswerMassDelete(delete: true);
        var result = await pc.SyncTwiceAsync();

        Assert.Equal(12, result.Deleted);
        Assert.Empty(pc.Paths());
        Assert.Equal(12, pc.Trash.Recycled.Count);
    }

    [Fact]
    public async Task Ignored_names_stay_where_they_are_and_refused_names_are_errors_not_renames()
    {
        _server.AddFile("Thumbs.db", "vom Server");
        _server.AddFile("Plan: Version 2.txt", "ein Doppelpunkt");
        var pc = Computer("PC");
        pc.Write("desktop.ini", "x");
        pc.Write("~$Brief.docx", "x");
        pc.Write("Notiz.tmp", "x");
        pc.Write(".DS_Store", "x");
        pc.Write(" Leerzeichen vorne.txt", "x");
        pc.Write("Gut.txt", "x");

        await pc.SyncAsync();
        await pc.SyncAsync();

        Assert.True(_server.Exists("Gut.txt"));
        foreach (var name in new[] { "desktop.ini", "~$Brief.docx", "Notiz.tmp", ".DS_Store", " Leerzeichen vorne.txt" })
        {
            Assert.False(_server.Exists(name), name);
        }

        Assert.False(pc.Exists("Thumbs.db"));
        Assert.False(pc.Exists("Plan_ Version 2.txt"));
        Assert.Contains(" Leerzeichen vorne.txt", pc.Engine.Problems.Keys);
        Assert.Contains("Plan: Version 2.txt", pc.Engine.Problems.Keys);
        Assert.Equal(SyncState.Error, pc.Engine.Status.State);
        Assert.Equal(1, pc.Engine.Activity.Count(a => a.IsError && a.Path == "Plan: Version 2.txt"));
    }

    [Fact]
    public async Task A_large_upload_goes_in_pieces_and_resumes_after_a_broken_connection_and_a_restart()
    {
        var pc = Computer("PC");
        var bytes = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        pc.WriteBytes("Groß.bin", bytes);
        _server.FailAfterChunks = 30;

        await Assert.ThrowsAsync<HttpRequestException>(pc.SyncAsync);
        Assert.Equal(30, _server.ChunksReceived);

        await pc.RestartAsync();
        await pc.SyncTwiceAsync();

        Assert.Equal(bytes, _server.ReadBytes("Groß.bin"));
        Assert.Equal((5000 + 63) / 64, _server.ChunksReceived);
    }

    [Fact]
    public async Task A_new_version_of_a_large_file_goes_in_pieces_with_if_match()
    {
        _server.AddFile("Video.bin", new byte[2000]);
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        pc.WriteBytes("Video.bin", Enumerable.Repeat((byte)7, 3000).ToArray());
        await pc.SyncTwiceAsync();

        Assert.Equal(3000, _server.ReadBytes("Video.bin")!.Length);
        Assert.Equal(2, _server.Versions("Video.bin"));
    }

    [Fact]
    public async Task A_download_resumes_from_its_part_file_with_a_range()
    {
        var bytes = Enumerable.Range(0, 900).Select(i => (byte)i).ToArray();
        var id = _server.AddFile("Teil.bin", bytes);
        var pc = Computer("PC");
        string etag;
        // the first 300 bytes of this version are already here
        using (var probe = new DriveClient(FakeDriveServer.Url, new DriveCredentials.AppPassword(FakeDriveServer.Email, FakeDriveServer.Password), "probe", _server))
        {
            var item = await probe.GetItemAsync(id, CancellationToken.None);
            etag = new string(item.ETag!.Where(char.IsAsciiLetterOrDigit).ToArray());
        }

        Directory.CreateDirectory(pc.Folder);
        File.WriteAllBytes(Path.Combine(pc.Folder, $"Teil.bin.{etag}{IgnoreRules.PartSuffix}"), bytes[..300]);

        await pc.SyncTwiceAsync();

        Assert.Equal(bytes, File.ReadAllBytes(pc.Full("Teil.bin")));
        Assert.Equal(1, _server.RangeRequests);
        Assert.DoesNotContain(pc.Paths(), p => p.EndsWith(IgnoreRules.PartSuffix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_full_drive_pauses_uploads_with_a_message_and_they_go_on_when_there_is_room()
    {
        _server.QuotaBytes = 10;
        var pc = Computer("PC");
        pc.Write("Zu groß.txt", "mehr als zehn Bytes");

        await pc.SyncAsync();

        Assert.False(_server.Exists("Zu groß.txt"));
        Assert.Equal(SyncState.Error, pc.Engine.Status.State);
        Assert.Contains("Speicherplatz", pc.Engine.Status.Message);

        _server.QuotaBytes = null;
        await pc.SyncAsync();
        await pc.SyncTwiceAsync();
        Assert.Equal("mehr als zehn Bytes", _server.Read("Zu groß.txt"));
        Assert.Equal(SyncState.UpToDate, pc.Engine.Status.State);
    }

    [Fact]
    public async Task A_revoked_sign_in_is_confirmed_once_more_and_then_signs_out()
    {
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        var signedOut = new TaskCompletionSource();
        pc.Engine.SignedOut += (_, _) => signedOut.TrySetResult();

        _server.Revoked = true;
        var failure = await Assert.ThrowsAsync<DriveApiException>(pc.SyncAsync);
        Assert.True(failure.IsUnauthorized);
        pc.Engine.Start();

        await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SyncState.SignedOut, pc.Engine.Status.State);
    }

    [Fact]
    public async Task Offline_the_engine_says_so_and_goes_on_when_the_server_is_back()
    {
        _server.AddFile("Später.txt", "kommt");
        var pc = Computer("PC");
        _server.Offline = true;
        pc.Engine.Start();
        await Until(() => pc.Engine.Status.State == SyncState.Offline);

        _server.Offline = false;
        pc.Engine.Kick();
        await Until(() => pc.Read("Später.txt") == "kommt");
    }

    [Fact]
    public async Task A_reset_of_the_feed_lists_from_the_start_and_removes_what_is_gone()
    {
        _server.AddFile("Bleibt.txt", "1");
        _server.AddFile("Geht.txt", "2");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();

        _server.Trash("Geht.txt");
        _server.ResetFeed();
        _server.AddFile("Neu.txt", "3");
        await pc.SyncTwiceAsync();

        Assert.False(pc.Exists("Geht.txt"));
        Assert.Equal("3", pc.Read("Neu.txt"));
        Assert.Equal("1", pc.Read("Bleibt.txt"));
        Assert.Single(pc.Trash.Recycled);
    }

    [Fact]
    public async Task A_server_without_the_feed_is_listed_instead()
    {
        _server.HasFeed = false;
        _server.AddFolder("Alt");
        _server.AddFile("Alt/Server.txt", "ohne Feed");
        var pc = Computer("PC", configure: options => options with { ListInterval = TimeSpan.Zero });
        pc.Write("Hier.txt", "von hier");

        await pc.SyncTwiceAsync();
        _server.Update("Alt/Server.txt", "geändert");
        await pc.SyncTwiceAsync();

        Assert.False(pc.Engine.HasFeed);
        Assert.True(pc.Engine.Status.HasNoFeed);
        Assert.Equal("geändert", pc.Read("Alt/Server.txt"));
        Assert.Equal("von hier", _server.Read("Hier.txt"));
    }

    [Fact]
    public async Task Selective_sync_removes_unchanged_copies_keeps_changes_and_brings_the_folder_back()
    {
        var fotos = _server.AddFolder("Fotos");
        _server.AddFile("Fotos/Alt.txt", "alt");
        _server.AddFile("Fotos/Bearbeitet.txt", "vorher");
        _server.AddFile("Dokument.txt", "immer hier");
        var excluded = new HashSet<long>();
        var pc = Computer("PC", excluded: () => excluded);
        await pc.SyncTwiceAsync();
        pc.Write("Fotos/Bearbeitet.txt", "hier geändert, noch nicht oben");

        excluded.Add(fotos);
        await pc.SyncAsync();

        Assert.False(pc.Exists("Fotos/Alt.txt"));
        Assert.True(pc.Exists("Fotos/Bearbeitet.txt"));
        Assert.Equal("vorher", _server.Read("Fotos/Bearbeitet.txt"));
        Assert.True(_server.Exists("Fotos/Alt.txt"));
        Assert.Equal("immer hier", pc.Read("Dokument.txt"));
        _server.AddFile("Fotos/Neu.txt", "nicht hier");
        await pc.SyncAsync();
        Assert.False(pc.Exists("Fotos/Neu.txt"));

        pc.Delete("Fotos");
        excluded.Clear();
        await pc.SyncTwiceAsync();
        Assert.Equal("alt", pc.Read("Fotos/Alt.txt"));
        Assert.Equal("nicht hier", pc.Read("Fotos/Neu.txt"));
        Assert.Equal(_server.Paths(), pc.Paths());
    }

    [Fact]
    public async Task Without_new_folders_a_folder_that_appears_in_a_partial_folder_stays_on_the_server_and_one_in_a_ticked_folder_comes()
    {
        _server.AddFolder("Projekte");
        var a = _server.AddFolder("Projekte/A");
        _server.AddFolder("Projekte/B");
        _server.AddFile("Projekte/A/a.txt", "a");
        _server.AddFile("Projekte/B/b.txt", "b");
        _server.AddFile("Projekte/lose.txt", "lose");
        _server.AddFile("Oben.txt", "oben");
        var included = new List<long> { a };
        var pc = Computer("PC", configure: o => o with { Selection = () => SyncSelection.Including(included), IncludeFolder = included.Add });
        var withSwitch = Computer("MIT", excluded: () => new HashSet<long> { _server.IdOf("Projekte/B") });
        await pc.SyncTwiceAsync();
        await withSwitch.SyncTwiceAsync();
        Assert.Equal(["Oben.txt", "Projekte/", "Projekte/A/", "Projekte/A/a.txt", "Projekte/lose.txt"], pc.Paths());

        // new on the server: inside the ticked A (comes), beside it in the partial Projekte and at the top (stay there – with the switch on they come)
        _server.AddFolder("Projekte/A/Neu");
        _server.AddFile("Projekte/A/Neu/n.txt", "n");
        _server.AddFolder("Projekte/Daneben");
        _server.AddFile("Projekte/Daneben/d.txt", "d");
        _server.AddFolder("Ganz neu");
        _server.AddFile("Ganz neu/g.txt", "g");
        _server.AddFile("Projekte/noch lose.txt", "lose");
        await pc.SyncTwiceAsync();
        await withSwitch.SyncTwiceAsync();
        Assert.True(pc.Exists("Projekte/A/Neu/n.txt"));
        Assert.True(pc.Exists("Projekte/noch lose.txt"));
        Assert.False(pc.Exists("Projekte/Daneben"));
        Assert.False(pc.Exists("Ganz neu"));
        Assert.True(withSwitch.Exists("Projekte/Daneben/d.txt"));
        Assert.True(withSwitch.Exists("Ganz neu/g.txt"));
        Assert.False(withSwitch.Exists("Projekte/B"));

        // made here at the top and moved here out of the ticked A into the partial Projekte: both included, so they stay
        pc.Write("Hier/h.txt", "hier");
        pc.Move("Projekte/A/Neu", "Projekte/Neu hier");
        await pc.SyncTwiceAsync();
        Assert.True(_server.Exists("Hier/h.txt"));
        Assert.True(_server.Exists("Projekte/Neu hier/n.txt"));
        Assert.Contains(_server.IdOf("Hier"), included);
        Assert.Contains(_server.IdOf("Projekte/Neu hier"), included);
        Assert.True(pc.Exists("Hier/h.txt"));
        Assert.True(pc.Exists("Projekte/Neu hier/n.txt"));

        // what a new selection would leave: the files changed here in it are named first
        pc.Write("Projekte/A/a.txt", "hier geändert");
        Assert.Equal(["Projekte/A/a.txt"], pc.Engine.UnsyncedLocalFiles(SyncSelection.Including(included.Where(id => id != a))));
    }

    [Fact]
    public async Task After_a_restart_the_state_database_tells_deletes_and_edits_made_meanwhile()
    {
        var deleted = _server.AddFile("Gelöscht während aus.txt", "1");
        _server.AddFile("Geändert dort.txt", "2");
        _server.AddFile("Unverändert.txt", "3");
        var pc = Computer("PC");
        await pc.SyncTwiceAsync();
        await pc.Engine.DisposeAsync();

        pc.Delete("Gelöscht während aus.txt");
        _server.Update("Geändert dort.txt", "2 neu");
        await pc.RestartAsync();
        var before = _server.Requests;
        var result = await pc.SyncTwiceAsync();

        Assert.True(_server.IsTrashed(deleted));
        Assert.Equal("2 neu", pc.Read("Geändert dort.txt"));
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.Deleted);
        Assert.True(_server.Requests - before < 20, $"{_server.Requests - before} requests after a restart");
    }

    [Fact]
    public async Task The_engine_on_its_own_picks_up_a_change_here_and_one_there()
    {
        var pc = Computer("PC");
        pc.Engine.Start();
        await Until(() => pc.Engine.Status.State == SyncState.UpToDate);

        pc.Write("Von hier.txt", "lokal");
        await Until(() => _server.Read("Von hier.txt") == "lokal");

        _server.AddFile("Von dort.txt", "Push");
        await Until(() => pc.Read("Von dort.txt") == "Push");
    }

    [Fact]
    public async Task Pausing_stops_the_engine_and_resuming_catches_up()
    {
        var pc = Computer("PC");
        pc.Engine.Start();
        await Until(() => pc.Engine.Status.State == SyncState.UpToDate);
        pc.Engine.SetPaused(true);
        Assert.Equal(SyncState.Paused, pc.Engine.Status.State);

        _server.AddFile("Während der Pause.txt", "wartet");
        await Task.Delay(800);
        Assert.False(pc.Exists("Während der Pause.txt"));

        pc.Engine.SetPaused(false);
        await Until(() => pc.Read("Während der Pause.txt") == "wartet");
    }

    /// <summary>
    /// The pause of the app saves the setting first, which asks for a pass, and pauses the engine right after it: a pass that is just starting must not slip past the pause.
    /// </summary>
    [Fact]
    public async Task A_pass_asked_for_right_before_the_pause_does_not_run_during_it()
    {
        var pc = Computer("PC");
        pc.Engine.Start();
        await Until(() => pc.Engine.Status.State == SyncState.UpToDate);

        for (var round = 0; round < 40; round++)
        {
            var name = $"Runde {round}.txt";
            pc.Engine.Kick();
            Thread.SpinWait(round * 200); // another moment of the starting pass each time
            pc.Engine.SetPaused(true);
            _server.AddFile(name, "wartet");
            await Task.Delay(60);
            Assert.False(pc.Exists(name), $"{name} came during the pause");
            pc.Engine.SetPaused(false);
            await Until(() => pc.Exists(name));
        }
    }

    [Fact]
    public async Task A_pause_ends_the_transfers_of_a_running_pass_and_begins_no_other()
    {
        var pc = Computer("PC");
        var asked = 0;
        var release = new TaskCompletionSource();
        _server.BeforeDownload = async cancelled =>
        {
            Interlocked.Increment(ref asked);
            await release.Task.WaitAsync(cancelled);
        };
        var names = Enumerable.Range(1, 8).Select(number => $"Datei {number}.txt").ToList();
        names.ForEach(name => _server.AddFile(name, name));
        pc.Engine.Start();
        await Until(() => Volatile.Read(ref asked) == pc.Options.MaxParallelTransfers);

        pc.Engine.SetPaused(true);
        release.SetResult();
        await Task.Delay(500);
        Assert.Equal(pc.Options.MaxParallelTransfers, Volatile.Read(ref asked));
        Assert.DoesNotContain(names, pc.Exists);
        Assert.Equal(SyncState.Paused, pc.Engine.Status.State);

        pc.Engine.SetPaused(false);
        await Until(() => names.All(pc.Exists));
    }

    [Fact]
    public async Task Resuming_before_the_paused_pass_ended_goes_on_with_the_sync()
    {
        var pc = Computer("PC");
        var states = new List<SyncState>();
        pc.Engine.StatusChanged += (_, status) =>
        {
            lock (states)
            {
                states.Add(status.State);
            }
        };
        var held = new TaskCompletionSource();
        var letGo = new TaskCompletionSource();
        _server.BeforeDownload = async cancelled =>
        {
            held.TrySetResult();
            await letGo.Task; // the cancelled request ends only after the resume
            cancelled.ThrowIfCancellationRequested();
        };
        _server.AddFile("Kurz pausiert.txt", "da");
        pc.Engine.Start();
        await held.Task.WaitAsync(TimeSpan.FromSeconds(15));

        pc.Engine.SetPaused(true);
        pc.Engine.SetPaused(false);
        letGo.SetResult();

        await Until(() => pc.Exists("Kurz pausiert.txt"));
        lock (states)
        {
            Assert.DoesNotContain(SyncState.Offline, states);
        }
    }

    [Fact]
    public void Conflict_names_keep_the_extension_and_say_who_and_when()
    {
        var when = new DateTimeOffset(2026, 12, 14, 15, 30, 0, TimeSpan.FromHours(1));
        var name = NameRules.ConflictName("Angebot.docx", "PC-TERMINAL", when);
        Assert.Matches(@"^Angebot \(Konflikt von PC-TERMINAL 2026-12-14 \d{4}\)\.docx$", name);
        Assert.EndsWith(" 2).docx", NameRules.ConflictName("Angebot.docx", "PC", when, 2));
        Assert.Null(NameRules.Problem(name));
        Assert.True(NameRules.ConflictName(new string('a', 300) + ".txt", "PC", when).Length <= NameRules.MaxLength);
        Assert.NotNull(NameRules.Problem("CON.txt"));
        Assert.NotNull(NameRules.Problem("a|b"));
        Assert.NotNull(NameRules.Problem("Ende."));
        Assert.True(IgnoreRules.IsIgnored("~$Brief.docx") && IgnoreRules.IsIgnored("x.TMP") && IgnoreRules.IsIgnored(".~lock.Tabelle.ods#"));
    }

    private TestComputer Computer(string name, Func<IReadOnlySet<long>>? excluded = null, Func<SyncOptions, SyncOptions>? configure = null)
    {
        var computer = new TestComputer(_data.Folder, name, _server, excluded, configure: configure);
        _computers.Add(computer);
        return computer;
    }

    private static async Task Until(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                Assert.Fail("The condition did not come true in time.");
            }

            await Task.Delay(50);
        }
    }
}
