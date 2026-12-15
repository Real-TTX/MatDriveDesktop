using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MatDriveDesktop.Core.Sync;

/// <summary>
/// The state database of an account (<c>&lt;data&gt;/sync-&lt;account&gt;.db</c>, SQLite): <c>Item</c> = the base of the three-way comparison (per item the last
/// state both sides agreed on), <c>Remote</c> = the mirror of the server (what the feed or the listing said), <c>Upload</c> = uploads in pieces that can be
/// resumed, <c>Meta</c> = the cursor of the feed and what the engine remembers. A cache of the sync: deleting it makes the next start compare both sides from scratch
/// (equal files are adopted by their SHA-256, nothing is lost). One connection, every call under one lock (transfers run in parallel).
/// </summary>
public sealed class StateDb : IDisposable
{
    private const int SchemaVersion = 1;

    private readonly object _gate = new();
    private readonly SqliteConnection _connection;

    public StateDb(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        File = file;
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        Execute("""
            CREATE TABLE IF NOT EXISTS Item (
              Id INTEGER PRIMARY KEY, ParentId INTEGER NULL, Name TEXT NOT NULL, Kind INTEGER NOT NULL, RemoteETag TEXT NULL, RemoteSha256 TEXT NULL,
              RemoteModified INTEGER NOT NULL, Size INTEGER NOT NULL, LocalPath TEXT NOT NULL, LocalMtime INTEGER NOT NULL, LocalSize INTEGER NOT NULL,
              State INTEGER NOT NULL, CreateDate TEXT NOT NULL, UpdateDate TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Remote (
              Id INTEGER PRIMARY KEY, ParentId INTEGER NULL, Name TEXT NOT NULL, Kind INTEGER NOT NULL, Size INTEGER NOT NULL, ETag TEXT NULL, Sha256 TEXT NULL,
              Modified INTEGER NOT NULL, ModifiedBy TEXT NULL);
            CREATE TABLE IF NOT EXISTS Upload (
              LocalPath TEXT PRIMARY KEY, UploadId TEXT NOT NULL, Size INTEGER NOT NULL, LocalMtime INTEGER NOT NULL, ItemId INTEGER NULL, IfMatch TEXT NULL,
              ParentId INTEGER NULL, Name TEXT NULL, CreateDate TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Meta (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
            """);
        if (GetMeta("SchemaVersion") is null)
        {
            SetMeta("SchemaVersion", SchemaVersion.ToString(CultureInfo.InvariantCulture));
        }
    }

    public string File { get; }

    // ---- the base ----

