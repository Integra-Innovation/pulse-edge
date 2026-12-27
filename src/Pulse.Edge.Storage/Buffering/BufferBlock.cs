using Microsoft.Data.Sqlite;

namespace Pulse.Edge.Storage.Buffering;

/// <summary>One stored row as it travels between a block file and the sender.</summary>
internal readonly record struct BlockRow(long RowId, string DataSourceId, long TsMs, string Metrics, string Qualities);

/// <summary>
/// One block file: a small SQLite database that only ever grows, then is deleted whole.
///
///   Frames(Id 1..n, DataSourceId, TsMs, Metrics, Qualities)
///   Meta(AckedThrough, MinTsMs, MaxTsMs, Closed)      -- exactly one row
///
/// Rows are never updated or deleted one by one. "Delivered" is a single number: every row up to
/// AckedThrough reached the cloud. That keeps writes to the disk close to the size of the data,
/// which is what wears an SD card, and makes freeing space a file delete instead of a
/// table-wide delete that leaves the file just as large.
///
/// Not thread-safe: TelemetryBuffer calls it under its disk lock.
/// </summary>
internal sealed class BufferBlock : IDisposable
{
    public const string Extension = ".db";

    private readonly HashSet<long> _ackedAhead = [];
    private SqliteConnection? _connection;
    private long _persistedAck;
    private DateTime _seenWriteUtc;

    private BufferBlock(long seq, string path)
    {
        Seq = seq;
        FilePath = path;
        CreatedUtc = DateTime.UtcNow;
    }

    public long Seq { get; }
    public string FilePath { get; }
    public DateTime CreatedUtc { get; }
    public long Rows { get; private set; }
    public long AckedThrough { get; private set; }
    public long MinTsMs { get; private set; }
    public long MaxTsMs { get; private set; }
    public long SizeBytes { get; private set; }

    /// <summary>Rows up to here were handed to the sender by this process, or delivered.</summary>
    public long ReadThrough { get; private set; }

    /// <summary>Rows held in memory for sending; a read from disk skips them.</summary>
    public HashSet<long> Loaded { get; } = [];

    public long PendingRows => Math.Max(0, Rows - AckedThrough - _ackedAhead.Count);
    public bool IsFullyAcked => PendingRows == 0;
    public bool HasUnread => ReadThrough < Rows;

    private static string PathFor(string directory, long seq) => Path.Combine(directory, seq.ToString("D12", System.Globalization.CultureInfo.InvariantCulture) + Extension);

    public static bool TryParseSeq(string path, out long seq) =>
        long.TryParse(Path.GetFileNameWithoutExtension(path), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out seq);

    /// <summary>
    /// Creates the next block. It is built under a temporary name and then renamed, so another
    /// process never sees a half-made file, and a name that is already taken moves to the next.
    /// </summary>
    public static BufferBlock Create(string directory, long seq)
    {
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var connection = Open(temp, SqliteOpenMode.ReadWriteCreate))
            {
                Execute(connection, """
                    CREATE TABLE Frames (Id INTEGER PRIMARY KEY, DataSourceId TEXT NOT NULL, TsMs INTEGER NOT NULL, Metrics TEXT NOT NULL, Qualities TEXT NOT NULL);
                    CREATE TABLE Meta (Id INTEGER PRIMARY KEY CHECK (Id = 1), AckedThrough INTEGER NOT NULL, MinTsMs INTEGER NOT NULL, MaxTsMs INTEGER NOT NULL, Closed INTEGER NOT NULL);
                    INSERT INTO Meta VALUES (1, 0, 0, 0, 0);
                    """);
            }

