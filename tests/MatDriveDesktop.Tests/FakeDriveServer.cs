using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;

namespace MatDriveDesktop.Tests;

/// <summary>
/// <c>/api/v1/drive</c> in memory (docs/DESIGN.md, MatDrive's AppApi = MatCloud's DriveContract): items with stable ids, versions with ETags, PUT with If-Match
/// (428 without, 412 with the current item), new files (409 when the name is taken), folders, rename, move, trash, uploads in pieces (resumable), the quota (507),
/// the change feed with its cursor (every change of a node gets the next number; a trashed node is "removed"; <see cref="ResetFeed"/> answers a too old cursor
/// with reset) and the wait for changes, the sign-in of a standalone MatDrive (device start/poll) and its info. Basic auth with one account.
/// What the tests do "in the browser" goes through the methods of this class (<see cref="AddFile"/>, <see cref="Update"/> …).
/// </summary>
internal sealed class FakeDriveServer : HttpMessageHandler
{
    public const string Url = "https://drive.test";
    public const string Email = "admin@example.com";
    public const string Password = "app-password-1";

    private readonly object _gate = new();
    private readonly Dictionary<long, Node> _nodes = [];
    private readonly Dictionary<Guid, Upload> _uploads = [];
    private long _nextId = 100;
    private long _nextVersion = 1000;
    private long _sequence;
    private long _resetBelow;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _chunksToFail;

    /// <summary>The server has the change feed (false: an older MatDrive – 404 on /changes).</summary>
    public bool HasFeed { get; set; } = true;

    /// <summary>The space of the account (null: no limit): an upload beyond answers 507.</summary>
    public long? QuotaBytes { get; set; }

    /// <summary>GET /items/{id} names the folders above the item (an older server does not).</summary>
    public bool SendsAncestors { get; set; } = true;

    /// <summary>How many listings of a folder were asked (the tree loads lazily).</summary>
    public int Listings { get; private set; }

    /// <summary>Every request answers 401 (the app password was revoked).</summary>
    public bool Revoked { get; set; }

    /// <summary>The server cannot be reached (every request throws like a dead network).</summary>
    public bool Offline { get; set; }

    /// <summary>The chunk size the server names for uploads in pieces.</summary>
    public int ChunkBytes { get; set; } = 64;

    public int Requests { get; private set; }

    public int ChunksReceived { get; private set; }

    public List<string> Log { get; } = [];

    /// <summary>The next <paramref name="count"/> chunks break the connection (after the server kept nothing of them).</summary>
    public void FailNextChunks(int count) => _chunksToFail = count;

    /// <summary>The chunk after <paramref name="received"/> chunks breaks the connection once.</summary>
    public int? FailAfterChunks { get; set; }

    /// <summary>Runs before a PUT of content is answered (another device saves in between: the PUT then gets 412).</summary>
    public Action? BeforeSave { get; set; }

    /// <summary>How many downloads asked for a range (a resumed download).</summary>
    public int RangeRequests { get; private set; }

    /// <summary>Cursors older than now are too old (the tombstones are gone): the next request with one answers reset.</summary>
    public void ResetFeed()
    {
        lock (_gate)
        {
            _resetBelow = _sequence + 1;
            // what was deleted for good leaves no trace any more
            foreach (var gone in _nodes.Values.Where(n => n.Trashed).Select(n => n.Id).ToList())
            {
                _nodes.Remove(gone);
            }
        }
    }

    // ---- "the browser": changes on the server ----

    public long AddFolder(string path)
    {
        lock (_gate)
        {
            var (parent, name) = ParentAndName(path);
            var node = NewNode(parent, name, isFolder: true);
            return node.Id;
        }
    }

    public long AddFile(string path, string text, DateTimeOffset? modified = null) => AddFile(path, Encoding.UTF8.GetBytes(text), modified);

    public long AddFile(string path, byte[] bytes, DateTimeOffset? modified = null)
    {
        lock (_gate)
        {
            var (parent, name) = ParentAndName(path);
            var node = NewNode(parent, name, isFolder: false);
            SetContent(node, bytes, "Web", modified);
            return node.Id;
        }
    }

    public void Update(string path, string text)
    {
        lock (_gate)
        {
            SetContent(Find(path) ?? throw new InvalidOperationException(path), Encoding.UTF8.GetBytes(text), "Web", null);
        }
    }

    public void Rename(string path, string name)
    {
        lock (_gate)
        {
            var node = Find(path) ?? throw new InvalidOperationException(path);
            node.Name = name;
            Touch(node);
        }
    }

    public void Move(string path, string? folder)
    {
        lock (_gate)
        {
            var node = Find(path) ?? throw new InvalidOperationException(path);
            node.ParentId = folder is null ? null : Find(folder)!.Id;
            Touch(node);
        }
    }

    public void Trash(string path)
    {
        lock (_gate)
        {
            var node = Find(path) ?? throw new InvalidOperationException(path);
            node.Trashed = true;
            Touch(node);
        }
    }

    public string? Read(string path)
    {
        lock (_gate)
        {
            return Find(path) is { IsFolder: false } node ? Encoding.UTF8.GetString(node.Content) : null;
        }
    }

