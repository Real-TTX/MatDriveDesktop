using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using MatCloud.Contract;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop;

/// <summary>
/// "MatDrive.exe --self-test &lt;report file&gt;": the published program checks itself – everything trimming or single-file packaging could break silently: JSON of
/// the settings, the update manifest and the drive API (items, the feed, enums by name), SQLite (the state database), the local side of the sync (scan, SHA-256, a
/// download through a .matdrive-part file replaced at once), the protected token store, Windows shortcuts (COM) and the windows of the app. It runs in a fresh
/// temporary data folder (Program sets it), writes a report and ends with exit code 0 (all passed) or 1. CI runs it on every Windows build.
/// </summary>
internal static class SelfTest
{
    public const string Argument = "--self-test";

    public static async Task<int> RunAsync(string reportPath)
    {
        var report = new StringBuilder($"MatDrive {AppInfo.Version} self test, data folder {AppPaths.DataDirectory}{Environment.NewLine}");
        var failures = 0;
        TokenStore.UseMemoryForTests(true);

        async Task Check(string name, Func<Task<string>> check)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var note = await check();
                report.AppendLine($"ok    {name} ({watch.ElapsedMilliseconds} ms){(note.Length > 0 ? " – " + note : "")}");
            }
            catch (Exception exception)
            {
                failures++;
                report.AppendLine($"FAIL  {name}: {exception}");
            }
        }

        await Check("settings (JSON)", () =>
        {
            SettingsService.Update(settings => settings with { Theme = ThemeChoice.Dark, UploadLimitKilobytes = 512 });
            SettingsStore.Reset();
            var read = SettingsService.Get();
            Ensure(read is { Theme: ThemeChoice.Dark, UploadLimitKilobytes: 512 }, "settings did not survive a save");
            SettingsService.Update(settings => settings with { Theme = ThemeChoice.System, UploadLimitKilobytes = 0 });

            // the integration and the selection without new folders (enums by name, the computed selection not written)
            SettingsService.SetIntegration(IntegrationMode.AppOnly);
            SettingsService.SetSelection(SyncSelection.Including([5, 3]));
            SettingsStore.Reset();
            var again = SettingsService.Get();
            Ensure(again.Integration == IntegrationMode.AppOnly && again.Account.Selection.Equals(SyncSelection.Including([3, 5])), "integration or selection did not survive a save");
            SettingsService.SetIntegration(IntegrationMode.Integrated);
            SettingsService.SetSelection(SyncSelection.Everything);
            return Task.FromResult("");
        });

        await Check("update manifest (JSON)", () =>
        {
            const string json = """{"version":"0.1.9-20261215","channel":"release","buildNumber":9,"setup":"MatDriveSetup.exe","sha256":"AB","packages":{"win-x64":{"file":"MatDriveSetup.exe","sha256":"AB"}}}""";
            var manifest = new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") }.Content
                .ReadFromJsonAsync<UpdateManifest>().GetAwaiter().GetResult();
            Ensure(manifest is { BuildNumber: 9 } && UpdateService.PackageFor(manifest, "win-x64")?.File == "MatDriveSetup.exe", "manifest not read");
            return Task.FromResult("");
        });

        await Check("drive API (JSON: items, the feed, enums by name)", () =>
        {
            const string json = """
                {"cursor":"4711","hasMore":false,"reset":false,"changes":[
                  {"id":12,"removed":false,"item":{"id":12,"parentId":null,"kind":"folder","name":"Projekte","size":0,"createdAt":"2026-12-14T10:00:00Z","modifiedAt":"2026-12-14T10:00:00Z"}},
                  {"id":13,"removed":false,"item":{"id":13,"parentId":12,"kind":"File","name":"Plan.pdf","size":3,"etag":"\"77\"","sha256":"ab","createdAt":"2026-12-14T10:00:00Z","modifiedAt":"2026-12-14T10:00:00Z"}},
                  {"id":14,"removed":true,"item":null}]}
                """;
            var page = JsonSerializer.Deserialize<DriveChangePage>(json, DriveClient.Json);
            Ensure(page is { Cursor: "4711", Changes.Count: 3 } && page.Changes[0].Item!.Kind == DriveItemKind.Folder && page.Changes[1].Item!.ETag == "\"77\"", "feed not read");
            var body = JsonSerializer.Serialize(new DriveUploadRequest(10, 12, "a.txt"), DriveClient.Json);
            Ensure(body.Contains("\"onConflict\":\"Fail\"", StringComparison.Ordinal), "enum not written by name");
            Ensure(CloudApps.Find(CloudApps.Drive) is not null, "app id missing in the contract");
            return Task.FromResult("");
        });

        await Check("state database (SQLite) and the local side (scan, SHA-256, download through a part file)", async () =>
        {
            var root = Path.Combine(AppPaths.DataDirectory, "self-test-folder");
            using (var db = new StateDb(Path.Combine(AppPaths.DataDirectory, "self-test.db")))
            {
                db.ApplyRemote([new RemoteNode(1, null, EntryKind.File, "a.txt", 3, "\"1\"", null, DateTimeOffset.UtcNow, "Web")], [], cursor: "9");
                db.SaveBase(new BaseEntry(1, null, EntryKind.File, "a.txt", "a.txt", "\"1\"", null, DateTimeOffset.UtcNow, 3, 1, 3));
                Ensure(db.LoadRemote().Count == 1 && db.LoadBase()[1].Path == "a.txt" && db.GetMeta("Cursor") == "9", "state not read back");
            }

            using var replica = new FullSyncReplica(root, new SelfTestTrash());
            var bytes = "MatDrive"u8.ToArray();
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var entry = await replica.PutFileAsync("Ordner/Datei.txt", new RemoteFile(1, "Datei.txt", bytes.Length, "\"5\"", sha, DateTimeOffset.UtcNow.AddHours(-1)),
                new BytesContent(bytes), null, null, CancellationToken.None);
            var scanned = replica.Scan((_, _) => false, (_, _) => { });
            Ensure(entry.Size == bytes.Length && scanned.ContainsKey("Ordner/Datei.txt") && scanned.ContainsKey("Ordner"), "file not written or not scanned");
            Ensure(await replica.HashAsync("Ordner/Datei.txt", CancellationToken.None) == sha, "SHA-256 differs");
            return $"{scanned.Count} items";
        });

        await Check("install options (installer.json, arguments)", () =>
        {
            Ensure(InstallerOptions.Config is { Autostart.Default: true, DesktopShortcut: not null, AutomaticUpdates: not null }, "installer.json not read");
            var request = InstallerOptions.Parse([InstallerOptions.QuietArgument, "--autostart=no", "--desktop-shortcut=yes"]);
            Ensure(request is { Action: SetupAction.Install, Choices: { Autostart: false, DesktopShortcut: true } }, "arguments not read");
            return Task.FromResult("");
        });

        await Check("token store", () =>
        {
            TokenStore.UseMemoryForTests(false);
            try
            {
                var stored = TokenStore.Save("self-test", "geheim");
                Ensure(TokenStore.Read("self-test", stored) == "geheim", "token not read back");
                TokenStore.Delete("self-test");
            }
            finally
            {
                TokenStore.UseMemoryForTests(true);
            }

            return Task.FromResult("");
        });

        await Check("commands of the Explorer and Finder (arguments, matdrive:// addresses)", () =>
        {
            Ensure(AppCommands.FromArguments([AppCommands.ShareArgument, @"C:\Users\Anna\MatDrive\Plan.pdf"]) is { Kind: AppCommandKind.Share, Path: @"C:\Users\Anna\MatDrive\Plan.pdf" }, "--share not read");
            Ensure(AppCommands.FromUrl("matdrive://versions?id=12&request=a-1") is { Kind: AppCommandKind.Versions, ItemId: 12, RequestId: "a-1" }, "matdrive:// not read");
            var json = JsonSerializer.Serialize(new DriveLinkRequest("geheim1", false, DateTimeOffset.UnixEpoch, true, false, "x"), DriveClient.Json);
            Ensure(json.Contains("\"allowUpload\":true", StringComparison.Ordinal) && json.Contains("\"removePassword\":false", StringComparison.Ordinal), "link request not written");
            var person = JsonSerializer.Deserialize<DriveSharePerson>("""{"id":9,"email":"bert@example.com","name":"Bert","role":"Editor","createdAt":"2026-12-15T09:13:00+00:00"}""", DriveClient.Json);
            Ensure(person is { Role: DriveShareRole.Editor }, "role not read by name");
            Ensure(JsonSerializer.Serialize(new DriveCopyRequest(7), DriveClient.Json).Contains("\"parentId\":7", StringComparison.Ordinal), "copy request not written");
            return Task.FromResult("");
        });

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            // Windows 11's context menu: what CI put into the program (none in a build without the signing secrets) and the package manager after trimming (read only)
            await Check("Windows 11 context menu (payload, package manager)", () =>
            {
                var payload = Core.Platform.Windows.ShellPayload.FromAssembly();
                if (payload is not null)
                {
                    Ensure(payload.Library.Length > 10_000 && payload.Package.Length > 1_000, "the DLL or the package is missing");
                    Ensure(payload.Publisher.StartsWith("CN=", StringComparison.Ordinal) && Version.TryParse(payload.Version, out _), "certificate or version not read");
                }

#if WINDOWS
                _ = new Core.Platform.Windows.WindowsShellPackageSystem().RegisteredVersion(payload?.Publisher ?? "CN=Matthias Schmoldt");
#endif
                return Task.FromResult(payload is null ? "not in this build" : $"{payload.Version}, {payload.Publisher}");
            });
        }

        if (OperatingSystem.IsWindows())
        {
            await Check("Explorer context menu (registry of the user, a key of the self test)", () =>
            {
                const string key = @"Software\MatDriveSelfTest";
                try
                {
                    var registry = new Core.Platform.Windows.CurrentUserClasses(key + @"\Classes");
                    Core.Platform.Windows.ShellMenu.Register(registry, @"C:\Users\Anna\MatDrive", App.ExecutablePath);
                    Ensure(Core.Platform.Windows.ShellMenu.IsRegistered(registry, @"C:\Users\Anna\MatDrive", App.ExecutablePath), "the menu was not written");
                    Core.Platform.Windows.ShellMenu.Unregister(registry);
                    Ensure(registry.GetValue(Core.Platform.Windows.ShellMenu.VerbKey(folders: false), "MUIVerb") is null, "the menu did not go");
                }
                finally
                {
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
                }

                return Task.FromResult("");
            });

            await Check("shortcut (COM)", () =>
            {
                var link = Path.Combine(AppPaths.DataDirectory, "MatDrive.lnk");
                Core.Platform.Windows.ShellLink.Write(link, App.ExecutablePath, AppPaths.DataDirectory, "Selbsttest", App.ExecutablePath);
                Ensure(File.Exists(link) && new FileInfo(link).Length > 0, "no .lnk written");
                return Task.FromResult("");
            });

            await Check("files on demand (cldapi.dll, the shell's sync root types, identities)", () =>
            {
                var identity = PlaceholderIdentity.ForFile(7, "\"5\"", new string('a', 64));
                Ensure(PlaceholderIdentity.Parse(identity.ToBytes()) == identity, "identity not read back");
                Ensure(System.Runtime.InteropServices.NativeLibrary.TryLoad("cldapi.dll", out var library), "cldapi.dll missing");
                System.Runtime.InteropServices.NativeLibrary.Free(library);
                Ensure(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) && Core.Platform.Windows.CloudFiles.CloudSyncRoot.ProjectionWorks(), "the WinRT projection of StorageProvider is gone");
                return Task.FromResult(CloudFilesRules.Decide(FilesOnDemand.Probe(AppPaths.DataDirectory), true).Mode.ToString());
            });
        }

        await Check("windows and bindings", async () =>
        {
            SampleData.SignIn(Path.Combine(AppPaths.DataDirectory, "self-test-folder"));
            SyncService.SampleForSnapshots = SampleData.View();
            try
            {
                var window = new MainWindow();
                window.Show();
                await Settle();
                Ensure(window.OverviewPage.StateTile.Value.Length > 0, "the overview shows no state");
                window.ShowActivity();
                await Settle();
                Ensure(window.ActivityPage.Table.Items.Count == SyncService.Activity.Count, "activity not listed");
                window.ShowSelection();
                await Settle();
                await window.SelectionPage.Tree.Loading;
                Ensure(window.SelectionPage.Tree.Rows.Count == SyncService.RemoteFolders().Count(f => f.ParentId is null), "folders not listed");
                window.ShowFiles();
                await window.FilesPage.Loading;
                await Settle();
                Ensure(window.FilesPage.Rows.Count > 0 && window.FilesPage.ShowsPresence, "the files of the sample drive not listed");
                Ensure(window.FilesPage.Table.RealizedCount is > 0 and <= 60, "the list of the files is not virtualized");
                Ensure(FilesService.CachedFolder(null) is not null, "the folder shown is not kept for the next visit");
                var items = SampleDrive.Items();
                var share = new Dialogs.ShareDialog(items.First(i => i.Id == SampleDrive.SharedFolderId));
                share.Show();
                await share.Loading;
                await Settle();
                Ensure(share.LinkRows.Count == 1 && share.PersonRows.Count == 2, "the sharing not shown");
                share.Close();
                var versions = new Dialogs.VersionsDialog(items.First(i => i.Id == SampleDrive.OfferId));
                versions.Show();
                await versions.Loading;
                await Settle();
                Ensure(versions.Versions.Count == 4, "the versions not listed");
                versions.Close();
                window.ShowSettings(Pages.SettingsPage.AccountTab);
                await Settle();
                window.ShowAbout();
                await Settle();
                var setup = new Setup.SyncSetupWindow();
                setup.Show();
                await Settle();
                setup.SetFolder(AccountService.DefaultFolder);
                setup.GoTo(Setup.SyncSetupStep.Summary);
                await Settle();
                Ensure(setup.SummarySelection.Length > 0, "the setup shows no summary");
                setup.Close();
                window.IsExiting = true;
                window.Close();
                using var mark = Tray.TrayIcon.Mark(template: false);
                foreach (var state in Enum.GetValues<SyncState>())
                {
                    using var icon = Tray.TrayIcons.Draw(mark, state, template: false);
                }
            }
            finally
            {
                SyncService.SampleForSnapshots = null;
            }

            return "";
        });

        await File.WriteAllTextAsync(reportPath, report.AppendLine(failures == 0 ? "PASSED" : $"FAILED ({failures})").ToString());

        // The temporary data folder goes again (unless the report was written into it).
        if (!Path.GetFullPath(reportPath).StartsWith(Path.GetFullPath(AppPaths.DataDirectory), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                Directory.Delete(AppPaths.DataDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task Settle()
    {
        for (var round = 0; round < 10; round++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(30);
        }
    }

    /// <summary>The self test never touches the system's trash.</summary>
    private sealed class SelfTestTrash : IRecycleBin
    {
        public void Recycle(string fullPath) => throw new InvalidOperationException("the self test recycles nothing");
    }

    private sealed class BytesContent(byte[] bytes) : IRemoteContent
    {
        public async Task<DownloadResult> CopyToAsync(Stream destination, long offset, IProgress<long>? progress, CancellationToken ct)
        {
            await destination.WriteAsync(bytes.AsMemory((int)offset), ct);
            return new DownloadResult("\"5\"", false, bytes.Length - offset);
        }
    }
}
