using System.Globalization;
using System.Text.Json;
using MatDriveDesktop.Core.Infrastructure;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// The actions of Finder's context menu (macOS File Provider mode, macos/README.md "Actions"): the extension cannot reach the app directly from its sandbox for
/// certain, so it does two things for every action – it writes a request file <c>requests/&lt;id&gt;.json</c>
/// (<c>{ "id": "…", "action": "share", "itemId": "12", "createdAt": "…" }</c>) into the app group container, and it asks macOS to open
/// <c>matdrive://share?id=12&amp;request=&lt;id&gt;</c> (which starts MatDrive or brings it forward). The app handles whichever comes first and the other one not
/// again (<see cref="MarkHandled"/>): the address when macOS lets the extension open it, else the file, which the running app looks for every
/// <see cref="PollInterval"/>. Requests older than <see cref="MaxAge"/> are dropped (nobody waits for them any more).
/// </summary>
public static class FinderRequests
{
    public const string FolderName = "requests";

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private static readonly object Gate = new();
    private static readonly Queue<string> Handled = new();
    private static string? _folder;
    private static bool _folderKnown;

    /// <summary>Tests: the folder of the requests.</summary>
    internal static string? FolderForTests { get; set; }

    /// <summary>The folder of the requests in the app group container (null when there is no File Provider: no signed helper).</summary>
    public static string? Folder
    {
        get
        {
            if (FolderForTests is { } folder)
            {
                return folder;
            }

            lock (Gate)
            {
                if (_folderKnown)
                {
                    return _folder;
                }
            }

            string? found = null;
            try
            {
                if (FileProviderMode.Control() is { } control && control.Info().Container is { Length: > 0 } container)
                {
                    found = Path.Combine(container, FolderName);
                }
            }
            catch (Platform.Mac.FileProviderException exception)
            {
                Log.Info($"The container of the File Provider is not known: {exception.Message}");
            }

            lock (Gate)
            {
                (_folder, _folderKnown) = (found, true);
            }

            return found;
        }
    }

    /// <summary>A request was handled (by its address): its file goes, and a file read later is not handled again.</summary>
    public static void MarkHandled(string requestId, string? folder = null)
    {
        lock (Gate)
        {
            if (Handled.Contains(requestId))
            {
                return;
            }

            Handled.Enqueue(requestId);
            while (Handled.Count > 100)
            {
                Handled.Dequeue();
            }
        }

        if ((folder ?? Folder) is { } directory)
        {
            TryDelete(Path.Combine(directory, requestId + ".json"));
        }
    }

    /// <summary>The requests waiting in <paramref name="folder"/> (oldest first); each file is removed as it is read, handled ones and old ones are dropped.</summary>
    public static IReadOnlyList<AppCommand> Take(string? folder = null)
    {
        var directory = folder ?? Folder;
        if (directory is null || !Directory.Exists(directory))
        {
            return [];
        }

        var commands = new List<(DateTimeOffset At, AppCommand Command)>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            var request = Read(file);
            TryDelete(file);
            if (request is null)
            {
                continue;
            }

            lock (Gate)
            {
                if (request.Value.Command.RequestId is { } id && Handled.Contains(id))
                {
                    continue;
                }
            }

            if (AppClock.UtcNow - request.Value.At > MaxAge)
            {
                Log.Info($"A Finder request of {request.Value.At:u} was too old and is dropped");
                continue;
            }

            if (request.Value.Command.RequestId is { } handledId)
            {
                MarkHandled(handledId, directory);
            }

            commands.Add(request.Value);
        }

        return commands.OrderBy(c => c.At).Select(c => c.Command).ToList();
    }

    /// <summary>Reads one request file (null when it is no request: another shape, an unknown action, no item).</summary>
    public static (DateTimeOffset At, AppCommand Command)? Read(string file)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            var action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            long? itemId = root.TryGetProperty("itemId", out var i)
                ? i.ValueKind switch
                {
                    JsonValueKind.Number when i.TryGetInt64(out var number) => number,
                    JsonValueKind.String when long.TryParse(i.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
                    _ => null,
                }
                : null;
            var id = root.TryGetProperty("id", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : Path.GetFileNameWithoutExtension(file);
            var at = root.TryGetProperty("createdAt", out var c) && c.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(c.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created)
                ? created
                : new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
            if (action is null || itemId is not > 0)
            {
                return null;
            }

            var kind = Enum.GetValues<AppCommandKind>().Cast<AppCommandKind?>().FirstOrDefault(k => string.Equals(AppCommands.HostOf(k!.Value), action, StringComparison.OrdinalIgnoreCase));
            return kind is null ? null : (at, new AppCommand(kind.Value, ItemId: itemId, RequestId: id));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Info($"A Finder request could not be read: {exception.Message}");
            return null;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Info($"{file} could not be deleted: {exception.Message}");
        }
    }
}
