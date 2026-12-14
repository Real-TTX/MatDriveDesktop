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

        lock (_gate)
        {
            return Route(method, path, query, body, request);
        }
    }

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
                return Live(long.Parse(id, CultureInfo.InvariantCulture)) is { } item ? Json(ToItem(item) with { Ancestors = SendsAncestors ? AncestorsOf(item) : null }) : NotFound();
            case ("GET", ["items", var id, "content"]):
                return Content(long.Parse(id, CultureInfo.InvariantCulture), request);
            case ("PUT", ["items", var id, "content"]):
                return SaveVersion(long.Parse(id, CultureInfo.InvariantCulture), request.Headers.TryGetValues("If-Match", out var match) ? match.First() : null, body);
            case ("POST", ["items", var id, "rename"]):
                return RenameItem(long.Parse(id, CultureInfo.InvariantCulture), Read<DriveRenameRequest>(body).Name);
            case ("POST", ["items", var id, "move"]):
                return MoveItem(long.Parse(id, CultureInfo.InvariantCulture), Read<DriveMoveRequest>(body).ParentId);
            case ("POST", ["items", var id, "trash"]):
                return TrashItem(long.Parse(id, CultureInfo.InvariantCulture));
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

    private HttpResponseMessage TrashItem(long id)
    {
        if (Live(id) is not { } node)
        {
            return NotFound();
        }

        node.Trashed = true;
        Touch(node);
        return Json(ToItem(node));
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
    }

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

    private void SetContent(Node node, byte[] bytes, string by, DateTimeOffset? modified)
    {
        node.Content = bytes;
        node.ETag = $"\"{_nextVersion++}\"";
        node.Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        node.Version++;
        node.Modified = modified ?? DateTimeOffset.UtcNow;
        node.ModifiedBy = by;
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
