using System.Security.Cryptography;
using MatDriveDesktop.Core.Infrastructure;

namespace MatDriveDesktop.Core.Sync;

/// <summary>
/// The local side that keeps every file in the sync folder (<see cref="ILocalReplica"/>): a plain folder, a <see cref="FileSystemWatcher"/> for changes, downloads
/// through <c>.matdrive-part</c> files replaced at once, removed items into the system's trash (<see cref="IRecycleBin"/>).
/// </summary>
public sealed class FullSyncReplica : ILocalReplica
{
    private readonly IRecycleBin _recycleBin;
    private FileSystemWatcher? _watcher;

    public FullSyncReplica(string root, IRecycleBin recycleBin)
    {
        Root = Path.GetFullPath(root);
        _recycleBin = recycleBin;
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public IReadOnlyDictionary<string, LocalEntry> Scan(Func<string, EntryKind, bool> skip, Action<string, string> problems)
    {
        var result = new Dictionary<string, LocalEntry>(SyncPath.Comparer);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };
        var folders = new Stack<(string Full, string? Relative)>();
        folders.Push((Root, null));
        while (folders.Count > 0)
        {
            var (full, relative) = folders.Pop();
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(full).EnumerateFileSystemInfos("*", options).ToList();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems(relative ?? "", F("Der Ordner kann nicht gelesen werden: {0}", "The folder can’t be read: {0}", exception.Message));
                continue;
            }

            foreach (var child in children)
            {
                var name = SyncPath.Normalize(child.Name);
                if (IgnoreRules.IsIgnored(name))
                {
                    continue;
                }

                var path = SyncPath.Combine(relative, name);
                var kind = child is DirectoryInfo ? EntryKind.Folder : EntryKind.File;
                if (skip(path, kind))
                {
                    continue;
                }

                if (NameRules.Problem(name) is { } problem)
                {
                    problems(path, problem);
                    continue;
                }

                if (child is DirectoryInfo)
                {
                    result[path] = new LocalEntry(path, EntryKind.Folder, 0, 0);
                    folders.Push((child.FullName, path));
                }
                else if (child is FileInfo file)
                {
                    result[path] = new LocalEntry(path, EntryKind.File, file.Length, file.LastWriteTimeUtc.Ticks);
                }
            }
        }

