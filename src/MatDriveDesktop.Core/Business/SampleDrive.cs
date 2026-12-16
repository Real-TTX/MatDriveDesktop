using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// Anna's drive for the snapshots and the UI tests that show the sample (<see cref="SampleView.Drive"/>): <c>/api/v1/drive</c> in memory, read only – the folders of
/// <see cref="SampleData.Folders"/> with a few files, Zuletzt, Mit Stern, the trash, a search, the sharing of "Umbau 2026" and "Angebot Küche.pdf" and the versions of
/// "Angebot Küche.pdf". Times are relative to <see cref="AppClock.Now"/> (pinned in the snapshots). A change answers 403: the sample never changes.
/// </summary>
public sealed class SampleDrive : HttpMessageHandler
{
    /// <summary>The folder "Umbau 2026" (shared with a link and two people).</summary>
    public const long SharedFolderId = 2;

    /// <summary>"Angebot Küche.pdf" (four versions, a link).</summary>
    public const long OfferId = 40;

    /// <summary>"Lebenslauf.pdf": only online (Windows' files on demand).</summary>
    public const long OnlineOnlyId = 22;

    private static readonly long[] RecentIds = [40, 20, 41, 23];
    private static readonly long[] StarredIds = [2, 21];

    /// <summary>Where a sample item is on this computer: the photo archive is not selected, the CV only online, the rest here.</summary>
    public static LocalPresence Presence(long id) => id switch
    {
        7 or 70 => LocalPresence.NotSelected,
        OnlineOnlyId => LocalPresence.OnlineOnly,
        _ => LocalPresence.Here,
    };

    /// <summary>Every item of the sample (the trash included), built against the clock now.</summary>
    public static IReadOnlyList<DriveItem> Items()
    {
        var now = AppClock.Now;
        var items = SampleData.Folders.Select(f => Folder(f.Id, f.ParentId, f.Name, now.AddDays(-f.Id))).ToList();
        items.AddRange(
        [
            File(20, null, "Notizen.docx", 48_640, now.AddMinutes(-8), "ANNA-PC", 7),
            File(21, null, "Haushaltsbuch 2026.xlsx", 186_420, now.AddHours(-3), "Web", 31, starred: true),
            File(OnlineOnlyId, null, "Lebenslauf.pdf", 1_244_800, now.AddDays(-12), "Web", 2),
            File(23, null, "Präsentation Kunde.pptx", 8_420_000, now.AddDays(-1).AddHours(-2), "BÜRO-MAC", 5),
            File(30, 1, "Projektplan.xlsx", 92_160, now.AddDays(-2), "ANNA-PC", 12),
            File(OfferId, 2, "Angebot Küche.pdf", 421_888, now.AddMinutes(-12), "ANNA-PC", 4),
            File(41, 2, "Grundriss EG.pdf", 18_400_000, now.AddMinutes(-40), "Web", 2),
            File(42, 2, "Fliesen.jpg", 3_200_000, now.AddDays(-3), "iPhone von Anna", 1),
            File(43, 2, "Kostenaufstellung.txt", 4_200, now.AddDays(-4), "ANNA-PC", 3),
            File(50, 3, "Familie 2026.jpg", 5_600_000, now.AddDays(-20), "iPhone von Anna", 1),
            File(60, 4, "Strand.jpg", 4_100_000, now.AddDays(-110), "iPhone von Anna", 1),
            File(70, 7, "Hochzeit.zip", 2_150_000_000, now.AddDays(-400), "Web", 1),
            File(80, 6, "Strom Dezember.pdf", 90_112, now.AddMinutes(-3), "ANNA-PC", 1),
            File(81, 6, "Internet November.pdf", 65_536, now.AddHours(-2), "ANNA-PC", 1),
            File(90, null, "Alter Entwurf.docx", 33_000, now.AddDays(-6), "ANNA-PC", 3) with { IsTrashed = true, TrashedAt = now.AddDays(-1) },
            File(91, 2, "Scan 0815.pdf", 820_000, now.AddDays(-9), "Web", 1) with { IsTrashed = true, TrashedAt = now.AddHours(-5) },
        ]);
        return items.Select(i => i with { Location = LocationOf(i, items) }).ToList();
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = ParseQuery(request.RequestUri.Query);
        var rest = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(3).ToArray(); // api v1 drive …
        var items = Items();
        DriveItem? Find(string id) => items.FirstOrDefault(i => i.Id == long.Parse(id, CultureInfo.InvariantCulture));
        var response = (request.Method.Method, rest) switch
        {
            ("GET", ["items"]) => Listing(items, query.GetValueOrDefault("parentId") is { Length: > 0 } parent ? long.Parse(parent, CultureInfo.InvariantCulture) : null),
            ("GET", ["items", var id]) => Find(id) is { } item ? Json(item with { Ancestors = Ancestors(item, items), WebUrl = WebUrl(item) }) : NotFound(),
            ("GET", ["items", var id, "shares"]) => Find(id) is { IsTrashed: false } item ? Json(Shares(item)) : NotFound(),
            ("GET", ["items", var id, "versions"]) => Find(id) is { Kind: DriveItemKind.File } item ? Json(new DriveVersionList(item.Id, Versions(item))) : NotFound(),
            ("GET", ["recent"]) => Json(Page(RecentIds.Select(id => items.First(i => i.Id == id)))),
            ("GET", ["starred"]) => Json(Page(StarredIds.Select(id => items.First(i => i.Id == id)))),
            ("GET", ["trash"]) => Json(Page(items.Where(i => i.IsTrashed))),
            ("GET", ["search"]) => Json(Page(items.Where(i => !i.IsTrashed && i.Name.Contains(query.GetValueOrDefault("q") ?? "\u0000", StringComparison.CurrentCultureIgnoreCase)))),
            ("GET", ["quota"]) => Json(new DriveQuota(3_650_000_000, 10_737_418_240, 853_000, 120_000_000, 10_737_418_240, DriveContract.MaxSimpleUploadBytes, DriveContract.ChunkBytes)),
            _ => Json(new DriveConflict(T("Im Beispiel ändert sich nichts.", "Nothing changes in the sample."), null, null), HttpStatusCode.Forbidden),
        };
        return Task.FromResult(response);
    }

