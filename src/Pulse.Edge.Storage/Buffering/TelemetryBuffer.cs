using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pulse.Edge.Storage.Models;

namespace Pulse.Edge.Storage.Buffering;

/// <summary>Something the operator should hear about; the storage service writes it to the diagnostic log.</summary>
public sealed record BufferNotice(string Level, string Code, string Message, string Details);

public sealed record BufferStatus(
    BufferLimits Limits,
    long UsedBytes,
    long UsableBytes,
    long? DiskFreeBytes,
    long PendingRows,
    long MemoryRows,
    DateTime? OldestPendingUtc,
    double RowsPerSecond,
    double? DaysAtCurrentRate);

/// <summary>
/// The store-and-forward telemetry buffer.
///
///   poller ─> recent rows in memory ─(after a few seconds)─> block files on disk ─> oldest file deleted when full
///                  │ live lane                                    │ backlog lane
///                  └──────────────────> sender <──────────────────┘
///
/// Recent rows stay in memory for sending for LiveWindow, also after they were written to disk.
/// Older than that they are backlog and are read back from the files.
///
/// While the cloud answers quickly, rows leave from memory and the disk is not written at all.
/// Rows still waiting after BufferLimits.MemoryTime are written together in one transaction, so a
/// power cut loses at most that many seconds.
///
/// One instance per directory per process (<see cref="ForDirectory"/>). Two processes may share
/// the directory (split dev mode): each writes its own block files.
///
/// Locks: _disk is held around file work, _gate around the memory lists. Order: _disk, then
/// _gate. A poller only ever takes _gate, so a slow SD card never delays polling.
/// </summary>
public sealed class TelemetryBuffer : IDisposable
{
    /// <summary>Matches the cloud: its nightly energy repair looks back far enough for 7 days late.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>
    /// How long an unsent row counts as live. Long enough that a slow answer or two does not turn
    /// current readings into backlog.
    /// </summary>
    private static readonly TimeSpan LiveWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBlockAge = TimeSpan.FromHours(1);
    /// <summary>The age rule waits until the clock ran normally this long, so a wrong time does not empty the buffer.</summary>
    private static readonly TimeSpan ClockTrust = TimeSpan.FromHours(1);
    private static readonly TimeSpan LossNoticeInterval = TimeSpan.FromMinutes(15);
    private const int FlushAtRows = 5_000;
    private const int MaxMemoryRows = 20_000;

    private static readonly ConcurrentDictionary<string, Lazy<TelemetryBuffer>> Shared = new();

    private readonly object _disk = new();
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly Options _options;
    private readonly Timer? _timer;
    private readonly ConcurrentQueue<BufferNotice> _notices = new();

    // Guarded by _disk.
    private readonly List<BufferBlock> _blocks = []; // oldest first
    private BufferBlock? _active;
    private DateTime _lastMaintenanceUtc = DateTime.MinValue;
    private TimeSpan _clockOffset;
    private TimeSpan _clockSteadySince;
    private DateTime _lastLimitsUtc = DateTime.MinValue;
    private DateTime _lastLossNoticeUtc = DateTime.MinValue;
    private DateTime _lastWriteFailureNoticeUtc = DateTime.MinValue;
    private long _lostRows;
    private long _lostFromMs = long.MaxValue;
    private long _lostToMs = long.MinValue;
    private string _lostReason = "";

    // Guarded by _gate.
    private readonly List<Row> _recent = [];                               // the live lane, oldest first; on disk too once Block is set
    private int _unwritten;                                                // rows in _recent that are not on disk yet
    private readonly Dictionary<(string, long), Row> _mergeable = [];      // rows a later metric may still join
    private readonly List<Row> _fromDisk = [];                             // read back for sending, oldest first
    private readonly Dictionary<long, Row> _inFlight = [];
    private long _nextId;
    private long _countedRows;
    private DateTime _countingSinceUtc;
    private double? _rowsPerSecond;
    private Row? _lastRow;

    private volatile BufferLimits _limits;