    public byte[]? ReadBytes(string path)
    {
        lock (_gate)
        {
            return Find(path) is { IsFolder: false } node ? node.Content : null;
        }
    }

    public bool Exists(string path)
    {
        lock (_gate)
        {
            return Find(path) is not null;
        }
    }

    public bool IsTrashed(long id)
    {
        lock (_gate)
        {
            return _nodes.TryGetValue(id, out var node) && node.Trashed;
        }
    }

    public long IdOf(string path)
    {
        lock (_gate)
        {
            return Find(path)?.Id ?? throw new InvalidOperationException(path);
        }
    }

    /// <summary>Every live path (folders end with '/').</summary>
    public IReadOnlyList<string> Paths()
    {
        lock (_gate)
        {
            return _nodes.Values.Where(n => IsLive(n)).Select(n => PathOf(n) + (n.IsFolder ? "/" : "")).Order(StringComparer.Ordinal).ToList();
        }
    }

    public int Versions(string path)
    {
        lock (_gate)
        {
            return Find(path)?.Version ?? 0;
        }
    }

    // ---- HTTP ----

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Offline)
        {
            throw new HttpRequestException("Der Server ist nicht erreichbar (Test).");
        }

        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var method = request.Method.Method;
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        Requests++;
        lock (_gate)
        {
            Log.Add($"{method} {path}");
        }

        if (path == "/api/health")
        {
            return Json(new { status = "ok", app = "matdrive", version = "1.0.0" });
        }

        if (path == DriveRoutes.Info)
        {
            return Json(new DriveServerInfo("MatDrive", "1.0.0", true));
        }

        if (path == DriveRoutes.DeviceStart)
        {
            return Json(new DriveDeviceStart("device-1", "ABCD-1234", $"{Url}/Account/Apps/Link?code=ABCD-1234", 1, 600));
        }

        if (path == DriveRoutes.DevicePoll)
        {
            return Json(new DriveDevicePoll("done", Email, "Anna", Password));
        }

        if (Revoked || !Authorized(request))
        {
            return Error(HttpStatusCode.Unauthorized, "Bitte anmelden.");
        }

        if (path == DriveContract.ChangesWait)
        {
            return await WaitAsync(query["cursor"], int.Parse(query["timeout"] ?? "55", CultureInfo.InvariantCulture), cancellationToken);
        }

        if (method == "POST" && path.EndsWith("/files", StringComparison.Ordinal) && BeforeCreateFile is { } before)
        {
            await before(cancellationToken); // outside the lock: the test holds an upload while it looks at the page
        }

        if (method == "GET" && path.EndsWith("/content", StringComparison.Ordinal) && BeforeDownload is { } beforeDownload)
        {
            await beforeDownload(cancellationToken);
        }

        lock (_gate)
        {
            return Route(method, path, query, body, request);
        }
    }

    /// <summary>Runs before the content of a file is answered (a test holds the downloads in between).</summary>
    public Func<CancellationToken, Task>? BeforeDownload { get; set; }

    /// <summary>Runs before a new file is taken (a test holds the upload in between).</summary>
    public Func<CancellationToken, Task>? BeforeCreateFile { get; set; }

    private HttpResponseMessage Route(string method, string path, System.Collections.Specialized.NameValueCollection query, byte[] body, HttpRequestMessage request)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries); // api v1 drive …
        var rest = parts.Skip(3).ToArray();
        switch (method, rest)
        {
            case ("GET", ["changes"]):
                return HasFeed ? Changes(query["cursor"], int.Parse(query["limit"] ?? "500", CultureInfo.InvariantCulture)) : Error(HttpStatusCode.NotFound, "Nicht gefunden.");
            case ("GET", ["quota"]):
                return Json(new DriveQuota(Used(), QuotaBytes, 0, 0, long.MaxValue, DriveContract.MaxSimpleUploadBytes, ChunkBytes));
            case ("GET", ["items"]):
                return Listing(Long(query["parentId"]), int.Parse(query["offset"] ?? "0", CultureInfo.InvariantCulture), int.Parse(query["limit"] ?? "200", CultureInfo.InvariantCulture));
            case ("GET", ["items", var id]):
                return _nodes.TryGetValue(long.Parse(id, CultureInfo.InvariantCulture), out var item) && (IsLive(item) || item.Trashed)
                    ? Json(ToItem(item) with { Ancestors = SendsAncestors ? AncestorsOf(item) : null, WebUrl = SendsWebUrl ? WebUrlOf(item) : null })
                    : NotFound();
            case ("GET", ["items", var id, "content"]):
                return Content(long.Parse(id, CultureInfo.InvariantCulture), request);
            case ("PUT", ["items", var id, "content"]):
                return SaveVersion(long.Parse(id, CultureInfo.InvariantCulture), request.Headers.TryGetValues("If-Match", out var match) ? match.First() : null, body);
            case ("POST", ["items", var id, "rename"]):
                return RenameItem(long.Parse(id, CultureInfo.InvariantCulture), Read<DriveRenameRequest>(body).Name);
            case ("POST", ["items", var id, "move"]):
                return MoveItem(long.Parse(id, CultureInfo.InvariantCulture), Read<DriveMoveRequest>(body).ParentId);
            case ("POST", ["items", var id, "copy"]):
                return CopyItem(long.Parse(id, CultureInfo.InvariantCulture), Read<DriveCopyRequest>(body));
            case ("POST", ["items", var id, "trash"]):
                return TrashItem(long.Parse(id, CultureInfo.InvariantCulture));
            case ("POST", ["items", var id, "restore"]):
                return RestoreItem(long.Parse(id, CultureInfo.InvariantCulture));
            case ("DELETE", ["items", var id]):
                return DeleteItem(long.Parse(id, CultureInfo.InvariantCulture));
            case ("POST" or "DELETE", ["items", var id, "star"]):
                return StarItem(long.Parse(id, CultureInfo.InvariantCulture), method == "POST");
            case ("GET", ["items", var id, "versions"]):
                return VersionList(long.Parse(id, CultureInfo.InvariantCulture));
            case ("GET", ["items", var id, "versions", var version, "content"]):
                return VersionContent(long.Parse(id, CultureInfo.InvariantCulture), long.Parse(version, CultureInfo.InvariantCulture));
            case ("POST", ["items", var id, "versions", var version, "restore"]):
                return RestoreVersion(long.Parse(id, CultureInfo.InvariantCulture), long.Parse(version, CultureInfo.InvariantCulture));
            case ("GET", ["items", var id, "shares"]):
                return SharesOf(long.Parse(id, CultureInfo.InvariantCulture));
            case ("POST", ["items", var id, "links"]):
                return SaveLink(long.Parse(id, CultureInfo.InvariantCulture), null, Read<DriveLinkRequest>(body));
            case ("PUT", ["items", var id, "links", var link]):
                return SaveLink(long.Parse(id, CultureInfo.InvariantCulture), long.Parse(link, CultureInfo.InvariantCulture), Read<DriveLinkRequest>(body));
            case ("DELETE", ["items", var id, "links", var link]):
                return DeleteLink(long.Parse(id, CultureInfo.InvariantCulture), long.Parse(link, CultureInfo.InvariantCulture));
            case ("POST", ["items", var id, "people"]):
                return SharePerson(long.Parse(id, CultureInfo.InvariantCulture), Read<DriveShareRequest>(body));
            case ("PUT", ["items", var id, "people", var share]):
                return ChangePerson(long.Parse(id, CultureInfo.InvariantCulture), long.Parse(share, CultureInfo.InvariantCulture), Read<DriveShareRoleRequest>(body).Role);
            case ("DELETE", ["items", var id, "people", var share]):
                return RemovePerson(long.Parse(id, CultureInfo.InvariantCulture), long.Parse(share, CultureInfo.InvariantCulture));
            case ("GET", ["search"]):
                return Page(_nodes.Values.Where(n => IsLive(n) && n.Name.Contains(query["q"] ?? "\u0000", StringComparison.CurrentCultureIgnoreCase)));
            case ("GET", ["recent"]):
                return Page(_nodes.Values.Where(n => IsLive(n) && !n.IsFolder).OrderByDescending(n => n.Modified).Take(int.Parse(query["limit"] ?? "50", CultureInfo.InvariantCulture)));
            case ("GET", ["starred"]):
                return Page(_nodes.Values.Where(n => IsLive(n) && n.Starred));
            case ("GET", ["trash"]):
                return Page(_nodes.Values.Where(n => n.Trashed).OrderByDescending(n => n.TrashedAt));
            case ("POST", ["files"]):
                return CreateFile(Long(query["parentId"]), query["name"] ?? "", query["onConflict"] == "Rename", body);
            case ("POST", ["folders"]):
                return CreateFolder(Read<DriveFolderRequest>(body));
            case ("POST", ["uploads"]):
                return StartUpload(Read<DriveUploadRequest>(body));
            case ("GET", ["uploads", var token]):
                return _uploads.TryGetValue(Guid.Parse(token), out var upload) ? Json(State(upload)) : NotFound();
            case ("PUT", ["uploads", var token, "chunk"]):
                return Chunk(Guid.Parse(token), long.Parse(query["offset"] ?? "0", CultureInfo.InvariantCulture), body);
            case ("POST", ["uploads", var token, "finish"]):
                return FinishUpload(Guid.Parse(token));
            case ("DELETE", ["uploads", var token]):
                return _uploads.Remove(Guid.Parse(token)) ? new HttpResponseMessage(HttpStatusCode.NoContent) : NotFound();
            default:
                return Error(HttpStatusCode.NotFound, $"{method} {path} gibt es nicht.");
        }
    }

    // ---- the feed ----

    private HttpResponseMessage Changes(string? cursorText, int limit)
    {
        var cursor = long.TryParse(cursorText, out var parsed) ? parsed : 0;
        if (cursor > 0 && cursor < _resetBelow - 1)
        {
            return Json(new DriveChangePage(DriveContract.StartCursor, false, true, []));
        }

        var fromStart = cursor == 0;
        var changed = _nodes.Values.Where(n => n.Change > cursor && (!fromStart || IsLive(n))).OrderBy(n => n.Change).ToList();
        var page = changed.Take(limit).ToList();
        var next = page.Count > 0 ? page[^1].Change : Math.Max(cursor, fromStart ? _sequence : cursor);
        var changes = page.Select(n => n.Trashed ? new DriveChange(n.Id, true, null) : new DriveChange(n.Id, false, ToItem(n))).ToList();
        return Json(new DriveChangePage(next.ToString(CultureInfo.InvariantCulture), changed.Count > page.Count, false, changes));
    }

    private async Task<HttpResponseMessage> WaitAsync(string? cursorText, int timeout, CancellationToken ct)
    {
        var cursor = long.TryParse(cursorText, out var parsed) ? parsed : 0;
        Task changed;
        lock (_gate)
        {
            if (_sequence > cursor)
            {
                return Json(new DriveChangesWait(true, _sequence.ToString(CultureInfo.InvariantCulture)));
            }

            changed = _changed.Task;
        }

        var done = await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(Math.Min(timeout, 2)), ct));
        lock (_gate)
        {
            return Json(new DriveChangesWait(done == changed, _sequence.ToString(CultureInfo.InvariantCulture)));
        }
    }

    // ---- items ----

    private HttpResponseMessage Listing(long? parentId, int offset, int limit)
    {
        Listings++;
        var items = _nodes.Values.Where(n => n.ParentId == parentId && !n.Trashed).OrderBy(n => n.IsFolder ? 0 : 1).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var page = items.Skip(offset).Take(limit).Select(ToItem).ToList();
        var folder = parentId is { } id && _nodes.TryGetValue(id, out var node) ? ToItem(node) : null;
        return Json(new DriveListing(folder, [], page, items.Count, offset, limit));
    }

    private HttpResponseMessage Content(long id, HttpRequestMessage request)
    {
        if (Live(id) is not { IsFolder: false } node)
        {
            return NotFound();
        }

        var bytes = node.Content;
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (request.Headers.Range?.Ranges.FirstOrDefault() is { From: { } from })
        {
            if (from >= bytes.Length && bytes.Length > 0)
            {
                return Error(HttpStatusCode.RequestedRangeNotSatisfiable, "Bereich passt nicht.");
            }

            response.StatusCode = HttpStatusCode.PartialContent;
            RangeRequests++;
            bytes = bytes[(int)from..];
        }

        response.Content = new ByteArrayContent(bytes);
        response.Headers.ETag = new EntityTagHeaderValue(node.ETag);
        return response;
    }

    private HttpResponseMessage SaveVersion(long id, string? ifMatch, byte[] body)
    {
        if (BeforeSave is { } before)
        {
            BeforeSave = null;
            before();
        }

        if (Live(id) is not { IsFolder: false } node)
        {
            return NotFound();
        }

        if (ifMatch is null)
        {
            return Error((HttpStatusCode)428, "If-Match fehlt.");
        }

        if (ifMatch != DriveContract.AnyVersion && ifMatch != node.ETag)
        {
            return Conflict(HttpStatusCode.PreconditionFailed, "Die Datei wurde inzwischen geändert.", node);
        }

        if (QuotaBytes is { } quota && Used() - node.Content.Length + body.Length > quota)
        {
            return Error((HttpStatusCode)507, "Der Speicherplatz ist voll.");
        }

        SetContent(node, body, "ANNA-PC", null);
        return Json(ToItem(node));
    }

    private HttpResponseMessage CreateFile(long? parentId, string name, bool rename, byte[] body)
    {
        if (Problem(parentId, name) is { } problem)
        {
            return problem;
        }

        if (Sibling(parentId, name) is { } taken)
        {
            if (!rename)
            {
                return Conflict(HttpStatusCode.Conflict, "Der Name ist schon vergeben.", taken);
            }

            name = FreeName(parentId, name);
        }

        if (QuotaBytes is { } quota && Used() + body.Length > quota)
        {
            return Error((HttpStatusCode)507, "Der Speicherplatz ist voll.");
        }

        var node = NewNode(parentId, name, isFolder: false);
        SetContent(node, body, "ANNA-PC", null);
        return Json(ToItem(node), HttpStatusCode.Created);
    }

    private HttpResponseMessage CreateFolder(DriveFolderRequest request)
    {
        if (Problem(request.ParentId, request.Name) is { } problem)
        {
            return problem;
        }

        if (Sibling(request.ParentId, request.Name) is { } taken)
        {
            return Conflict(HttpStatusCode.Conflict, "Der Name ist schon vergeben.", taken);
        }

        return Json(ToItem(NewNode(request.ParentId, request.Name, isFolder: true)), HttpStatusCode.Created);
    }

    private HttpResponseMessage RenameItem(long id, string name)
    {
        if (Live(id) is not { } node)
        {
            return NotFound();
        }

        if (Sibling(node.ParentId, name) is { } taken && taken.Id != id)
        {
            return Conflict(HttpStatusCode.Conflict, "Der Name ist schon vergeben.", taken);
        }

        node.Name = name;
        Touch(node);
        return Json(ToItem(node));
    }

    private HttpResponseMessage MoveItem(long id, long? parentId)
    {
        if (Live(id) is not { } node || (parentId is { } p && Live(p) is not { IsFolder: true }))
        {
            return NotFound();
        }

        for (var above = parentId; above is { } a; above = _nodes[a].ParentId)
        {
            if (a == id)
            {
                return Conflict(HttpStatusCode.Conflict, "Ein Ordner kann nicht in sich selbst.", null);
            }
        }

        if (Sibling(parentId, node.Name) is { } taken && taken.Id != id)
        {
            return Conflict(HttpStatusCode.Conflict, "Der Name ist schon vergeben.", taken);
        }

        node.ParentId = parentId;
        Touch(node);
        return Json(ToItem(node));
    }

    /// <summary>A copy (a folder with everything in it): its own name in another folder (a number when taken), "Kopie von …" in its own folder; never into itself.</summary>
    private HttpResponseMessage CopyItem(long id, DriveCopyRequest request)
    {
        if (Live(id) is not { } node || (request.ParentId is { } p && Live(p) is not { IsFolder: true }))
        {
            return NotFound();
        }

        for (var above = request.ParentId; above is { } a; above = _nodes[a].ParentId)
        {
            if (a == id)
            {
                return Conflict(HttpStatusCode.Conflict, "Ein Ordner kann nicht in sich selbst kopiert werden.", null);
            }
        }

        var name = request.Name ?? (request.ParentId == node.ParentId ? $"Kopie von {node.Name}" : node.Name);
        if (Sibling(request.ParentId, name) is not null)
        {
            name = FreeName(request.ParentId, name);
        }

        var copy = CopyNode(node, request.ParentId, name);
        return Json(ToItem(copy), HttpStatusCode.Created);
    }

    private Node CopyNode(Node node, long? parentId, string name)
    {
        var copy = NewNode(parentId, name, node.IsFolder);
        if (!node.IsFolder)
        {
            SetContent(copy, node.Content, "ANNA-PC", null, "copy");
        }

        foreach (var child in _nodes.Values.Where(n => n.ParentId == node.Id && !n.Trashed).ToList())
        {
            CopyNode(child, copy.Id, child.Name);
        }

        return copy;
    }

    private HttpResponseMessage TrashItem(long id)
    {
        if (Live(id) is not { } node)
        {
            return NotFound();
        }

        node.Trashed = true;
        node.TrashedAt = DateTimeOffset.UtcNow;
        Touch(node);
        return Json(ToItem(node));
    }

    // ---- trash, star (the "Dateien" page) ----

    private HttpResponseMessage RestoreItem(long id)
    {
        if (!_nodes.TryGetValue(id, out var node) || !node.Trashed)
        {
            return NotFound();
        }

        if (node.ParentId is { } parent && Live(parent) is null)
        {
            node.ParentId = null; // its folder is gone: back to the top
        }

        node.Trashed = false;
        node.TrashedAt = null;
        if (Sibling(node.ParentId, node.Name) is { } taken && taken.Id != id)
        {
            node.Name = FreeName(node.ParentId, node.Name);
        }

        Touch(node);
        return Json(ToItem(node));
    }

    private HttpResponseMessage DeleteItem(long id)
    {
        if (!_nodes.TryGetValue(id, out var node))
        {
            return NotFound();
        }

        if (!node.Trashed)
        {
            return Error(HttpStatusCode.Conflict, "Nur was im Papierkorb liegt, lässt sich endgültig löschen.");
        }

        foreach (var below in _nodes.Values.Where(n => IsBelow(n, id)).Select(n => n.Id).ToList())
        {
            _nodes.Remove(below);
        }

        _nodes.Remove(id);
        Deleted.Add(id);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private bool IsBelow(Node node, long folderId)
    {
        for (var parent = node.ParentId; parent is { } p && _nodes.TryGetValue(p, out var above); parent = above.ParentId)
        {
            if (p == folderId)
            {
                return true;
            }
        }

        return false;
    }

    private HttpResponseMessage StarItem(long id, bool starred)
    {
        if (Live(id) is not { } node)
        {
            return NotFound();
        }

        node.Starred = starred;
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private HttpResponseMessage Page(IEnumerable<Node> nodes)
    {
        var items = nodes.Select(ToItem).ToList();
        return Json(new DriveItemPage(items, items.Count, 0, items.Count));
    }

    // ---- versions ----

    private HttpResponseMessage VersionList(long id)
    {
        if (!_nodes.TryGetValue(id, out var node) || node.IsFolder || !IsLive(node) && !node.Trashed)
        {
            return NotFound();
        }

        var versions = node.History.AsEnumerable().Reverse()
            .Select(v => new DriveVersion(v.Id, v.Number, v.Bytes.Length, v.ETag, v.Sha256, v.At, v.Source, v.Source == "Web" ? null : "matdrive", v.ETag == node.ETag, v.At, v.Origin, v.CreatedBy))
            .ToList();
        return Json(new DriveVersionList(id, versions));
    }

    private HttpResponseMessage VersionContent(long id, long versionId)
    {
        if (Live(id) is not { IsFolder: false } node || node.History.FirstOrDefault(v => v.Id == versionId) is not { } version)
        {
            return NotFound(); // also a version of a file in the trash
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(version.Bytes) };
        response.Headers.ETag = new EntityTagHeaderValue(version.ETag);
        return response;
    }

    private HttpResponseMessage RestoreVersion(long id, long versionId)
    {
        if (Live(id) is not { IsFolder: false } node || node.History.FirstOrDefault(v => v.Id == versionId) is not { } version)
        {
            return NotFound();
        }

        if (version.ETag != node.ETag)
        {
            SetContent(node, version.Bytes, "ANNA-PC", null, "restore");
        }

        return Json(ToItem(node));
    }

    // ---- sharing ----

    /// <summary>The accounts the server knows besides the signed-in one (address → name): sharing finds people by the exact address.</summary>
    public Dictionary<string, string> KnownPeople { get; } = new(StringComparer.OrdinalIgnoreCase) { ["bert@example.com"] = "Bert", ["carla@example.com"] = "Carla" };

    /// <summary>GET /items/{id} answers webUrl (an older server does not).</summary>
    public bool SendsWebUrl { get; set; } = true;

    /// <summary>The passwords of the links (the API never sends them back).</summary>
    public Dictionary<long, string?> LinkPasswords { get; } = [];

    /// <summary>Ids deleted for good.</summary>
    public List<long> Deleted { get; } = [];

    private long _nextShare = 1;

    public IReadOnlyList<DriveLink> LinksOf(long id)
    {
        lock (_gate)
        {
            return _nodes[id].Links.ToList();
        }
    }

    public IReadOnlyList<DriveSharePerson> PeopleOf(long id)
    {
        lock (_gate)
        {
            return _nodes[id].People.ToList();
        }
    }

    public bool IsStarred(long id)
    {
        lock (_gate)
        {
            return _nodes[id].Starred;
        }
    }

    public static string WebUrlOf(long id, bool folder) => $"{Url}/drive/{(folder ? "folder" : "item")}/{id}";

    private static string WebUrlOf(Node node) => WebUrlOf(node.Id, node.IsFolder);

    private HttpResponseMessage SharesOf(long id) =>
        Live(id) is { } node ? Json(new DriveShares(WebUrlOf(node), node.Links.AsEnumerable().Reverse().ToList(), node.People.OrderBy(p => p.Name).ToList(), true)) : NotFound();

    private HttpResponseMessage SaveLink(long id, long? linkId, DriveLinkRequest request)
    {
        if (Live(id) is not { } node)
        {
            return NotFound();
        }

        var existing = linkId is { } lid ? node.Links.FirstOrDefault(l => l.Id == lid) : null;
        if (linkId is not null && existing is null)
        {
            return NotFound();
        }

        if (request.AllowUpload && !node.IsFolder)
        {
            return Error(HttpStatusCode.BadRequest, "Hochladen geht nur bei Ordnern.", "allowUpload");
        }

        if (request.ExpiresAt is { } expires && expires < DateTimeOffset.UtcNow)
        {
            return Error(HttpStatusCode.BadRequest, "Das Ablaufdatum liegt in der Vergangenheit.", "expiresAt");
        }

        if (request.Password is { Length: < 6 })
        {
            return Error(HttpStatusCode.BadRequest, "Das Passwort ist zu kurz.", "password");
        }

        var linkKey = existing?.Id ?? _nextShare++;
        var password = request.Password ?? (request.RemovePassword ? null : LinkPasswords.GetValueOrDefault(linkKey));
        LinkPasswords[linkKey] = password;
        var link = new DriveLink(linkKey, existing?.Url ?? $"{Url}/s/{Guid.NewGuid():N}", password is not null, request.ExpiresAt, request.AllowUpload, request.AllowDownload, request.Note,
            existing?.Visits ?? 0, existing?.Downloads ?? 0, existing?.CreatedAt ?? DateTimeOffset.UtcNow);
        if (existing is null)
        {
            node.Links.Add(link);
            return Json(link, HttpStatusCode.Created);
        }

        node.Links[node.Links.IndexOf(existing)] = link;
        return Json(link);
    }

    private HttpResponseMessage DeleteLink(long id, long linkId)
    {
        if (Live(id) is not { } node || node.Links.RemoveAll(l => l.Id == linkId) == 0)
        {
            return NotFound();
        }

        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private HttpResponseMessage SharePerson(long id, DriveShareRequest request)
    {
        if (Live(id) is not { } node)
        {
            return NotFound();
        }

        var email = request.Email.Trim();
        if (email.Length == 0 || string.Equals(email, Email, StringComparison.OrdinalIgnoreCase))
        {
            return Error(HttpStatusCode.BadRequest, email.Length == 0 ? "Bitte eine Adresse angeben." : "Mit dir selbst kannst du nicht teilen.", "email");
        }

        if (!KnownPeople.TryGetValue(email, out var name))
        {
            return Error(HttpStatusCode.NotFound, $"Niemand hat ein Konto mit „{email}“.", "email");
        }

        if (node.People.Any(p => string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase)))
        {
            return Error(HttpStatusCode.Conflict, $"Mit {name} ist das schon geteilt.");
        }

        var person = new DriveSharePerson(_nextShare++, email.ToLowerInvariant(), name, request.Role, DateTimeOffset.UtcNow);
        node.People.Add(person);
        return Json(person, HttpStatusCode.Created);
    }

    private HttpResponseMessage ChangePerson(long id, long shareId, DriveShareRole role)
    {
        if (Live(id) is not { } node || node.People.FirstOrDefault(p => p.Id == shareId) is not { } person)
        {
            return NotFound();
        }

        var changed = person with { Role = role };
        node.People[node.People.IndexOf(person)] = changed;
        return Json(changed);
    }

    private HttpResponseMessage RemovePerson(long id, long shareId)
    {
        if (Live(id) is not { } node || node.People.RemoveAll(p => p.Id == shareId) == 0)
        {
            return NotFound();
        }

        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    // ---- uploads in pieces ----

    private HttpResponseMessage StartUpload(DriveUploadRequest request)
    {
        if (request.ItemId is { } itemId)
        {
            if (Live(itemId) is not { } node)
            {
                return NotFound();
            }

            if (request.IfMatch != DriveContract.AnyVersion && request.IfMatch != node.ETag)
            {
                return Conflict(HttpStatusCode.PreconditionFailed, "Die Datei wurde inzwischen geändert.", node);
            }
        }
        else if (Sibling(request.ParentId, request.Name ?? "") is { } taken && request.OnConflict == DriveNameConflict.Fail)
        {
            return Conflict(HttpStatusCode.Conflict, "Der Name ist schon vergeben.", taken);
        }

        var upload = new Upload(Guid.NewGuid(), request);
        _uploads[upload.Id] = upload;
        return Json(State(upload), HttpStatusCode.Created);
    }

    private HttpResponseMessage Chunk(Guid id, long offset, byte[] body)
    {
        if (!_uploads.TryGetValue(id, out var upload))
        {
            return NotFound();
        }

        if (FailAfterChunks is { } after && ChunksReceived == after)
        {
            FailAfterChunks = null;
            throw new HttpRequestException("Die Verbindung ist abgebrochen (Test).");
        }

        if (_chunksToFail > 0)
        {
            _chunksToFail--;
            throw new HttpRequestException("Die Verbindung ist abgebrochen (Test).");
        }

        ChunksReceived++;
        if (offset == upload.Bytes.Length)
        {
            upload.Bytes.Write(body);
        }

        return Json(State(upload));
    }

    private HttpResponseMessage FinishUpload(Guid id)
    {
        if (!_uploads.Remove(id, out var upload))
        {
            return NotFound();
        }

        var bytes = upload.Bytes.ToArray();
        if (bytes.Length != upload.Request.Size)
        {
            return Error(HttpStatusCode.BadRequest, "Es fehlen noch Bytes.");
        }

        if (upload.Request.ItemId is { } itemId)
        {
            if (Live(itemId) is not { } existing)
            {
                return NotFound();
            }

            if (upload.Request.IfMatch != DriveContract.AnyVersion && upload.Request.IfMatch != existing.ETag)
            {
                return Conflict(HttpStatusCode.PreconditionFailed, "Die Datei wurde inzwischen geändert.", existing);
            }

            SetContent(existing, bytes, "ANNA-PC", null);
            return Json(ToItem(existing));
        }

        if (Sibling(upload.Request.ParentId, upload.Request.Name ?? "") is { } taken)
        {
            return Conflict(HttpStatusCode.Conflict, "Der Name ist schon vergeben.", taken);
        }

        var node = NewNode(upload.Request.ParentId, upload.Request.Name ?? "", isFolder: false);
        SetContent(node, bytes, "ANNA-PC", null);
        return Json(ToItem(node), HttpStatusCode.Created);
    }

    private DriveUploadState State(Upload upload) => new(upload.Id, upload.Request.Size, upload.Bytes.Length, ChunkBytes, DateTimeOffset.UtcNow.AddHours(24));

    // ---- the model ----

    private sealed class Node
    {
        public long Id { get; init; }

        public long? ParentId { get; set; }

        public string Name { get; set; } = "";

        public bool IsFolder { get; init; }

        public byte[] Content { get; set; } = [];

        public string ETag { get; set; } = "";

        public string Sha256 { get; set; } = "";

        public int Version { get; set; }

        public DateTimeOffset Modified { get; set; }

        public string ModifiedBy { get; set; } = "Web";

        public bool Trashed { get; set; }

        public long Change { get; set; }

        public bool Starred { get; set; }

        public DateTimeOffset? TrashedAt { get; set; }

        public List<StoredVersion> History { get; } = [];

        public List<DriveLink> Links { get; } = [];

        public List<DriveSharePerson> People { get; } = [];
    }

    private sealed record StoredVersion(long Id, int Number, byte[] Bytes, string ETag, string Sha256, DateTimeOffset At, string Source, string Origin, string CreatedBy);

    private sealed record Upload(Guid Id, DriveUploadRequest Request)
    {
        public MemoryStream Bytes { get; } = new();
    }

    private Node NewNode(long? parentId, string name, bool isFolder)
    {
        var node = new Node { Id = _nextId++, ParentId = parentId, Name = name, IsFolder = isFolder, Modified = DateTimeOffset.UtcNow };
        _nodes[node.Id] = node;
        Touch(node);
        return node;
    }

    private void SetContent(Node node, byte[] bytes, string by, DateTimeOffset? modified, string? origin = null)
    {
        node.Content = bytes;
        node.ETag = $"\"{_nextVersion++}\"";
        node.Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        node.Version++;
        node.Modified = modified ?? DateTimeOffset.UtcNow;
        node.ModifiedBy = by;
        var id = long.Parse(node.ETag.Trim('"'), CultureInfo.InvariantCulture);
        node.History.Add(new StoredVersion(id, node.Version, bytes, node.ETag, node.Sha256, node.Modified, by, origin ?? (by == "Web" ? "upload" : "app"), by == "Web" ? "Bert" : "Anna"));
        Touch(node);
    }

    private void Touch(Node node)
    {
        node.Change = ++_sequence;
        var changed = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    private DriveItem ToItem(Node node) => new()
    {
        Id = node.Id,
        ParentId = node.ParentId,
        Kind = node.IsFolder ? DriveItemKind.Folder : DriveItemKind.File,
        Name = node.Name,
        Size = node.Content.Length,
        ETag = node.IsFolder ? null : node.ETag,
        Sha256 = node.IsFolder ? null : node.Sha256,
        Version = node.IsFolder ? null : node.Version,
        CreatedAt = node.Modified,
        ModifiedAt = node.Modified,
        ModifiedBy = node.ModifiedBy,
        IsTrashed = node.Trashed,
        TrashedAt = node.TrashedAt,
        IsStarred = node.Starred,
        Location = "/" + string.Join('/', AncestorsOf(node).Select(c => c.Name)),
    };

    private List<DriveCrumb> AncestorsOf(Node node)
    {
        var crumbs = new List<DriveCrumb>();
        for (var parent = node.ParentId; parent is { } id && _nodes.TryGetValue(id, out var above); parent = above.ParentId)
        {
            crumbs.Insert(0, new DriveCrumb(above.Id, above.Name));
        }

        return crumbs;
    }

    private bool IsLive(Node node)
    {
        for (Node? current = node; current is not null; current = current.ParentId is { } parent && _nodes.TryGetValue(parent, out var above) ? above : null)
        {
            if (current.Trashed)
            {
                return false;
            }

            if (current.ParentId is { } id && !_nodes.ContainsKey(id))
            {
                return false;
            }
        }

        return true;
    }

    private Node? Live(long id) => _nodes.TryGetValue(id, out var node) && IsLive(node) ? node : null;

    private Node? Sibling(long? parentId, string name) =>
        _nodes.Values.FirstOrDefault(n => n.ParentId == parentId && !n.Trashed && string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase));

    private string FreeName(long? parentId, string name)
    {
        var extension = Path.GetExtension(name);
        var stem = name[..^extension.Length];
        for (var number = 2; ; number++)
        {
            var candidate = $"{stem} ({number}){extension}";
            if (Sibling(parentId, candidate) is null)
            {
                return candidate;
            }
        }
    }

    private HttpResponseMessage? Problem(long? parentId, string name)
    {
        if (Core.Sync.NameRules.Problem(name) is { } problem)
        {
            return Error(HttpStatusCode.BadRequest, problem, "name");
        }

        return parentId is { } id && Live(id) is not { IsFolder: true } ? NotFound() : null;
    }

    private string PathOf(Node node)
    {
        var parts = new List<string>();
        for (Node? current = node; current is not null; current = current.ParentId is { } parent ? _nodes[parent] : null)
        {
            parts.Insert(0, current.Name);
        }

        return string.Join('/', parts);
    }

    private Node? Find(string path) => _nodes.Values.FirstOrDefault(n => IsLive(n) && string.Equals(PathOf(n), path.TrimEnd('/'), StringComparison.Ordinal));

    private (long? Parent, string Name) ParentAndName(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? (null, path) : (Find(path[..slash])!.Id, path[(slash + 1)..]);
    }

    private long Used() => _nodes.Values.Where(n => !n.Trashed).Sum(n => (long)n.Content.Length);

    private static bool Authorized(HttpRequestMessage request) =>
        request.Headers.Authorization is { Scheme: "Basic", Parameter: { } parameter }
        && Encoding.UTF8.GetString(Convert.FromBase64String(parameter)) == $"{Email}:{Password}";

    private static long? Long(string? value) => long.TryParse(value, out var number) ? number : null;

    private static T Read<T>(byte[] body) => JsonSerializer.Deserialize<T>(body, DriveClient.Json)!;

    private static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, DriveClient.Json), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Error(HttpStatusCode status, string message, string? field = null) => Json(new DriveConflict(message, field, null), status);

    private HttpResponseMessage Conflict(HttpStatusCode status, string message, Node? current) => Json(new DriveConflict(message, null, current is null ? null : ToItem(current)), status);

    private static HttpResponseMessage NotFound() => Error(HttpStatusCode.NotFound, "Nicht gefunden.");
}
