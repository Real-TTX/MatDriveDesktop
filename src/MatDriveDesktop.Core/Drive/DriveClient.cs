using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MatCloud.Contract;
using MatCloud.Contract.Drive;

namespace MatDriveDesktop.Core.Drive;

/// <summary>
/// The HTTP client of <c>/api/v1/drive</c> (MatCloud's <see cref="DriveContract"/> = MatDrive's AppApi) for both kinds of server: a MatCloud with the device token
/// (Bearer), a standalone MatDrive with HTTP Basic (e-mail + app password) and the headers <c>X-Device-Name</c> / <c>X-App: matdrive</c>. Every failure that is an
/// answer of the server is a <see cref="DriveApiException"/>; a network failure stays an <see cref="HttpRequestException"/> (or a timeout,
/// <see cref="TaskCanceledException"/>). The bytes go through the <see cref="BandwidthLimiter"/>s of the settings.
/// </summary>
public sealed class DriveClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    /// <param name="serverUrl">The address of the server (https://matcloud.info).</param>
    /// <param name="credentials">How requests are signed in (null: anonymous – the sign-in routes).</param>
    /// <param name="deviceName">The name of this device (the server names the versions it saves after it).</param>
    /// <param name="handler">Tests: an in-memory server.</param>
    public DriveClient(string serverUrl, DriveCredentials? credentials, string deviceName, HttpMessageHandler? handler = null)
    {
        ServerUrl = serverUrl.TrimEnd('/');
        _http = handler is null ? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        }) : new HttpClient(handler, disposeHandler: false);
        _ownsHttp = true;
        _http.BaseAddress = new Uri(ServerUrl + "/");
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Add(CloudContract.ProtocolHeader, CloudContract.ProtocolVersion.ToString(CultureInfo.InvariantCulture));
        _http.DefaultRequestHeaders.TryAddWithoutValidation(DriveRoutes.DeviceHeader, AsciiHeader(deviceName));
        _http.DefaultRequestHeaders.Add(DriveRoutes.AppHeader, DriveRoutes.App);
        _http.DefaultRequestHeaders.Authorization = credentials switch
        {
            DriveCredentials.Token token => new AuthenticationHeaderValue("Bearer", token.Value),
            DriveCredentials.AppPassword basic => new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{basic.Email}:{basic.Password}"))),
            _ => null,
        };
    }

    public string ServerUrl { get; }

    /// <summary>The limit of uploads (null: none).</summary>
    public BandwidthLimiter? UploadLimit { get; set; }

    /// <summary>The limit of downloads (null: none).</summary>
    public BandwidthLimiter? DownloadLimit { get; set; }

    /// <summary>"MatDrive/0.1.42-20261214 (Windows)".</summary>
    public static string UserAgent => $"MatDrive/{Token(Infrastructure.AppInfo.Version)} ({Token(Infrastructure.AppInfo.PlatformName)})";

    public static JsonSerializerOptions Json => CloudContract.Json;

    // ---- lists and the feed ----

    public Task<DriveListing> ListFolderAsync(long? parentId, int offset, int limit, CancellationToken ct)
        => GetAsync<DriveListing>(DriveContract.Items + Query(("parentId", parentId?.ToString(CultureInfo.InvariantCulture)), ("offset", Number(offset)), ("limit", Number(limit))), ct);

    public Task<DriveItem> GetItemAsync(long id, CancellationToken ct) => GetAsync<DriveItem>(DriveContract.Item(id), ct);

    public Task<DriveQuota> GetQuotaAsync(CancellationToken ct) => GetAsync<DriveQuota>(DriveContract.Quota, ct);

    /// <summary>A page of the feed from <paramref name="cursor"/> (null: everything from the start). 404: the server has no feed (<see cref="DriveApiException.IsNotFound"/>).</summary>
    public Task<DriveChangePage> GetChangesAsync(string? cursor, int limit, CancellationToken ct)
        => GetAsync<DriveChangePage>(DriveContract.Changes + Query(("cursor", cursor), ("limit", Number(limit))), ct);

    /// <summary>Waits until a change beyond <paramref name="cursor"/> exists, at most <paramref name="timeoutSeconds"/>.</summary>
    public Task<DriveChangesWait> WaitForChangesAsync(string? cursor, int timeoutSeconds, CancellationToken ct)
        => SendAsync<DriveChangesWait>(HttpMethod.Get, DriveContract.ChangesWait + Query(("cursor", cursor), ("timeout", Number(timeoutSeconds))), null, null,
            TimeSpan.FromSeconds(timeoutSeconds + 30), ct);

    // ---- changes of items ----

    public Task<DriveItem> CreateFolderAsync(long? parentId, string name, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.Folders, JsonBody(new DriveFolderRequest(parentId, name)), null, RequestTimeout, ct);

    public Task<DriveItem> RenameAsync(long id, string name, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.Rename(id), JsonBody(new DriveRenameRequest(name)), null, RequestTimeout, ct);

    public Task<DriveItem> MoveAsync(long id, long? parentId, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.Move(id), JsonBody(new DriveMoveRequest(parentId)), null, RequestTimeout, ct);

    /// <summary>A copy into <paramref name="parentId"/> (a folder with everything in it): it keeps its name there (a number when it is taken), "Kopie von …" in its own folder.</summary>
    public Task<DriveItem> CopyAsync(long id, long? parentId, string? name, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.Copy(id), JsonBody(new DriveCopyRequest(parentId, name)), null, RequestTimeout, ct);

    public Task<DriveItem> TrashAsync(long id, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.Trash(id), null, null, RequestTimeout, ct);

    /// <summary>Out of the trash (back into its folder, or to the top; a taken name gets a number).</summary>
    public Task<DriveItem> RestoreAsync(long id, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.Restore(id), null, null, RequestTimeout, ct);

    /// <summary>Gone for good with every version (only an item in the trash; 409 otherwise).</summary>
    public Task DeleteForeverAsync(long id, CancellationToken ct) => SendAsync(HttpMethod.Delete, DriveContract.Delete(id), null, ct);

    /// <summary>Starred (true) or not (false).</summary>
    public Task SetStarAsync(long id, bool starred, CancellationToken ct) => SendAsync(starred ? HttpMethod.Post : HttpMethod.Delete, DriveContract.Star(id), null, ct);

    // ---- lists besides the folders ----

    /// <summary>Items whose name contains <paramref name="text"/>, anywhere in the drive.</summary>
    public Task<DriveItemPage> SearchAsync(string text, int offset, int limit, CancellationToken ct)
        => GetAsync<DriveItemPage>(DriveContract.Search + Query(("q", text), ("offset", Number(offset)), ("limit", Number(limit))), ct);

    /// <summary>The files opened or saved last (any device, any app, the browser).</summary>
    public Task<DriveItemPage> RecentAsync(int limit, CancellationToken ct) => GetAsync<DriveItemPage>(DriveContract.Recent + Query(("limit", Number(limit))), ct);

    public Task<DriveItemPage> StarredAsync(int offset, int limit, CancellationToken ct)
        => GetAsync<DriveItemPage>(DriveContract.Starred + Query(("offset", Number(offset)), ("limit", Number(limit))), ct);

    /// <summary>What was put into the trash (the items themselves, not what lies below them).</summary>
    public Task<DriveItemPage> TrashListAsync(int offset, int limit, CancellationToken ct)
        => GetAsync<DriveItemPage>(DriveContract.TrashList + Query(("offset", Number(offset)), ("limit", Number(limit))), ct);

    // ---- sharing (contract 1.34.0) ----

    /// <summary>The links and people of an item and its address in the browser (404: not the person's own item, or in the trash).</summary>
    public Task<DriveShares> GetSharesAsync(long id, CancellationToken ct) => GetAsync<DriveShares>(DriveContract.Shares(id), ct);

    public Task<DriveLink> CreateLinkAsync(long id, DriveLinkRequest link, CancellationToken ct)
        => SendAsync<DriveLink>(HttpMethod.Post, DriveContract.Links(id), JsonBody(link), null, RequestTimeout, ct);

    /// <summary>The whole state of a link (a password left out stays, <see cref="DriveLinkRequest.RemovePassword"/> takes it away).</summary>
    public Task<DriveLink> ChangeLinkAsync(long id, long linkId, DriveLinkRequest link, CancellationToken ct)
        => SendAsync<DriveLink>(HttpMethod.Put, DriveContract.Link(id, linkId), JsonBody(link), null, RequestTimeout, ct);

    public Task DeleteLinkAsync(long id, long linkId, CancellationToken ct) => SendAsync(HttpMethod.Delete, DriveContract.Link(id, linkId), null, ct);

    /// <summary>Shares the item with the one account of exactly that address (MatCloud: sign-in name); 404 field <c>email</c> when nobody has it, 409 shared already.</summary>
    public Task<DriveSharePerson> ShareWithAsync(long id, DriveShareRequest share, CancellationToken ct)
        => SendAsync<DriveSharePerson>(HttpMethod.Post, DriveContract.People(id), JsonBody(share), null, RequestTimeout, ct);

    public Task<DriveSharePerson> ChangeShareAsync(long id, long shareId, DriveShareRole role, CancellationToken ct)
        => SendAsync<DriveSharePerson>(HttpMethod.Put, DriveContract.Person(id, shareId), JsonBody(new DriveShareRoleRequest(role)), null, RequestTimeout, ct);

    public Task RemoveShareAsync(long id, long shareId, CancellationToken ct) => SendAsync(HttpMethod.Delete, DriveContract.Person(id, shareId), null, ct);

    // ---- versions ----

    /// <summary>The versions of a file, newest first.</summary>
    public Task<DriveVersionList> GetVersionsAsync(long id, CancellationToken ct) => GetAsync<DriveVersionList>(DriveContract.Versions(id), ct);

    /// <summary>An older version becomes the current one again – as a new version (<c>origin: restore</c>).</summary>
    public Task<DriveItem> RestoreVersionAsync(long id, long versionId, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.VersionRestore(id, versionId), null, null, RequestTimeout, ct);

    /// <summary>The bytes of one version into <paramref name="destination"/> (404 for a version of a file in the trash).</summary>
    public async Task<DownloadResult> DownloadVersionAsync(long id, long versionId, Stream destination, IProgress<long>? progress, CancellationToken ct)
    {
        using var response = await _http.GetAsync(DriveContract.VersionContent(id, versionId).TrimStart('/'), HttpCompletionOption.ResponseHeadersRead, ct);
        await ThrowIfFailedAsync(response, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (DownloadLimit is { } limit)
            {
                await limit.WaitAsync(read, ct);
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            progress?.Report(written);
        }

        return new DownloadResult(response.Headers.ETag?.ToString() ?? string.Empty, false, written);
    }

    // ---- content ----

    /// <summary>
    /// Writes the bytes of the current version into <paramref name="destination"/>, from <paramref name="offset"/> on (a range request; a server that answers the
    /// whole file instead is detected: <see cref="DownloadResult.FromStart"/>). Answers the ETag of the version.
    /// </summary>
    public async Task<DownloadResult> DownloadAsync(long id, Stream destination, long offset, IProgress<long>? progress, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, DriveContract.Content(id).TrimStart('/'));
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            throw new DriveApiException(response.StatusCode, T("Der Teil der Datei passt nicht mehr.", "The part of the file no longer fits."));
        }

        await ThrowIfFailedAsync(response, ct);
        var fromStart = offset > 0 && response.StatusCode != HttpStatusCode.PartialContent;
        if (fromStart && destination.CanSeek)
        {
            destination.SetLength(0);
            destination.Position = 0;
        }

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (DownloadLimit is { } limit)
            {
                await limit.WaitAsync(read, ct);
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            progress?.Report(written);
        }

        return new DownloadResult(response.Headers.ETag?.ToString() ?? string.Empty, fromStart, written);
    }

    /// <summary>A new file of at most <see cref="DriveContract.MaxSimpleUploadBytes"/> (larger: <see cref="StartUploadAsync"/>).</summary>
    public Task<DriveItem> CreateFileAsync(long? parentId, string name, Stream content, long length, DriveNameConflict onConflict, IProgress<long>? progress, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post,
            DriveContract.Files + Query(("parentId", parentId?.ToString(CultureInfo.InvariantCulture)), ("name", name), ("onConflict", onConflict.ToString())),
            Bytes(content, length, progress), null, Timeout.InfiniteTimeSpan, ct);

    /// <summary>A new version of a file (If-Match: the ETag it had; 412 <see cref="DriveApiException.IsChangedMeanwhile"/> when it changed in between).</summary>
    public Task<DriveItem> SaveContentAsync(long id, Stream content, long length, string ifMatch, IProgress<long>? progress, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Put, DriveContract.Content(id), Bytes(content, length, progress), ifMatch, Timeout.InfiniteTimeSpan, ct);

    // ---- uploads in pieces ----

    public Task<DriveUploadState> StartUploadAsync(DriveUploadRequest upload, CancellationToken ct)
        => SendAsync<DriveUploadState>(HttpMethod.Post, DriveContract.Uploads, JsonBody(upload), null, RequestTimeout, ct);

    public Task<DriveUploadState> GetUploadAsync(Guid id, CancellationToken ct) => GetAsync<DriveUploadState>(DriveContract.Upload(id), ct);

    public Task<DriveUploadState> SendChunkAsync(Guid id, long offset, Stream content, long length, CancellationToken ct)
        => SendAsync<DriveUploadState>(HttpMethod.Put, DriveContract.UploadChunk(id, offset), Bytes(content, length, null), null, Timeout.InfiniteTimeSpan, ct);

    public Task<DriveItem> FinishUploadAsync(Guid id, CancellationToken ct)
        => SendAsync<DriveItem>(HttpMethod.Post, DriveContract.UploadFinish(id), null, null, TimeSpan.FromMinutes(10), ct);

    public async Task CancelUploadAsync(Guid id, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        using var response = await _http.DeleteAsync(DriveContract.Upload(id).TrimStart('/'), timeout.Token);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            await ThrowIfFailedAsync(response, timeout.Token);
        }
    }

    // ---- the sign-in of a standalone MatDrive (anonymous) ----

    /// <summary>The info of a standalone MatDrive, or null when the server is none (404, another shape, not JSON).</summary>
    public async Task<DriveServerInfo?> GetServerInfoAsync(CancellationToken ct)
    {
        try
        {
            var info = await GetAsync<DriveServerInfo>(DriveRoutes.Info, ct);
            return string.Equals(info.Product, "MatDrive", StringComparison.OrdinalIgnoreCase) ? info : null;
        }
        catch (Exception exception) when (exception is DriveApiException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The app id of a MatPlatform server (<c>/api/health</c>: "matcloud", "matdrive"), or null.</summary>
    public async Task<string?> GetPlatformAppAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await _http.GetAsync("api/health", timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String
                ? app.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task<DriveDeviceStart> StartDeviceSignInAsync(string deviceName, CancellationToken ct)
        => SendAsync<DriveDeviceStart>(HttpMethod.Post, DriveRoutes.DeviceStart, JsonBody(new DriveDeviceStartRequest(DriveRoutes.App, deviceName)), null, RequestTimeout, ct);

    /// <summary>One poll: pending, done (with the app password) – 410 (expired) and 403 (refused) are <see cref="DriveApiException"/>s.</summary>
    public Task<DriveDevicePoll> PollDeviceSignInAsync(string deviceCode, CancellationToken ct)
        => SendAsync<DriveDevicePoll>(HttpMethod.Post, DriveRoutes.DevicePoll, JsonBody(new DriveDevicePollRequest(deviceCode)), null, RequestTimeout, ct);

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    // ---- helpers ----

    private Task<T> GetAsync<T>(string path, CancellationToken ct) => SendAsync<T>(HttpMethod.Get, path, null, null, RequestTimeout, ct);

    /// <summary>A request without a body in the answer (204).</summary>
    private async Task SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(method, path.TrimStart('/')) { Content = content };
        using var response = await _http.SendAsync(request, timeout.Token);
        await ThrowIfFailedAsync(response, timeout.Token);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, string? ifMatch, TimeSpan timeoutAfter, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutAfter != Timeout.InfiniteTimeSpan)
        {
            timeout.CancelAfter(timeoutAfter);
        }

        using var request = new HttpRequestMessage(method, path.TrimStart('/')) { Content = content };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        using var response = await _http.SendAsync(request, timeout.Token);
        await ThrowIfFailedAsync(response, timeout.Token);
        return await response.Content.ReadFromJsonAsync<T>(Json, timeout.Token)
               ?? throw new DriveApiException(response.StatusCode, Infrastructure.CoreLanguage.T("Der Server hat eine leere Antwort geschickt.", "The server sent an empty answer."));
    }

    /// <summary>An answer that is no success becomes a <see cref="DriveApiException"/> with the message, the field and the current item of the body.</summary>
    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        DriveConflict? body = null;
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (text.TrimStart().StartsWith('{'))
            {
                body = JsonSerializer.Deserialize<DriveConflict>(text, Json);
            }
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or IOException)
        {
        }

        var message = body?.Message is { Length: > 0 } text2 ? text2 : DefaultMessage(response.StatusCode);
        throw new DriveApiException(response.StatusCode, message, body?.Field, body?.Current);
    }

    private static string DefaultMessage(HttpStatusCode status) => (int)status switch
    {
        401 => T("Die Anmeldung ist abgelaufen.", "Your sign-in has expired."),
        403 => T("Der Server erlaubt das nicht.", "The server doesn’t allow this."),
        404 => T("Nicht gefunden.", "Not found."),
        409 => T("Der Name ist schon vergeben.", "The name is already taken."),
        412 => T("Die Datei wurde inzwischen geändert.", "The file has been changed in the meantime."),
        413 => T("Die Datei ist zu groß.", "The file is too large."),
        507 => T("Der Speicherplatz ist voll.", "Your storage is full."),
        _ => F("Der Server antwortet mit {0} {1}.", "The server answers with {0} {1}.", (int)status, status),
    };

    private static JsonContent JsonBody<T>(T value) => JsonContent.Create(value, options: Json);

    private HttpContent Bytes(Stream content, long length, IProgress<long>? progress)
    {
        var body = new StreamContent(new LimitedStream(content, length, UploadLimit, progress), 81920);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Headers.ContentLength = length;
        return body;
    }

    private static string Query(params (string Name, string? Value)[] values)
    {
        var parts = values.Where(v => v.Value is not null).Select(v => $"{v.Name}={Uri.EscapeDataString(v.Value!)}").ToList();
        return parts.Count == 0 ? string.Empty : "?" + string.Join('&', parts);
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Only what a User-Agent header allows (letters, digits, '.', '-', '_').</summary>
    private static string Token(string text)
    {
        var token = new string(text.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-').ToArray()).Trim('-');
        return token.Length > 0 ? token : "unknown";
    }

    /// <summary>A header carries ASCII: umlauts of a computer's name are spelled out.</summary>
    private static string AsciiHeader(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (c is >= ' ' and <= '~')
            {
                builder.Append(c);
            }
        }

        var value = builder.ToString().Trim();
        return value.Length > 0 ? value : "Computer";
    }

    /// <summary>The first <c>length</c> bytes of a stream, through the upload limit, with the progress.</summary>
    private sealed class LimitedStream(Stream inner, long length, BandwidthLimiter? limit, IProgress<long>? progress) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var wanted = (int)Math.Min(buffer.Length, length - _read);
            if (wanted <= 0)
            {
                return 0;
            }

            var read = await inner.ReadAsync(buffer[..wanted], cancellationToken);
            if (read > 0 && limit is not null)
            {
                await limit.WaitAsync(read, cancellationToken);
            }

            _read += read;
            progress?.Report(_read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>The end of a download: the ETag of the version, whether the server sent the whole file instead of the range, and the bytes written.</summary>
public sealed record DownloadResult(string ETag, bool FromStart, long Written);

/// <summary>
/// A limit of bytes per second shared by every transfer of one direction (a token bucket refilled continuously, a burst of a quarter second). 0 = no limit.
/// </summary>
public sealed class BandwidthLimiter
{
    private readonly object _gate = new();
    private double _available;
    private long _lastTicks = Environment.TickCount64;

    public BandwidthLimiter(long bytesPerSecond) => BytesPerSecond = bytesPerSecond;

    public long BytesPerSecond { get; set; }

    public async Task WaitAsync(int bytes, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan delay;
            lock (_gate)
            {
                var rate = BytesPerSecond;
                if (rate <= 0)
                {
                    return;
                }

                var now = Environment.TickCount64;
                _available = Math.Min(rate / 4.0, _available + (now - _lastTicks) * rate / 1000.0);
                _lastTicks = now;
                if (_available >= Math.Min(bytes, rate / 4.0))
                {
                    _available -= bytes;
                    return;
                }

                delay = TimeSpan.FromMilliseconds(Math.Max(5, (Math.Min(bytes, rate / 4.0) - _available) * 1000.0 / rate));
            }

            await Task.Delay(delay, ct);
        }
    }
}