    public sealed class Options
    {
        /// <summary>Works out the limits; gets the bytes the buffer uses now.</summary>
        public required Func<long, BufferLimits> LoadLimits { get; init; }
        public Action<BufferNotice> Notify { get; init; } = _ => { };
        public Func<long?>? DiskFreeBytes { get; init; }
        public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
        /// <summary>Time that only runs forward, whatever happens to the clock.</summary>
        public Func<TimeSpan> Uptime { get; init; } = () => TimeSpan.FromMilliseconds(Environment.TickCount64);
        /// <summary>False in tests, which call <see cref="Tick"/> themselves.</summary>
        public bool RunTimer { get; init; } = true;
    }

    private sealed class Row
    {
        public required long Id;
        public required string DataSourceId;
        public required long TsMs;
        public required DateTime QueuedUtc;
        public Dictionary<string, double>? Metrics;
        public Dictionary<string, string>? Qualities;
        public string MetricsJson = "";
        public string QualitiesJson = "";
        public int Retries;
        public bool InFlight;
        public BufferBlock? Block;
        public long BlockRowId;

        /// <summary>Turns the row into its final text; from here on nothing may join it.</summary>
        public void Freeze()
        {
            if (Metrics == null) return;
            MetricsJson = JsonSerializer.Serialize(Metrics);
            QualitiesJson = JsonSerializer.Serialize(Qualities);
            Metrics = null;
            Qualities = null;
        }

        public QueueTelemetry ToModel() => new()
        {
            Id = Id,
            DataSourceId = DataSourceId,
            Timestamp = FromMs(TsMs),
            MetricsJson = Metrics == null ? MetricsJson : JsonSerializer.Serialize(Metrics),
            QualitiesJson = Qualities == null ? QualitiesJson : JsonSerializer.Serialize(Qualities),
            RetryCount = Retries,
            IsSending = InFlight,
        };
    }

    public TelemetryBuffer(string directory, Options options)
    {
        _directory = Path.GetFullPath(directory);
        _options = options;
        _countingSinceUtc = options.UtcNow();
        _clockSteadySince = options.Uptime();
        _clockOffset = _countingSinceUtc - DateTime.UnixEpoch - _clockSteadySince;
        lock (_disk)
        {
            Rescan();
            _limits = options.LoadLimits(UsedBytes());
            _lastLimitsUtc = options.UtcNow();
        }
        if (options.RunTimer) _timer = new Timer(_ => Tick(), null, 1_000, 1_000);
    }

    /// <summary>The process-wide buffer of a directory; <paramref name="options"/> is used only the first time.</summary>
    public static TelemetryBuffer ForDirectory(string directory, Func<Options> options)
    {
        var key = Path.GetFullPath(directory);
        return Shared.GetOrAdd(key, k => new Lazy<TelemetryBuffer>(() =>
        {
            var buffer = new TelemetryBuffer(k, options());
            // Runs after a normal stop (service stop, Ctrl+C), so a restart loses nothing.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => buffer.Dispose();
            return buffer;
        })).Value;
    }

    // ── Writing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Adds readings to the row of (source, millisecond). Readings of one poll tick that arrive one
    /// by one share a row until it is sent or written to disk; a later one starts another row with
    /// the same time, which the cloud merges.
    /// </summary>
    public void Enqueue(string dataSourceId, DateTime timestamp, IEnumerable<KeyValuePair<string, (double? Value, string Quality)>> metrics)
    {
        var tsMs = ToMs(timestamp);
        var flushNow = false;
        lock (_gate)
        {
            if (!_mergeable.TryGetValue((dataSourceId, tsMs), out var row))
            {
                row = new Row
                {
                    Id = ++_nextId, DataSourceId = dataSourceId, TsMs = tsMs, QueuedUtc = _options.UtcNow(),
                    Metrics = [], Qualities = [],
                };
                _recent.Add(row);
                _unwritten++;
                _mergeable[(dataSourceId, tsMs)] = row;
                _countedRows++;
                _lastRow = row;
                flushNow = _unwritten == FlushAtRows;
            }

            foreach (var (name, (value, quality)) in metrics)
            {
                if (value is { } number && double.IsFinite(number))
                {
                    row.Metrics![name] = number;
                    row.Qualities![name] = quality;
                }
                else
                {
                    row.Metrics!.Remove(name);
                    // JSON cannot hold NaN or infinity, and one such value would block the whole
                    // file write: keep the fact that a reading came, not the number.
                    row.Qualities![name] = value.HasValue && quality == "Good" ? "Uncertain" : quality;
                }
            }
        }
        if (flushNow) _timer?.Change(0, 1_000);
    }