    /// <summary>The sharing of the sample: "Umbau 2026" with a link (password, until the end of the year, upload) and two people; "Angebot Küche.pdf" with a plain link.</summary>
    public static DriveShares Shares(DriveItem item)
    {
        var now = AppClock.Now;
        var url = WebUrl(item);
        return item.Id switch
        {
            SharedFolderId => new DriveShares(url,
            [
                new DriveLink(5, $"{SampleData.Server}/Drive/l/4f9c2a7be1d04c6a9e3f51b2c8d7a6e0", true, new DateTimeOffset(now.Year, 12, 31, 22, 59, 59, TimeSpan.Zero), true, true,
                    "Für die Handwerker", 3, 1, now.AddDays(-2)),
            ],
            [
                new DriveSharePerson(9, "bert@example.com", "Bert Krämer", DriveShareRole.Editor, now.AddDays(-2)),
                new DriveSharePerson(11, "carla@example.com", "Carla Wolf", DriveShareRole.Viewer, now.AddDays(-1)),
            ], true),
            OfferId => new DriveShares(url,
                [new DriveLink(6, $"{SampleData.Server}/Drive/l/9b1e7d3c5a2f48e6b0c4d8a1f3e5b7c9", false, null, false, true, null, 12, 4, now.AddHours(-20))], [], true),
            _ => new DriveShares(url, [], [], true),
        };
    }