            while (true)
            {
                var path = PathFor(directory, seq);
                try
                {
                    File.Move(temp, path, overwrite: false);
                    File.Delete(temp + "-journal"); // empty, and it would keep the old name
                    var block = new BufferBlock(seq, path);
                    block.Refresh();
                    return block;
                }
                catch (IOException) when (File.Exists(path))
                {
                    seq++;
                }
            }
        }
        catch
        {
            DeleteFiles(temp);
            throw;
        }
    }

    public static BufferBlock OpenExisting(string path, long seq)
    {
        var block = new BufferBlock(seq, path);
        try
        {
            block.Refresh();
            block.ReadThrough = block.AckedThrough;
            return block;
        }
        catch
        {
            block.Dispose();
            throw;
        }
        finally
        {
            block.Release();
        }
    }

    /// <summary>True when the file changed since it was last looked at (another process wrote to it).</summary>
    public bool ChangedOnDisk()
    {
        var info = new FileInfo(FilePath);
        return info.Exists && (info.Length != SizeBytes || info.LastWriteTimeUtc != _seenWriteUtc);
    }

    /// <summary>Reads the counters again. Never moves the delivered mark backwards.</summary>
    public void Refresh()
    {
        using var command = Connection().CreateCommand();
        command.CommandText = "SELECT AckedThrough, MinTsMs, MaxTsMs, (SELECT COALESCE(MAX(Id), 0) FROM Frames) FROM Meta";
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new SqliteException("The buffer block has no Meta row.", 11);
            _persistedAck = reader.GetInt64(0);
            AckedThrough = Math.Max(AckedThrough, _persistedAck);
            MinTsMs = reader.GetInt64(1);
            MaxTsMs = reader.GetInt64(2);
            Rows = reader.GetInt64(3);
        }
        StatFile();
    }

    /// <summary>
    /// Adds rows in one transaction and returns the first new row id, or null when another
    /// process closed this block in the meantime (the caller then starts a new one).
    /// </summary>
    public long? Append(IReadOnlyList<(string DataSourceId, long TsMs, string Metrics, string Qualities)> rows)
    {
        var connection = Connection();
        using var transaction = connection.BeginTransaction();
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT Closed FROM Meta";
            if (Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0) return null;
        }

        var first = Rows + 1;
        var id = Rows;
        long min = Rows == 0 ? long.MaxValue : MinTsMs, max = Rows == 0 ? long.MinValue : MaxTsMs;
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Frames VALUES ($id, $ds, $ts, $m, $q)";
            var pId = insert.Parameters.Add("$id", SqliteType.Integer);
            var pDs = insert.Parameters.Add("$ds", SqliteType.Text);
            var pTs = insert.Parameters.Add("$ts", SqliteType.Integer);
            var pM = insert.Parameters.Add("$m", SqliteType.Text);
            var pQ = insert.Parameters.Add("$q", SqliteType.Text);
            foreach (var row in rows)
            {
                pId.Value = ++id;
                pDs.Value = row.DataSourceId;
                pTs.Value = row.TsMs;
                pM.Value = row.Metrics;
                pQ.Value = row.Qualities;
                insert.ExecuteNonQuery();
                min = Math.Min(min, row.TsMs);
                max = Math.Max(max, row.TsMs);
            }
        }
        using (var meta = connection.CreateCommand())
        {
            meta.Transaction = transaction;
            meta.CommandText = "UPDATE Meta SET MinTsMs = $min, MaxTsMs = $max";
            meta.Parameters.AddWithValue("$min", min);
            meta.Parameters.AddWithValue("$max", max);
            meta.ExecuteNonQuery();
        }
        transaction.Commit();

        Rows = id;
        MinTsMs = min;
        MaxTsMs = max;
        StatFile();
        return first;
    }

    /// <summary>Reads the next rows not yet handed out, oldest first, and moves the read mark.</summary>
    public List<BlockRow> ReadNext(int limit)
    {
        var result = new List<BlockRow>();
        while (result.Count < limit && HasUnread)
        {
            var page = Select("WHERE Id > $from ORDER BY Id LIMIT $limit", ReadThrough, limit - result.Count);
            if (page.Count == 0)
            {
                ReadThrough = Rows;
                break;
            }
            ReadThrough = page[^1].RowId;
            result.AddRange(page.Where(r => !Loaded.Contains(r.RowId) && !_ackedAhead.Contains(r.RowId)));
        }
        return result;
    }

    /// <summary>The newest undelivered rows, newest first (for the Buffer page).</summary>
    public List<BlockRow> ReadNewest(int limit) =>
        Select("WHERE Id > $from ORDER BY Id DESC LIMIT $limit", AckedThrough, limit).Where(r => !_ackedAhead.Contains(r.RowId)).ToList();

    private List<BlockRow> Select(string tail, long from, int limit)
    {
        using var command = Connection().CreateCommand();
        command.CommandText = "SELECT Id, DataSourceId, TsMs, Metrics, Qualities FROM Frames " + tail;
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var rows = new List<BlockRow>();
        while (reader.Read())
        {
            rows.Add(new BlockRow(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4)));
        }
        return rows;
    }

    /// <summary>
    /// Marks one row delivered. The stored mark only moves over an unbroken run, so a row
    /// delivered out of order is remembered in memory; after a crash it is sent again, which the
    /// cloud treats as the same reading.
    /// </summary>
    public void Ack(long rowId)
    {
        Loaded.Remove(rowId);
        if (rowId <= AckedThrough) return;
        _ackedAhead.Add(rowId);
        while (_ackedAhead.Remove(AckedThrough + 1)) AckedThrough++;
        // Rows can be delivered before they were ever read back (sent from memory while they were
        // being written); a later read must not pick them up again.
        ReadThrough = Math.Max(ReadThrough, AckedThrough);
    }

    /// <summary>A row leaves memory unsent: a later read from disk must find it again.</summary>
    public void Unload(long rowId)
    {
        Loaded.Remove(rowId);
        ReadThrough = Math.Max(AckedThrough, Math.Min(ReadThrough, rowId - 1));
    }

    public void PersistAck()
    {
        if (AckedThrough == _persistedAck) return;
        using var command = Connection().CreateCommand();
        command.CommandText = "UPDATE Meta SET AckedThrough = MAX(AckedThrough, $ack)";
        command.Parameters.AddWithValue("$ack", AckedThrough);
        command.ExecuteNonQuery();
        _persistedAck = AckedThrough;
        StatFile();
    }

    /// <summary>
    /// Closes the block for every process, then deletes the file. Without <paramref name="force"/>
    /// it only does so when nothing undelivered is left; it re-checks inside the transaction, so
    /// rows another process adds at the same moment are never deleted.
    /// </summary>
    public bool TryDelete(bool force)
    {
        try
        {
            var connection = Connection();
            using (var transaction = connection.BeginTransaction())
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "UPDATE Meta SET Closed = 1 WHERE $force OR (SELECT COALESCE(MAX(Id), 0) FROM Frames) <= $rows";
                command.Parameters.AddWithValue("$force", force);
                command.Parameters.AddWithValue("$rows", Rows);
                if (command.ExecuteNonQuery() == 0)
                {
                    transaction.Rollback();
                    Refresh();
                    return false;
                }
                transaction.Commit();
            }
        }
        catch (SqliteException) when (force)
        {
            // A full disk or a damaged file must not stop the delete that frees the space.
        }

        Release();
        return DeleteFiles(FilePath);
    }

    /// <summary>Moves a damaged file aside so it can be examined, and stops using it.</summary>
    public static void Quarantine(string path)
    {
        try { File.Move(path, Path.ChangeExtension(path, ".damaged"), overwrite: true); }
        catch (IOException) { DeleteFiles(path); }
        try { File.Delete(path + "-journal"); } catch (IOException) { }
    }

    public static bool DeleteFiles(string path)
    {
        try
        {
            File.Delete(path);
            File.Delete(path + "-journal");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // Windows: another process still has it open. Tried again later.
        }
    }

    /// <summary>Closes the file handle; the next use opens it again.</summary>
    public void Release()
    {
        _connection?.Dispose();
        _connection = null;
    }

    public void Dispose() => Release();

    private void StatFile()
    {
        var info = new FileInfo(FilePath);
        if (!info.Exists) return;
        SizeBytes = info.Length;
        _seenWriteUtc = info.LastWriteTimeUtc;
    }

    private SqliteConnection Connection() => _connection ??= Open(FilePath, SqliteOpenMode.ReadWrite);

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        // Pooling off: a pooled connection keeps the file open after Dispose, and Windows then
        // refuses to delete it.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 10,
        }.ToString());
        try
        {
            connection.Open();
            // A rollback journal, not WAL: these files are append-only, and WAL would write every
            // row twice. FULL = the data is on the disk when the commit returns.
            Execute(connection, "PRAGMA journal_mode = TRUNCATE; PRAGMA synchronous = FULL;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