    /// <summary>Writes rows straight to disk (rows from the old queue table, refused rows to try again).</summary>
    public void Import(IReadOnlyList<QueueTelemetry> rows)
    {
        if (rows.Count == 0) return;
        lock (_disk)
        {
            AppendToActive(rows.Select(r => (r.DataSourceId, ToMs(r.Timestamp), r.MetricsJson, r.QualitiesJson)).ToList());
        }
    }

    // ── Sending ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Takes up to <paramref name="limit"/> rows for sending, all oldest first: the backlog, and
    /// the recent rows once there is none. Each must come back through Complete or Fail.
    /// </summary>
    public List<QueueTelemetry> Claim(int limit) => Take(limit, backlog: true, recent: true);

    /// <summary>Takes recent rows only.</summary>
    public List<QueueTelemetry> ClaimLive(int limit) => Take(limit, backlog: false, recent: true);

    /// <summary>Takes rows older than the live window only: rows waiting for a retry, then the disk.</summary>
    public List<QueueTelemetry> ClaimBacklog(int limit) => Take(limit, backlog: true, recent: false);

    private List<QueueTelemetry> Take(int limit, bool backlog, bool recent)
    {
        try
        {
            lock (_disk)
            {
                List<Row> taken = [];
                if (backlog)
                {
                    lock (_gate) taken = _fromDisk.Where(r => !r.InFlight).Take(limit).ToList();
                    if (taken.Count == 0) taken = LoadFromDisk(limit);
                }
                lock (_gate)
                {
                    if (taken.Count == 0 && recent) taken = _recent.Where(r => !r.InFlight).Take(limit).ToList();
                    foreach (var row in taken)
                    {
                        row.InFlight = true;
                        row.Freeze();
                        _mergeable.Remove((row.DataSourceId, row.TsMs));
                        _inFlight[row.Id] = row;
                    }
                    return taken.Select(r => r.ToModel()).ToList();
                }
            }
        }
        finally
        {
            SendNotices();
        }
    }

    public void Complete(IEnumerable<long> ids)
    {
        lock (_disk)
        {
            var delivered = TakeInFlight(ids);
            lock (_gate)
            {
                var set = delivered.ToHashSet();
                _unwritten -= _recent.RemoveAll(r => r.Block == null && set.Contains(r));
                _recent.RemoveAll(set.Contains);
                _fromDisk.RemoveAll(set.Contains);
            }
            foreach (var row in delivered.Where(r => r.Block != null)) row.Block!.Ack(row.BlockRowId);
            RemoveDeliveredBlocks();
        }
    }

    public void Fail(IEnumerable<long> ids)
    {
        lock (_disk)
        {
            var failed = TakeInFlight(ids);
            lock (_gate)
            {
                foreach (var row in failed)
                {
                    row.InFlight = false;
                    row.Retries++;
                }
            }
        }
    }

    private List<Row> TakeInFlight(IEnumerable<long> ids)
    {
        lock (_gate)
        {
            var rows = new List<Row>();
            foreach (var id in ids)
            {
                if (_inFlight.Remove(id, out var row)) rows.Add(row);
            }
            return rows;
        }
    }