    public Dictionary<long, BaseEntry> LoadBase()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT Id, ParentId, Name, Kind, RemoteETag, RemoteSha256, RemoteModified, Size, LocalPath, LocalMtime, LocalSize, State FROM Item";
            using var reader = command.ExecuteReader();
            var result = new Dictionary<long, BaseEntry>();
            while (reader.Read())
            {
                var entry = new BaseEntry(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), (EntryKind)reader.GetInt32(3), reader.GetString(2),
                    reader.GetString(8), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    new DateTimeOffset(reader.GetInt64(6), TimeSpan.Zero), reader.GetInt64(7), reader.GetInt64(9), reader.GetInt64(10), (ItemState)reader.GetInt32(11));
                result[entry.Id] = entry;
            }

            return result;
        }
    }

    /// <summary>The base entries of these ids (those that have one).</summary>
    public Dictionary<long, BaseEntry> FindBase(IReadOnlyCollection<long> ids)
    {
        var result = new Dictionary<long, BaseEntry>();
        if (ids.Count == 0)
        {
            return result;
        }

        if (ids.Count > 200)
        {
            var all = LoadBase();
            foreach (var id in ids)
            {
                if (all.TryGetValue(id, out var entry))
                {
                    result[id] = entry;
                }
            }

            return result;
        }

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            var names = ids.Select((_, index) => $"$i{index}").ToList();
            command.CommandText = $"SELECT Id, ParentId, Name, Kind, RemoteETag, RemoteSha256, RemoteModified, Size, LocalPath, LocalMtime, LocalSize, State FROM Item WHERE Id IN ({string.Join(',', names)})";
            var index = 0;
            foreach (var id in ids)
            {
                command.Parameters.AddWithValue(names[index++], id);
            }

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var entry = ReadBase(reader);
                result[entry.Id] = entry;
            }
        }

        return result;
    }

    /// <summary>The base entry at a path (relative, '/'), compared as the file system of the folder does (case-insensitive on Windows and macOS).</summary>
    public BaseEntry? FindBaseByPath(string path)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT Id, ParentId, Name, Kind, RemoteETag, RemoteSha256, RemoteModified, Size, LocalPath, LocalMtime, LocalSize, State FROM Item WHERE LocalPath = $path COLLATE NOCASE";
            command.Parameters.AddWithValue("$path", path);
            using var reader = command.ExecuteReader();
            var candidates = new List<BaseEntry>();
            while (reader.Read())
            {
                candidates.Add(ReadBase(reader));
            }

            var exact = candidates.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.Ordinal))
                        ?? candidates.FirstOrDefault(c => SyncPath.Comparer.Equals(c.Path, path));
            if (exact is not null)
            {
                return exact;
            }
        }

        // NOCASE knows ASCII only: names with umlauts in another case
        return LoadBase().Values.FirstOrDefault(entry => SyncPath.Comparer.Equals(entry.Path, path));
    }

    private static BaseEntry ReadBase(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), (EntryKind)reader.GetInt32(3), reader.GetString(2),
            reader.GetString(8), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
            new DateTimeOffset(reader.GetInt64(6), TimeSpan.Zero), reader.GetInt64(7), reader.GetInt64(9), reader.GetInt64(10), (ItemState)reader.GetInt32(11));

    public void SaveBase(BaseEntry entry)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Item (Id, ParentId, Name, Kind, RemoteETag, RemoteSha256, RemoteModified, Size, LocalPath, LocalMtime, LocalSize, State, CreateDate, UpdateDate)
                VALUES ($id, $parent, $name, $kind, $etag, $sha, $modified, $size, $path, $mtime, $lsize, $state, $now, $now)
                ON CONFLICT(Id) DO UPDATE SET ParentId = $parent, Name = $name, Kind = $kind, RemoteETag = $etag, RemoteSha256 = $sha, RemoteModified = $modified,
                  Size = $size, LocalPath = $path, LocalMtime = $mtime, LocalSize = $lsize, State = $state, UpdateDate = $now
                """;
            command.Parameters.AddWithValue("$id", entry.Id);
            command.Parameters.AddWithValue("$parent", (object?)entry.ParentId ?? DBNull.Value);
            command.Parameters.AddWithValue("$name", entry.Name);
            command.Parameters.AddWithValue("$kind", (int)entry.Kind);
            command.Parameters.AddWithValue("$etag", (object?)entry.ETag ?? DBNull.Value);
            command.Parameters.AddWithValue("$sha", (object?)entry.Sha256 ?? DBNull.Value);
            command.Parameters.AddWithValue("$modified", entry.RemoteModified.UtcTicks);
            command.Parameters.AddWithValue("$size", entry.Size);
            command.Parameters.AddWithValue("$path", entry.Path);
            command.Parameters.AddWithValue("$mtime", entry.LocalMtime);
            command.Parameters.AddWithValue("$lsize", entry.LocalSize);
            command.Parameters.AddWithValue("$state", (int)entry.State);
            command.Parameters.AddWithValue("$now", Now());
            command.ExecuteNonQuery();
        }
    }

    public void DeleteBase(long id)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM Item WHERE Id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    // ---- the mirror of the server ----

    public Dictionary<long, RemoteNode> LoadRemote()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT Id, ParentId, Name, Kind, Size, ETag, Sha256, Modified, ModifiedBy FROM Remote";
            using var reader = command.ExecuteReader();
            var result = new Dictionary<long, RemoteNode>();
            while (reader.Read())
            {
                var node = new RemoteNode(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), (EntryKind)reader.GetInt32(3), reader.GetString(2),
                    reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    new DateTimeOffset(reader.GetInt64(7), TimeSpan.Zero), reader.IsDBNull(8) ? null : reader.GetString(8));
                result[node.Id] = node;
            }

            return result;
        }
    }

    /// <summary>Applies changes of the server to the mirror in one transaction (upserts, removals; <paramref name="replaceAll"/>: the mirror is emptied first), with the cursor.</summary>
    public void ApplyRemote(IEnumerable<RemoteNode> upserts, IEnumerable<long> removals, bool replaceAll = false, string? cursor = null)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            if (replaceAll)
            {
                Run(transaction, "DELETE FROM Remote");
            }

            foreach (var node in upserts)
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO Remote (Id, ParentId, Name, Kind, Size, ETag, Sha256, Modified, ModifiedBy) VALUES ($id, $parent, $name, $kind, $size, $etag, $sha, $modified, $by)
                    ON CONFLICT(Id) DO UPDATE SET ParentId = $parent, Name = $name, Kind = $kind, Size = $size, ETag = $etag, Sha256 = $sha, Modified = $modified, ModifiedBy = $by
                    """;
                command.Parameters.AddWithValue("$id", node.Id);
                command.Parameters.AddWithValue("$parent", (object?)node.ParentId ?? DBNull.Value);
                command.Parameters.AddWithValue("$name", node.Name);
                command.Parameters.AddWithValue("$kind", (int)node.Kind);
                command.Parameters.AddWithValue("$size", node.Size);
                command.Parameters.AddWithValue("$etag", (object?)node.ETag ?? DBNull.Value);
                command.Parameters.AddWithValue("$sha", (object?)node.Sha256 ?? DBNull.Value);
                command.Parameters.AddWithValue("$modified", node.Modified.UtcTicks);
                command.Parameters.AddWithValue("$by", (object?)node.ModifiedBy ?? DBNull.Value);
                command.ExecuteNonQuery();
            }

            foreach (var id in removals)
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM Remote WHERE Id = $id";
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }

            if (cursor is not null)
            {
                SetMeta(transaction, "Cursor", cursor);
            }

            transaction.Commit();
        }
    }

    // ---- uploads in pieces ----

    public sealed record PendingUpload(string LocalPath, Guid UploadId, long Size, long LocalMtime, long? ItemId, string? IfMatch, long? ParentId, string? Name);

    public PendingUpload? FindUpload(string localPath)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT UploadId, Size, LocalMtime, ItemId, IfMatch, ParentId, Name FROM Upload WHERE LocalPath = $path";
            command.Parameters.AddWithValue("$path", localPath);
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? new PendingUpload(localPath, Guid.Parse(reader.GetString(0)), reader.GetInt64(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetString(6))
                : null;
        }
    }

    public void SaveUpload(PendingUpload upload)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT OR REPLACE INTO Upload (LocalPath, UploadId, Size, LocalMtime, ItemId, IfMatch, ParentId, Name, CreateDate)
                VALUES ($path, $id, $size, $mtime, $item, $ifmatch, $parent, $name, $now)
                """;
            command.Parameters.AddWithValue("$path", upload.LocalPath);
            command.Parameters.AddWithValue("$id", upload.UploadId.ToString("D"));
            command.Parameters.AddWithValue("$size", upload.Size);
            command.Parameters.AddWithValue("$mtime", upload.LocalMtime);
            command.Parameters.AddWithValue("$item", (object?)upload.ItemId ?? DBNull.Value);
            command.Parameters.AddWithValue("$ifmatch", (object?)upload.IfMatch ?? DBNull.Value);
            command.Parameters.AddWithValue("$parent", (object?)upload.ParentId ?? DBNull.Value);
            command.Parameters.AddWithValue("$name", (object?)upload.Name ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", Now());
            command.ExecuteNonQuery();
        }
    }

    public void DeleteUpload(string localPath)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM Upload WHERE LocalPath = $path";
            command.Parameters.AddWithValue("$path", localPath);
            command.ExecuteNonQuery();
        }
    }

    // ---- meta ----

    public string? GetMeta(string key)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT Value FROM Meta WHERE Key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
    }

    public void SetMeta(string key, string? value)
    {
        lock (_gate)
        {
            SetMeta(null, key, value);
        }
    }

    /// <summary>Forgets the server's side (a reset of the feed, another server): the mirror and the cursor; the base stays.</summary>
    public void ForgetRemote()
    {
        lock (_gate)
        {
            Execute("DELETE FROM Remote; DELETE FROM Meta WHERE Key = 'Cursor';");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _connection.Dispose();
        }
    }

    private void SetMeta(SqliteTransaction? transaction, string key, string? value)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        if (value is null)
        {
            command.CommandText = "DELETE FROM Meta WHERE Key = $key";
        }
        else
        {
            command.CommandText = "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ($key, $value)";
            command.Parameters.AddWithValue("$value", value);
        }

        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    private void Run(SqliteTransaction transaction, string sql)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