        return result;
    }

    public LocalEntry? Stat(string path)
    {
        var full = SyncPath.Full(Root, path);
        if (File.Exists(full))
        {
            var info = new FileInfo(full);
            return new LocalEntry(path, EntryKind.File, info.Length, info.LastWriteTimeUtc.Ticks);
        }

        return Directory.Exists(full) ? new LocalEntry(path, EntryKind.Folder, 0, 0) : null;
    }

    public Stream OpenRead(string path) =>
        new FileStream(SyncPath.Full(Root, path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(SyncPath.Full(Root, path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    public void CreateFolder(string path) => Directory.CreateDirectory(SyncPath.Full(Root, path));

    public void Move(string from, string to)
    {
        var source = SyncPath.Full(Root, from);
        var target = SyncPath.Full(Root, to);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(source))
        {
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) && !string.Equals(source, target, StringComparison.Ordinal))
            {
                // only the case changes: through a free name (Windows refuses a move onto itself)
                var between = source + ".matdrive-move";
                Directory.Move(source, between);
                Directory.Move(between, target);
                return;
            }

            Directory.Move(source, target);
            return;
        }

        File.Move(source, target, overwrite: false);
    }

    public void Recycle(string path)
    {
        var full = SyncPath.Full(Root, path);
        if (File.Exists(full) || Directory.Exists(full))
        {
            _recycleBin.Recycle(full);
        }
    }

    public void RemoveCopy(string path)
    {
        var full = SyncPath.Full(Root, path);
        if (File.Exists(full))
        {
            File.SetAttributes(full, FileAttributes.Normal);
            File.Delete(full);
        }
        else if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any())
        {
            Directory.Delete(full);
        }
    }

    public async Task<LocalEntry> PutFileAsync(string path, RemoteFile file, IRemoteContent content, LocalEntry? expected, IProgress<long>? progress, CancellationToken ct)
    {
        var target = SyncPath.Full(Root, path);
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        var name = Path.GetFileName(target);
        var version = new string((file.ETag ?? "").Where(char.IsAsciiLetterOrDigit).ToArray());
        var part = Path.Combine(folder, $"{name}.{(version.Length > 0 ? version : "0")}{IgnoreRules.PartSuffix}");

        // parts of older versions of this file go
        foreach (var old in Directory.EnumerateFiles(folder, name + ".*" + IgnoreRules.PartSuffix).Where(p => !string.Equals(p, part, StringComparison.OrdinalIgnoreCase)))
        {
            TryDelete(old);
        }

        await using (var stream = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            var offset = stream.Length;
            if (offset > file.Size)
            {
                stream.SetLength(0);
                offset = 0;
            }

            stream.Position = offset;
            if (offset < file.Size || file.Size == 0)
            {
                var result = await content.CopyToAsync(stream, offset, progress, ct);
                if (file.ETag is { Length: > 0 } wanted && result.ETag.Length > 0 && result.ETag != wanted)
                {
                    await stream.DisposeAsync();
                    TryDelete(part);
                    throw new IOException(T("Die Datei hat sich auf dem Server während des Herunterladens geändert.", "The file changed on the server during the download."));
                }
            }

            await stream.FlushAsync(ct);
        }

        if (file.Sha256 is { Length: > 0 } sha)
        {
            await using var check = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, ct));
            if (!string.Equals(actual, sha, StringComparison.OrdinalIgnoreCase))
            {
                await check.DisposeAsync();
                TryDelete(part);
                throw new IOException(T("Die heruntergeladene Datei ist beschädigt (die Prüfsumme stimmt nicht) – sie wird neu geladen.", "The downloaded file is damaged (the checksum doesn’t match) – it will be downloaded again."));
            }
        }

        File.SetLastWriteTimeUtc(part, file.Modified.UtcDateTime);

        // the target must still be what the plan saw: a change of the person in between is never overwritten
        var now = Stat(path);
        if (!Same(now, expected))
        {
            throw new LocalChangedException(path);
        }

        if (now is { Kind: EntryKind.File })
        {
            File.SetAttributes(target, FileAttributes.Normal);
        }

        File.Move(part, target, overwrite: true);
        return Stat(path) ?? throw new IOException(F("{0} fehlt nach dem Herunterladen.", "{0} is missing after the download.", path));
    }

    /// <summary>A plain folder keeps nothing about the server's items.</summary>
    public void Commit(string path, BaseEntry entry)
    {
    }

    public void StartWatching(Action<LocalChange> changed)
    {
        StopWatching();
        var watcher = new FileSystemWatcher(Root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        void Report(string fullPath, string? oldFullPath)
        {
            var path = Relative(fullPath);
            if (path is null || IgnoreRules.IsIgnored(SyncPath.Name(path)))
            {
                return;
            }

            changed(new LocalChange(path, oldFullPath is null ? null : Relative(oldFullPath)));
        }

        watcher.Created += (_, e) => Report(e.FullPath, null);
        watcher.Changed += (_, e) => Report(e.FullPath, null);
        watcher.Deleted += (_, e) => Report(e.FullPath, null);
        watcher.Renamed += (_, e) => Report(e.FullPath, e.OldFullPath);
        watcher.Error += (_, e) =>
        {
            Log.Warning($"The watcher of the sync folder lost events ({e.GetException().Message}): a full scan follows");
            changed(new LocalChange(""));
        };
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
    }

    public void StopWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    public void Dispose() => StopWatching();

    private string? Relative(string fullPath)
    {
        var relative = Path.GetRelativePath(Root, fullPath);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : SyncPath.Normalize(relative.Replace(Path.DirectorySeparatorChar, '/'));
    }

    private static bool Same(LocalEntry? now, LocalEntry? expected) =>
        (now, expected) switch
        {
            (null, null) => true,
            (null, _) => true, // gone meanwhile: nothing of the person's is lost
            (_, null) => false,
            ({ Kind: EntryKind.File }, { Kind: EntryKind.File }) => now.Size == expected.Size && now.Mtime == expected.Mtime,
            _ => false,
        };

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