    private List<Row> LoadFromDisk(int limit)
    {
        if (_blocks.All(b => !b.HasUnread)) Rescan();
        foreach (var block in _blocks.ToList())
        {
            if (!block.HasUnread) continue;
            List<BlockRow> stored;
            try
            {
                stored = block.ReadNext(limit);
            }
            catch (SqliteException ex)
            {
                if (IsDamaged(ex)) SetDamagedAside(block, ex);
                else _notices.Enqueue(new BufferNotice("Error", "BUFFER_READ_FAILED", "A telemetry buffer file could not be read. It will be tried again.", ex.Message));
                continue;
            }
            if (stored.Count == 0) continue;

            lock (_gate)
            {
                var rows = stored.Select(s => new Row
                {
                    Id = ++_nextId, DataSourceId = s.DataSourceId, TsMs = s.TsMs, QueuedUtc = _options.UtcNow(),
                    MetricsJson = s.Metrics, QualitiesJson = s.Qualities, Block = block, BlockRowId = s.RowId,
                }).ToList();
                foreach (var row in rows) block.Loaded.Add(row.BlockRowId);
                _fromDisk.AddRange(rows);
                return rows;
            }
        }
        return [];
    }

    // ── Once a second ────────────────────────────────────────────────────────

    public void Tick()
    {
        try
        {
            // A tick that finds the previous one still writing to a slow disk just skips.
            if (!Monitor.TryEnter(_disk)) return;
            try
            {
                WriteMemory(force: false);
                EndLiveWindow();
                var now = _options.UtcNow();
                if ((now - _lastMaintenanceUtc).Duration() >= TimeSpan.FromSeconds(5))
                {
                    _lastMaintenanceUtc = now;
                    Maintain(now);
                }
            }
            finally
            {
                Monitor.Exit(_disk);
            }
        }
        catch (Exception ex)
        {
            _notices.Enqueue(new BufferNotice("Error", "BUFFER_MAINTENANCE_FAILED", "Telemetry buffer maintenance failed. It will be tried again.", ex.Message));
        }
        finally
        {
            SendNotices();
        }
    }

    /// <summary>Writes everything in memory to disk now.</summary>
    public void Flush()
    {
        lock (_disk) WriteMemory(force: true);
        SendNotices();
    }