    /// <summary>The versions of the sample files ("Angebot Küche.pdf": four, one restored).</summary>
    public static IReadOnlyList<DriveVersion> Versions(DriveItem item)
    {
        var now = AppClock.Now;
        if (item.Id != OfferId)
        {
            return [new DriveVersion(item.Id * 100, item.Version ?? 1, item.Size, item.ETag ?? "\"1\"", item.Sha256 ?? "", item.ModifiedAt, item.ModifiedBy, null, true, item.ModifiedAt, "upload", "Anna Berger")];
        }

        return
        [
            new DriveVersion(4004, 4, 421_888, "\"4004\"", new string('d', 64), now.AddHours(-2), SampleData.DeviceName, "matdrive", true, now.AddMinutes(-12), "app", "Anna Berger"),
            new DriveVersion(4003, 3, 418_304, "\"4003\"", new string('c', 64), now.AddDays(-1).AddHours(-5), "Web", null, false, now.AddDays(-1).AddHours(-5), "upload", "Bert Krämer"),
            new DriveVersion(4002, 2, 402_432, "\"4002\"", new string('b', 64), now.AddDays(-3), SampleData.DeviceName, "matdrive", false, now.AddDays(-3), "restore", "Anna Berger"),
            new DriveVersion(4001, 1, 397_312, "\"4001\"", new string('a', 64), now.AddDays(-8), "Web", null, false, now.AddDays(-8), "upload", "Anna Berger", KeepForever: true),
        ];
    }

    private static string WebUrl(DriveItem item) =>
        $"{SampleData.Server}/Drive/drive/{(item.Kind == DriveItemKind.Folder ? "folder" : "item")}/{item.Id.ToString(CultureInfo.InvariantCulture)}";

    private static DriveItem Folder(long id, long? parent, string name, DateTimeOffset modified) => new()
    {
        Id = id,
        ParentId = parent,
        Kind = DriveItemKind.Folder,
        Name = name,
        CreatedAt = modified,
        ModifiedAt = modified,
        ModifiedBy = "Web",
        IsStarred = StarredIds.Contains(id),
    };

    private static DriveItem File(long id, long? parent, string name, long size, DateTimeOffset modified, string by, int version, bool starred = false) => new()
    {
        Id = id,
        ParentId = parent,
        Kind = DriveItemKind.File,
        Name = name,
        Size = size,
        ETag = $"\"{id * 100 + version}\"",
        Sha256 = new string((char)('a' + (int)(id % 6)), 64),
        Version = version,
        CreatedAt = modified.AddDays(-version),
        ModifiedAt = modified,
        ModifiedBy = by,
        IsStarred = starred || StarredIds.Contains(id),
    };

    private static string LocationOf(DriveItem item, IReadOnlyList<DriveItem> items) => "/" + string.Join('/', Ancestors(item, items).Select(c => c.Name));

    private static List<DriveCrumb> Ancestors(DriveItem item, IReadOnlyList<DriveItem> items)
    {
        var crumbs = new List<DriveCrumb>();
        for (var parent = item.ParentId; parent is { } id && items.FirstOrDefault(i => i.Id == id) is { } above; parent = above.ParentId)
        {
            crumbs.Insert(0, new DriveCrumb(above.Id, above.Name));
        }

        return crumbs;
    }

    private static HttpResponseMessage Listing(IReadOnlyList<DriveItem> items, long? parentId)
    {
        var children = items.Where(i => i.ParentId == parentId && !i.IsTrashed)
            .OrderBy(i => i.Kind == DriveItemKind.Folder ? 0 : 1).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var folder = parentId is { } id ? items.FirstOrDefault(i => i.Id == id) : null;
        return Json(new DriveListing(folder, folder is null ? [] : Ancestors(folder, items), children, children.Count, 0, children.Count));
    }

    private static DriveItemPage Page(IEnumerable<DriveItem> items)
    {
        var list = items.ToList();
        return new DriveItemPage(list, list.Count, 0, list.Count);
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "", StringComparer.OrdinalIgnoreCase);

    private static HttpResponseMessage NotFound() => Json(new DriveConflict(T("Nicht gefunden.", "Not found."), null, null), HttpStatusCode.NotFound);

    private static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, DriveClient.Json), Encoding.UTF8, "application/json"),
    };
}