    private void WriteMemory(bool force)
    {
        List<Row> rows;
        lock (_gate)
        {
            rows = _recent.Where(r => r.Block == null).ToList();
            if (rows.Count == 0) return;
            var waited = _options.UtcNow() - rows[0].QueuedUtc;
            // Duration(): a clock set backwards must not hold rows in memory.
            if (!force && waited.Duration() < _limits.MemoryTime && rows.Count < FlushAtRows) return;
            foreach (var row in rows)
            {
                row.Freeze();
                _mergeable.Remove((row.DataSourceId, row.TsMs));
            }
        }

        BufferBlock block;
        long first;
        try
        {
            (block, first) = AppendToActive(rows.Select(r => (r.DataSourceId, r.TsMs, r.MetricsJson, r.QualitiesJson)).ToList());
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            WriteFailed(ex);
            return;
        }

        lock (_gate)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].Block = block;
                rows[i].BlockRowId = first + i;
                block.Loaded.Add(first + i);
            }
            _unwritten -= rows.Count;
        }
    }

    /// <summary>
    /// Rows that could not be sent within the live window leave memory and become backlog: they
    /// are on disk already, and the block hands them out again when the backlog lane gets there.
    /// </summary>
    private void EndLiveWindow()
    {
        lock (_gate)
        {
            var now = _options.UtcNow();
            var excess = _recent.Count - MaxMemoryRows;
            var ended = _recent.Where((r, i) => r.Block != null && !r.InFlight && (i < excess || (now - r.QueuedUtc).Duration() > LiveWindow)).ToHashSet();
            if (ended.Count == 0) return;
            foreach (var row in ended) row.Block!.Unload(row.BlockRowId);
            _recent.RemoveAll(ended.Contains);
        }
    }

    private (BufferBlock Block, long FirstRowId) AppendToActive(IReadOnlyList<(string, long, string, string)> rows)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (_active != null && (_active.SizeBytes >= _limits.BlockBytes || BlockAge(_active) >= MaxBlockAge)) _active = null;
            if (_active == null)
            {
                _active = BufferBlock.Create(_directory, NextSeq());
                _blocks.Add(_active);
            }
            try
            {
                if (_active.Append(rows) is { } first) return (_active, first);
            }
            catch (SqliteException ex) when (IsDamaged(ex) && attempt == 0)
            {
                SetDamagedAside(_active, ex);
                continue;
            }
            // Closed by the other process: it already took every row in it.
            _blocks.Remove(_active);
            _active.Dispose();
            _active = null;
            if (attempt > 2) throw new IOException("Could not start a new telemetry buffer file.");
        }
    }

    /// <summary>
    /// File numbers rise with time, so a number is not used again after the directory was empty.
    /// The other process of split mode may still remember a deleted file by its number.
    /// </summary>
    private long NextSeq() => Math.Max(_blocks.Count == 0 ? 0 : _blocks[^1].Seq + 1, ToMs(_options.UtcNow()) / 1_000);

    private void WriteFailed(Exception ex)
    {
        // Out of space (13 = SQLITE_FULL): give back the oldest file now instead of at the next check.
        if (ex is SqliteException { SqliteErrorCode: 13 } && _blocks.Count > 1) Drop(_blocks[0], "the disk is full");

        lock (_gate)
        {
            var excess = _unwritten - MaxMemoryRows;
            if (excess > 0)
            {
                var dropped = _recent.Where(r => r.Block == null && !r.InFlight).Take(excess).ToHashSet();
                CountLoss(dropped.Count, dropped.Min(r => (long?)r.TsMs) ?? 0, dropped.Max(r => (long?)r.TsMs) ?? 0, "the disk cannot be written");
                _recent.RemoveAll(dropped.Contains);
                _unwritten -= dropped.Count;
            }
        }

        var now = _options.UtcNow();
        if ((now - _lastWriteFailureNoticeUtc).Duration() < LossNoticeInterval) return;
        _lastWriteFailureNoticeUtc = now;
        _notices.Enqueue(new BufferNotice("Critical", "BUFFER_WRITE_FAILED",
            "Telemetry could not be written to disk. New readings stay in memory and are tried again every second.", ex.Message));
    }

    private void Maintain(DateTime now)
    {
        Rescan();
        if ((now - _lastLimitsUtc).Duration() >= TimeSpan.FromSeconds(30)) ReloadLimits();

        foreach (var block in _blocks.ToList())
        {
            try { block.PersistAck(); }
            catch (SqliteException ex) when (IsDamaged(ex)) { SetDamagedAside(block, ex); }
            catch (SqliteException) { /* Busy or full: the mark is only an optimisation, next time. */ }
        }

        if (_active != null && BlockAge(_active) >= MaxBlockAge) _active = null;
        RemoveDeliveredBlocks();

        var oldestAllowed = ToMs(now - MaxAge);
        while (ClockIsSteady(now) && _blocks.Count > 0 && _blocks[0].Rows > 0 && _blocks[0].MaxTsMs < oldestAllowed) Drop(_blocks[0], "it was older than 7 days");
        EnforceSize();
        MeasureRate(now);
        SendLossNotice(now);

        // Keep only the file being read and the file being written open: a week offline is
        // hundreds of files.
        var reading = _blocks.Find(b => b.HasUnread);
        foreach (var block in _blocks.Where(b => b != _active && b != reading)) block.Release();
    }

    private void EnforceSize()
    {
        // The file being written is never dropped. A disk that is full although the buffer is at
        // its minimum is handled when a write fails.
        var used = UsedBytes();
        var usable = _limits.UsableBytes(used, DiskFree());
        var reason = usable < _limits.MaxBytes ? "the disk is almost full" : "the buffer reached its size limit";
        while (used > usable && _blocks.Count > 0 && _blocks[0] != _active)
        {
            Drop(_blocks[0], reason);
            used = UsedBytes();
        }
    }

    /// <summary>False for a while after a start or a clock change (no battery clock, wrong time set by hand).</summary>
    private bool ClockIsSteady(DateTime now)
    {
        var uptime = _options.Uptime();
        var offset = now - DateTime.UnixEpoch - uptime;
        if ((offset - _clockOffset).Duration() > TimeSpan.FromMinutes(5)) _clockSteadySince = uptime;
        _clockOffset = offset;
        return uptime - _clockSteadySince >= ClockTrust;
    }

    private void Drop(BufferBlock block, string reason)
    {
        if (block.PendingRows > 0) CountLoss(block.PendingRows, block.MinTsMs, block.MaxTsMs, reason);
        Forget(block);
        // If Windows refuses because another program holds the file, the next Rescan finds it
        // again; Closed is already set, so nothing writes to it.
        block.TryDelete(force: true);
        block.Dispose();
    }

    private void RemoveDeliveredBlocks()
    {
        foreach (var block in _blocks.Where(b => b != _active && b.IsFullyAcked).ToList())
        {
            try
            {
                if (!block.TryDelete(force: false)) continue;
            }
            catch (SqliteException)
            {
                continue; // Busy: next time.
            }
            Forget(block);
            block.Dispose();
        }
    }

    private void Forget(BufferBlock block)
    {
        _blocks.Remove(block);
        if (_active == block) _active = null;
        lock (_gate)
        {
            _fromDisk.RemoveAll(r => r.Block == block);
            _recent.RemoveAll(r => r.Block == block);
        }
    }

    private void SetDamagedAside(BufferBlock block, Exception ex)
    {
        Forget(block);
        block.Dispose();
        BufferBlock.Quarantine(block.FilePath);
        _notices.Enqueue(new BufferNotice("Critical", "BUFFER_BLOCK_DAMAGED",
            $"A telemetry buffer file is damaged and was set aside. Up to {block.PendingRows:N0} reading(s) from {Describe(block.MinTsMs, block.MaxTsMs)} were not sent.",
            $"{Path.GetFileName(block.FilePath)}: {ex.Message}"));
    }

    /// <summary>11 = SQLITE_CORRUPT, 26 = SQLITE_NOTADB, 1 = the tables are missing.</summary>
    private static bool IsDamaged(SqliteException ex) => ex.SqliteErrorCode is 11 or 26 or 1;

    /// <summary>Matches the list with the directory: files left by a restart, or by the other process.</summary>
    private void Rescan()
    {
        if (!Directory.Exists(_directory)) return;
        var files = new Dictionary<string, long>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*" + BufferBlock.Extension))
        {
            if (BufferBlock.TryParseSeq(path, out var seq)) files[path] = seq;
        }

        foreach (var gone in _blocks.Where(b => !files.ContainsKey(b.FilePath)).ToList())
        {
            Forget(gone);
            gone.Dispose();
        }

        var known = _blocks.ToDictionary(b => b.FilePath);
        var added = false;
        foreach (var (path, seq) in files)
        {
            try
            {
                if (!known.TryGetValue(path, out var block))
                {
                    _blocks.Add(BufferBlock.OpenExisting(path, seq));
                    added = true;
                }
                else if (block != _active && block.ChangedOnDisk())
                {
                    block.Refresh();
                }
            }
            catch (SqliteException ex) when (IsDamaged(ex))
            {
                BufferBlock.Quarantine(path);
                _notices.Enqueue(new BufferNotice("Critical", "BUFFER_BLOCK_DAMAGED",
                    "A telemetry buffer file is damaged and was set aside. Its readings were not sent.", $"{Path.GetFileName(path)}: {ex.Message}"));
            }
            catch (SqliteException)
            {
                // Busy: the other process is writing. Next time.
            }
        }
        if (added) _blocks.Sort((a, b) => a.Seq.CompareTo(b.Seq));

        // Leftovers: a half-made block from a crash, and damaged files nobody looked at.
        foreach (var path in Directory.EnumerateFiles(_directory, "*.tmp").Concat(Directory.EnumerateFiles(_directory, "*.damaged")))
        {
            var keep = path.EndsWith(".tmp", StringComparison.Ordinal) ? TimeSpan.FromHours(1) : MaxAge;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > keep) BufferBlock.DeleteFiles(path);
        }
    }

    // ── Status and settings ──────────────────────────────────────────────────

    public void ReloadLimits()
    {
        lock (_disk)
        {
            _limits = _options.LoadLimits(UsedBytes());
            _lastLimitsUtc = _options.UtcNow();
        }
    }

    public BufferLimits Limits => _limits;

    /// <summary>True while rows that missed the live lane still wait, also when they are being sent right now.</summary>
    public bool HasBacklog()
    {
        lock (_disk)
        {
            var onDisk = _blocks.Sum(b => b.PendingRows);
            lock (_gate) return onDisk > _recent.Count(r => r.Block != null);
        }
    }

    public long PendingRows()
    {
        lock (_disk) return _blocks.Sum(b => b.PendingRows) + MemoryRows();
    }

    public BufferStatus Status()
    {
        lock (_disk)
        {
            var used = UsedBytes();
            var diskFree = DiskFree();
            var usable = _limits.UsableBytes(used, diskFree);
            var stored = _blocks.Sum(b => b.Rows);
            long? oldest = _blocks.Where(b => b.PendingRows > 0).Select(b => (long?)b.MinTsMs).FirstOrDefault();
            double rate;
            double bytesPerRow;
            lock (_gate)
            {
                oldest = _fromDisk.Count > 0 ? _fromDisk[0].TsMs : oldest ?? (_recent.Count > 0 ? _recent[0].TsMs : null);
                var elapsed = (_options.UtcNow() - _countingSinceUtc).TotalSeconds;
                rate = _rowsPerSecond ?? (elapsed >= 5 ? _countedRows / elapsed : 0);
                // Measured from the files once they hold enough rows; before that, from the last
                // row plus SQLite's own overhead.
                var last = _lastRow?.ToModel();
                bytesPerRow = stored >= 1_000 ? (double)used / stored
                    : last == null ? 0 : last.MetricsJson.Length + last.QualitiesJson.Length + last.DataSourceId.Length + 30;
            }
            var bytesPerDay = rate * bytesPerRow * 86_400;
            return new BufferStatus(
                _limits, used, usable, diskFree,
                _blocks.Sum(b => b.PendingRows) + MemoryRows(), MemoryRows(),
                oldest is { } ms ? FromMs(ms) : null,
                rate,
                bytesPerDay > 0 ? usable / bytesPerDay : null);
        }
    }

    /// <summary>The newest waiting rows, newest first.</summary>
    public List<QueueTelemetry> Newest(int limit)
    {
        lock (_disk)
        {
            List<QueueTelemetry> result;
            Dictionary<(long, long), Row> tracked;
            lock (_gate)
            {
                result = _recent.Where(r => r.Block == null).Reverse().Take(limit).Select(r => r.ToModel()).ToList();
                tracked = _fromDisk.Concat(_recent).Concat(_inFlight.Values).Where(r => r.Block != null).DistinctBy(r => r.Id)
                    .ToDictionary(r => (r.Block!.Seq, r.BlockRowId));
            }
            foreach (var block in _blocks.AsEnumerable().Reverse())
            {
                if (result.Count >= limit) break;
                try
                {
                    foreach (var stored in block.ReadNewest(limit - result.Count))
                    {
                        tracked.TryGetValue((block.Seq, stored.RowId), out var row);
                        result.Add(new QueueTelemetry
                        {
                            // Only a label for the page: unique and stable while the row waits.
                            // Below 2^53, the largest whole number JavaScript keeps exactly.
                            Id = block.Seq % 100_000_000 * 10_000_000 + stored.RowId,
                            DataSourceId = stored.DataSourceId, Timestamp = FromMs(stored.TsMs),
                            MetricsJson = stored.Metrics, QualitiesJson = stored.Qualities,
                            RetryCount = row?.Retries ?? 0, IsSending = row?.InFlight ?? false,
                        });
                    }
                }
                catch (SqliteException)
                {
                    // The page shows what can be read; the sender reports a damaged file.
                }
            }
            return result;
        }
    }

    /// <summary>Deletes every waiting row (factory reset).</summary>
    public void Clear()
    {
        lock (_disk)
        {
            Rescan();
            foreach (var block in _blocks.ToList())
            {
                Forget(block);
                block.TryDelete(force: true);
                block.Dispose();
            }
            lock (_gate)
            {
                _recent.Clear();
                _unwritten = 0;
                _mergeable.Clear();
                _fromDisk.Clear();
                _inFlight.Clear();
            }
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_disk)
        {
            WriteMemory(force: true);
            foreach (var block in _blocks)
            {
                try { block.PersistAck(); }
                catch (SqliteException) { /* Those rows are sent again after the restart. */ }
                block.Dispose();
            }
        }
        SendNotices();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private long MemoryRows()
    {
        lock (_gate) return _unwritten;
    }

    private long UsedBytes() => _blocks.Sum(b => b.SizeBytes);

    private long? DiskFree()
    {
        if (_options.DiskFreeBytes != null) return _options.DiskFreeBytes();
        return MachineInfo.Read(Directory.Exists(_directory) ? _directory : Path.GetDirectoryName(_directory)!).DiskFreeBytes;
    }

    private static TimeSpan BlockAge(BufferBlock block) => (DateTime.UtcNow - block.CreatedUtc).Duration();

    private void MeasureRate(DateTime now)
    {
        lock (_gate)
        {
            var elapsed = (now - _countingSinceUtc).TotalSeconds;
            if (elapsed is > 0 and < 60) return;
            if (elapsed > 0)
            {
                var latest = _countedRows / elapsed;
                _rowsPerSecond = _rowsPerSecond is { } previous ? previous * 0.7 + latest * 0.3 : latest;
            }
            _countedRows = 0;
            _countingSinceUtc = now;
        }
    }

    private void CountLoss(long rows, long fromMs, long toMs, string reason)
    {
        _lostRows += rows;
        _lostFromMs = Math.Min(_lostFromMs, fromMs);
        _lostToMs = Math.Max(_lostToMs, toMs);
        _lostReason = reason;
    }

    private void SendLossNotice(DateTime now)
    {
        if (_lostRows == 0 || (now - _lastLossNoticeUtc).Duration() < LossNoticeInterval) return;
        _lastLossNoticeUtc = now;
        _notices.Enqueue(new BufferNotice("Critical", "BUFFER_DATA_LOSS",
            $"{_lostRows:N0} buffered telemetry reading(s) from {Describe(_lostFromMs, _lostToMs)} were deleted before they reached PULSE Cloud, because {_lostReason}.",
            "The oldest data is deleted first. Raise the buffer size limit or free disk space to survive a longer outage."));
        _lostRows = 0;
        _lostFromMs = long.MaxValue;
        _lostToMs = long.MinValue;
    }

    /// <summary>Tells the operator about something the storage service found.</summary>
    public void Report(BufferNotice notice)
    {
        _notices.Enqueue(notice);
        SendNotices();
    }

    private void SendNotices()
    {
        while (_notices.TryDequeue(out var notice))
        {
            try { _options.Notify(notice); }
            catch (Exception) { /* The log is best effort; it must never stop the buffer. */ }
        }
    }

    private static string Describe(long fromMs, long toMs) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{FromMs(fromMs):yyyy-MM-dd HH:mm} to {FromMs(toMs):yyyy-MM-dd HH:mm} UTC");

    private static long ToMs(DateTime utc) => (DateTime.SpecifyKind(utc, DateTimeKind.Utc).Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;

    private static DateTime FromMs(long ms) => DateTime.UnixEpoch.AddMilliseconds(ms);
}
