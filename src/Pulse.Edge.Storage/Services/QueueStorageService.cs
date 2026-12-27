using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Pulse.Edge.Storage.Buffering;
using Pulse.Edge.Storage.Models;

namespace Pulse.Edge.Storage.Services;

public class QueueStorageService
{
    // The telemetry buffer of the current data directory. Shared by every QueueStorageService in
    // the process, so there is one in-memory list and one writer.
    private static TelemetryBuffer Buffer
    {
        get
        {
            var dataDirectory = QueueDbContext.ResolveDataDirectory();
            var databasePath = Path.Combine(dataDirectory, "edge.db");
            return TelemetryBuffer.ForDirectory(Path.Combine(dataDirectory, "buffer"), () =>
            {
                MachineInfo? lastKnown = null; // one failed disk check must not change the limits
                return new TelemetryBuffer.Options
                {
                    LoadLimits = used =>
                    {
                        var machine = MachineInfo.Read(dataDirectory);
                        if (machine.DiskFreeBytes != null) lastKnown = machine;
                        return LoadBufferLimits(databasePath, lastKnown ?? machine, used);
                    },
                    Notify = notice => WriteBufferNotice(databasePath, notice),
                };
            });
        }
    }

    // Serializes InitializeAsync's schema work (CREATE/ALTER/DROP TABLE, PRAGMA) across
    // concurrent callers within this process. On the real device this runs once at startup
    // with no contention, but the test suite constructs a fresh QueueStorageService and calls
    // InitializeAsync() from nearly every test class's setup — under default-parallel xunit
    // execution, dozens of instances can run this against the SAME shared SQLite file at the
    // same moment. Ordinary row-level lock contention is retried by SQLite's own busy_timeout,
    // but concurrent schema-modifying statements (ALTER TABLE / CREATE TABLE / DROP TABLE)
    // racing each other — or racing a query on another connection — can surface as an
    // unhandled SQLite exception instead of a retried wait. Serializing the whole method
    // in-process removes that surface; it's cheap since InitializeAsync is fast and idempotent.
    private static readonly SemaphoreSlim InitializeLock = new(1, 1);

    // Initializes the SQLite database, creating it and its tables if they do not exist
    public async Task InitializeAsync()
    {
        await InitializeLock.WaitAsync();
        try
        {
            await InitializeCoreAsync();
        }
        finally
        {
            InitializeLock.Release();
        }
    }

    // Password-recovery columns (spec 2026-10-06-edge-password-recovery-design §4). Idempotent:
    // ADD COLUMN throws when the column exists, which we ignore like the other upgrades here.
    // Users from before this upgrade get a random stamp, which signs out their old cookies once.
    public static async Task UpgradeLocalUsersSchemaAsync(QueueDbContext db)
    {
        string[] columns =
        [
            "ALTER TABLE LocalUsers ADD COLUMN SecurityStamp TEXT NOT NULL DEFAULT '';",
            "ALTER TABLE LocalUsers ADD COLUMN RecoveryCodeHash TEXT NOT NULL DEFAULT '';",
            "ALTER TABLE LocalUsers ADD COLUMN RecoveryCodeCreatedAtUtc TEXT;",
        ];
        foreach (var ddl in columns)
        {
            try { await db.Database.ExecuteSqlRawAsync(ddl); }
            catch { /* Column already exists */ }
        }
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE LocalUsers SET SecurityStamp = lower(hex(randomblob(16))) WHERE SecurityStamp = '';");
    }

    private async Task InitializeCoreAsync()
    {
        using var db = new QueueDbContext();
        await db.Database.EnsureCreatedAsync();

        await db.Database.ExecuteSqlRawAsync(@"
            CREATE TABLE IF NOT EXISTS LocalUsers (
                Id TEXT PRIMARY KEY,
                Username TEXT NOT NULL,
                NormalizedUsername TEXT NOT NULL UNIQUE,
                PasswordHash TEXT NOT NULL,
                Role TEXT NOT NULL,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                FailedLoginCount INTEGER NOT NULL DEFAULT 0,
                LockoutEndUtc TEXT,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                LastLoginAtUtc TEXT,
                SecurityStamp TEXT NOT NULL DEFAULT '',
                RecoveryCodeHash TEXT NOT NULL DEFAULT '',
                RecoveryCodeCreatedAtUtc TEXT
            );
            CREATE TABLE IF NOT EXISTS AuditEvents (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TimestampUtc TEXT NOT NULL,
                EventType TEXT NOT NULL,
                ActorUsername TEXT NOT NULL DEFAULT '',
                Target TEXT NOT NULL DEFAULT '',
                RemoteIp TEXT NOT NULL DEFAULT '',
                Succeeded INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS DiagnosticEvents (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TimestampUtc TEXT NOT NULL,
                Level TEXT NOT NULL,
                Category TEXT NOT NULL DEFAULT '',
                EventCode TEXT NOT NULL DEFAULT '',
                Message TEXT NOT NULL,
                Details TEXT NOT NULL DEFAULT '',
                AdapterId TEXT NOT NULL DEFAULT '',
                DataPointId TEXT NOT NULL DEFAULT '',
                CorrelationId TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS IX_DiagnosticEvents_TimestampUtc ON DiagnosticEvents(TimestampUtc DESC);
            CREATE INDEX IF NOT EXISTS IX_DiagnosticEvents_Level ON DiagnosticEvents(Level);
            CREATE TABLE IF NOT EXISTS DiagnosticCaptureConfigs (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                IsEnabled INTEGER NOT NULL DEFAULT 0,
                AdapterId TEXT NOT NULL DEFAULT '',
                StartedAtUtc TEXT,
                ExpiresAtUtc TEXT,
                HasRotated INTEGER NOT NULL DEFAULT 0
            );
            INSERT OR IGNORE INTO DiagnosticCaptureConfigs (Id) VALUES (1);
        ");

        await UpgradeLocalUsersSchemaAsync(db);

        // Create DeviceConfigs table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS DeviceConfigs (
                    Id TEXT PRIMARY KEY,
                    CloudEdgeId TEXT NOT NULL DEFAULT '',
                    ClaimSecret TEXT NOT NULL DEFAULT '',
                    PairingToken TEXT NOT NULL DEFAULT '',
                    PairingShortCode TEXT NOT NULL DEFAULT '',
                    PairingExpiresAt TEXT,
                    PairingBaseUrl TEXT NOT NULL DEFAULT '',
                    SerialNumber TEXT NOT NULL DEFAULT '',
                    OrganizationId TEXT NOT NULL DEFAULT '',
                    OrganizationName TEXT NOT NULL DEFAULT '',
                    SiteId TEXT NOT NULL DEFAULT '',
                    SiteName TEXT NOT NULL DEFAULT '',
                    ApiKey TEXT NOT NULL DEFAULT '',
                    CloudEndpoint TEXT NOT NULL DEFAULT 'http://localhost:3000',
                    Version TEXT NOT NULL DEFAULT '1.0.0',
                    IsSyncEnabled INTEGER NOT NULL DEFAULT 1,
                    CloudStatus TEXT NOT NULL DEFAULT 'PendingApproval',
                    HistoryPausedQuota TEXT NOT NULL DEFAULT '',
                    HistoryPausedSince TEXT
                );
            ");
        }
        catch {}

        // The legacy event queue was removed (replaced by the OEE outbox — see
        // docs/superpowers/specs/2026-07-18-edge-oee-ingestion-design.md §6). The table
        // was provably always empty (no producer ever existed), so dropping it is safe.
        try
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS QueueEvents;");
        }
        catch {}

        // Enable Write-Ahead Logging (WAL) for better concurrent read/write throughput
        try
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        }
        catch {}
        
        // Auto-migrate schema: add IsSyncEnabled column to existing databases if it's missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN IsSyncEnabled INTEGER NOT NULL DEFAULT 1;");
        }
        catch
        {
            // Column already exists, ignore exception
        }

        // Auto-migrate schema: add CloudEdgeId column to existing databases if it's missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN CloudEdgeId TEXT NOT NULL DEFAULT '';");
        }
        catch
        {
            // Column already exists, ignore exception
        }

        // Auto-migrate schema: add CloudEndpoint column to existing databases if it's missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN CloudEndpoint TEXT NOT NULL DEFAULT 'http://localhost:3000';");
        }
        catch
        {
            // Column already exists, ignore exception
        }

        // Auto-migrate schema: add CloudStatus column to existing databases if it's missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN CloudStatus TEXT NOT NULL DEFAULT 'PendingApproval';");
        }
        catch
        {
            // Column already exists, ignore exception
        }

        // Auto-migrate schema: the cloud's history-paused notice (edge contract §5.4)
        foreach (var ddl in new[]
        {
            "ALTER TABLE DeviceConfigs ADD COLUMN HistoryPausedQuota TEXT NOT NULL DEFAULT '';",
            "ALTER TABLE DeviceConfigs ADD COLUMN HistoryPausedSince TEXT;",
        })
        {
            try { await db.Database.ExecuteSqlRawAsync(ddl); }
            catch { /* Column already exists */ }
        }

        // Auto-migrate schema: add SiteName column to existing databases if it's missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN SiteName TEXT NOT NULL DEFAULT '';");
        }
        catch
        {
            // Column already exists, ignore exception
        }

        // Auto-migrate schema: add ClaimSecret column to existing databases if it's missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN ClaimSecret TEXT NOT NULL DEFAULT '';");
        }
        catch
        {
            // Column already exists, ignore exception
        }

        // Auto-migrate schema: add new pairing and organization columns to existing databases if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN PairingToken TEXT NOT NULL DEFAULT '';");
        }
        catch {}

        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN PairingShortCode TEXT NOT NULL DEFAULT '';");
        }
        catch {}

        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN PairingExpiresAt TEXT;");
        }
        catch {}

        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN PairingBaseUrl TEXT NOT NULL DEFAULT '';");
        }
        catch {}

        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN OrganizationId TEXT NOT NULL DEFAULT '';");
        }
        catch {}

        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DeviceConfigs ADD COLUMN OrganizationName TEXT NOT NULL DEFAULT '';");
        }
        catch {}

        // Create DriverAdapters table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS DriverAdapters (
                    Id TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Protocol TEXT NOT NULL,
                    Host TEXT NOT NULL,
                    Port INTEGER NOT NULL,
                    ConfigJson TEXT NOT NULL,
                    IsEnabled INTEGER NOT NULL,
                    Status TEXT NOT NULL
                );
            ");
        }
        catch {}

        // Create DataSources table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS DataSources (
                    Id TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Type TEXT NOT NULL,
                    Description TEXT NOT NULL,
                    IsEnabled INTEGER NOT NULL DEFAULT 1
                );
            ");
        }
        catch {}

        // Add Type and IsEnabled columns to existing DataSources table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataSources ADD COLUMN Type TEXT NOT NULL DEFAULT 'General';");
        }
        catch {}
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataSources ADD COLUMN IsEnabled INTEGER NOT NULL DEFAULT 1;");
        }
        catch {}

        // Create StreamTemplates table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS StreamTemplates (
                    Id TEXT PRIMARY KEY,
                    Description TEXT NOT NULL,
                    ParametersJson TEXT NOT NULL,
                    Icon TEXT NOT NULL DEFAULT 'Database'
                );
            ");
            await SeedDefaultStreamTemplatesAsync(db);
        }
        catch {}

        // Create DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS DataPoints (
                    Id TEXT PRIMARY KEY,
                    AdapterId TEXT NOT NULL,
                    DataSourceId TEXT NOT NULL,
                    Metric TEXT NOT NULL,
                    Address TEXT NOT NULL,
                    DataType TEXT NOT NULL,
                    ScanIntervalMs INTEGER NOT NULL,
                    ScaleFactor REAL NOT NULL,
                    Offset REAL NOT NULL,
                    IsEnabled INTEGER NOT NULL,
                    ByteOrder TEXT NOT NULL DEFAULT 'ABCD',
                    Description TEXT NULL,
                    MqttParseMode TEXT NOT NULL DEFAULT 'Plaintext',
                    MqttJsonPath TEXT NULL,
                    LastValue TEXT NULL,
                    LastError TEXT NULL,
                    LastUpdated TEXT NULL,
                    LastLatencyMs REAL NULL,
                    ConsecutiveFailures INTEGER NOT NULL DEFAULT 0
                );
            ");
        }
        catch {}

        // Add Description column to existing DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN Description TEXT NULL;");
        }
        catch {}

        // Add MqttParseMode column to existing DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN MqttParseMode TEXT NOT NULL DEFAULT 'Plaintext';");
        }
        catch {}

        // Add MqttJsonPath column to existing DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN MqttJsonPath TEXT NULL;");
        }
        catch {}

        // Add ByteOrder column to existing DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN ByteOrder TEXT NOT NULL DEFAULT 'ABCD';");
        }
        catch {}

        // Add diagnostic columns to existing DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN LastValue TEXT NULL;");
        }
        catch {}
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN LastError TEXT NULL;");
        }
        catch {}
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN LastUpdated TEXT NULL;");
        }
        catch {}
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN LastLatencyMs REAL NULL;");
        }
        catch {}
        // Add diagnostic columns to existing DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN ConsecutiveFailures INTEGER NOT NULL DEFAULT 0;");
        }
        catch {}

        // Add MqttDeviceId column to existing DataPoints table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE DataPoints ADD COLUMN MqttDeviceId TEXT NULL;");
        }
        catch {}

        // Create MqttDevices table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS MqttDevices (
                    Id TEXT PRIMARY KEY,
                    AdapterId TEXT NOT NULL,
                    Name TEXT NOT NULL,
                    TopicSubscription TEXT NOT NULL,
                    MqttParseMode TEXT NOT NULL DEFAULT 'JSON',
                    IsEnabled INTEGER NOT NULL DEFAULT 1,
                    LwtTopic TEXT NULL,
                    LwtOnlinePayload TEXT NOT NULL DEFAULT 'Online',
                    LwtOfflinePayload TEXT NOT NULL DEFAULT 'Offline',
                    Status TEXT NOT NULL DEFAULT 'Disconnected',
                    LastError TEXT NULL,
                    LastUpdated TEXT NULL,
                    ConsecutiveFailures INTEGER NOT NULL DEFAULT 0
                );
            ");
        }
        catch {}

        // Create MqttSeenTopics table if missing
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS MqttSeenTopics (
                    Topic TEXT PRIMARY KEY,
                    Payload TEXT NOT NULL,
                    LastSeen TEXT NOT NULL
                );
            ");
        }
        catch {}

        // ── OEE tables (durable — never dropped; see docs/superpowers/specs/2026-07-18-edge-oee-ingestion-design.md) ──
        try
        {
            await db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS OeeChannels (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ExternalId TEXT NOT NULL UNIQUE,
                    Name TEXT NOT NULL,
                    Enabled INTEGER NOT NULL DEFAULT 1,
                    RunDataPointId TEXT NOT NULL,
                    FaultDataPointId TEXT,
                    CodeDataPointId TEXT,
                    GoodDataPointId TEXT,
                    RejectDataPointId TEXT,
                    DebounceSeconds INTEGER NOT NULL DEFAULT 2,
                    NextSeq INTEGER NOT NULL DEFAULT 0,
                    LastState TEXT,
                    LastStateChangedAt TEXT,
                    LastCode TEXT,
                    UpdatedAt TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS OeeOutboxMessages (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ChannelId INTEGER NOT NULL,
                    Seq INTEGER NOT NULL,
                    Type TEXT NOT NULL,
                    Ts TEXT NOT NULL,
                    State TEXT NOT NULL,
                    Code TEXT,
                    GoodCount INTEGER,
                    RejectCount INTEGER,
                    IsSending INTEGER NOT NULL DEFAULT 0,
                    RetryCount INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL,
                    UNIQUE (ChannelId, Seq)
                );
                CREATE INDEX IF NOT EXISTS idx_oee_outbox_pending
                    ON OeeOutboxMessages (IsSending, Id);
            ");
        }
        catch {}

        await EnsureTelemetrySchemaAsync(db);
        await PrepareBufferAsync(Path.Combine(QueueDbContext.ResolveDataDirectory(), "edge.db"), Buffer, TimeSpan.FromMinutes(1));

        // Safety check: reset sending status for any items stuck in-flight due to an abrupt
        // shutdown/crash. This must run at most ONCE per process lifetime, not once per
        // InitializeAsync() call: it unconditionally clears every IsSending flag in both
        // QueueTelemetry and OeeOutboxMessages, which is correct exactly once at real startup
        // (nothing else in the process has touched either queue yet) but is WRONG if it runs
        // again later, since by then it would clobber rows that are legitimately in-flight
        // *right now* as part of an active, successful drain-lock cycle elsewhere in the same
        // process. In production InitializeAsync() is only ever called once anyway (Worker
        // startup, per docs/PULSE_Edge_Production_Readiness_Roadmap.md), so this guard changes
        // nothing there. In the test suite, though, ~150 test classes each construct their own
        // QueueStorageService and call InitializeAsync() from their own setup — without this
        // guard, every one of those re-runs the "abrupt shutdown" recovery logic throughout the
        // run, racing with and silently un-locking sibling tests' active drain-lock rows
        // (GetPendingTelemetryBatchAsync / OeeStorageService.GetPendingBatchAsync mark rows
        // IsSending=true to claim them; this reset would immediately hand them back out again).
        if (Interlocked.Exchange(ref _resetSendingStatusDone, 1) == 0)
        {
            await ResetSendingStatusAsync();
        }
    }

    private static int _resetSendingStatusDone;

    private static async Task SeedDefaultStreamTemplatesAsync(QueueDbContext db)
    {
        try
        {
            var defaultTemplates = new List<StreamTemplate>
            {
                new StreamTemplate
                {
                    Id = "Electrical Meter",
                    Description = "Electrical energy & power measurement stream template",
                    Icon = "Zap",
                    ParametersJson = JsonSerializer.Serialize(new List<string>
                    {
                        "voltage", "current", "power", "energy", "power_factor", "frequency"
                    })
                },
                new StreamTemplate
                {
                    Id = "Flow Meter",
                    Description = "Liquid or gas volumetric flow measurement stream template",
                    Icon = "Wind",
                    ParametersJson = JsonSerializer.Serialize(new List<string>
                    {
                        "flow_rate", "total_flow", "pressure", "temperature"
                    })
                },
                new StreamTemplate
                {
                    Id = "Steam Meter",
                    Description = "Thermal steam flow & energy measurement stream template",
                    Icon = "Thermometer",
                    ParametersJson = JsonSerializer.Serialize(new List<string>
                    {
                        "flow_rate", "total_flow", "pressure", "temperature", "enthalpy"
                    })
                }
            };

            bool addedAny = false;
            foreach (var tmpl in defaultTemplates)
            {
                var existing = await db.StreamTemplates.FirstOrDefaultAsync(x => x.Id == tmpl.Id);
                if (existing == null)
                {
                    db.StreamTemplates.Add(tmpl);
                    addedAny = true;
                }
            }

            if (addedAny)
            {
                await db.SaveChangesAsync();
            }
        }
        catch {}
    }

    private static Task EnsureBufferTablesAsync(QueueDbContext db) => db.Database.ExecuteSqlRawAsync(@"
        CREATE TABLE IF NOT EXISTS BufferSettings (
            Id INTEGER NOT NULL PRIMARY KEY,
            MaxBufferMb INTEGER,
            MinFreeDiskMb INTEGER,
            MemorySeconds INTEGER,
            BackfillRowsPerSecond INTEGER
        );
        CREATE TABLE IF NOT EXISTS RejectedTelemetry (
            Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            DataSourceId TEXT NOT NULL,
            Timestamp TEXT NOT NULL,
            MetricsJson TEXT NOT NULL,
            QualitiesJson TEXT NOT NULL,
            Reason TEXT NOT NULL,
            RejectedAtUtc TEXT NOT NULL
        );");

    // ── Old telemetry queue table ─────────────────────────────────────────────
    // Drop old single-metric schema and create the new merged-metrics schema.
    // Old schema: (Id, DataSourceId, PayloadJson, Timestamp, RetryCount, IsSending)
    // New schema: (Id, DataSourceId, Timestamp, MetricsJson, RetryCount, IsSending)
    //             with UNIQUE (DataSourceId, Timestamp) for upsert merging.
    //
    // This must run this DROP at most ONCE per device, ever — only when the table is
    // still on the OLD schema. InitializeAsync() runs on every process startup (real
    // devices reboot; the test suite calls it from nearly every test class's setup), so an
    // unconditional "DROP TABLE IF EXISTS QueueTelemetry" here would silently destroy the
    // entire durable store-and-forward telemetry buffer on every single restart — the exact
    // data this table exists to protect against a restart losing. Detect the new schema by
    // checking for the MetricsJson column before considering the drop; once a device has
    // migrated, this becomes a permanent no-op, same as the ALTER-TABLE-in-a-try/catch
    // migrations elsewhere in this method.
    //
    // Public and static (rather than a private instance method) so tests can exercise this
    // schema-migration logic directly against an isolated temp-path QueueDbContext, without
    // going through the full InitializeAsync() (which always targets the shared default-path
    // database and process-wide locks/guards) — see QueueStorageServiceTests for the
    // partial-schema (MetricsJson present, QualitiesJson missing) regression coverage.
    public static async Task EnsureTelemetrySchemaAsync(QueueDbContext db)
    {
        var hasMergedMetricsSchema = (await db.Database
            .SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM pragma_table_info('QueueTelemetry') WHERE name = 'MetricsJson'")
            .ToListAsync())
            .FirstOrDefault() > 0;

        if (!hasMergedMetricsSchema)
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS QueueTelemetry;");
        }

        await db.Database.ExecuteSqlRawAsync(@"
            CREATE TABLE IF NOT EXISTS QueueTelemetry (
                Id            INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                DataSourceId  TEXT    NOT NULL,
                Timestamp     TEXT    NOT NULL,
                MetricsJson   TEXT    NOT NULL DEFAULT '{{}}',
                QualitiesJson TEXT    NOT NULL DEFAULT '{{}}',
                RetryCount    INTEGER NOT NULL DEFAULT 0,
                IsSending     INTEGER NOT NULL DEFAULT 0,
                UNIQUE (DataSourceId, Timestamp)
            );
        ");

        // Fast index for the sync read path: WHERE IsSending=0 ORDER BY Timestamp
        await db.Database.ExecuteSqlRawAsync(@"
            CREATE INDEX IF NOT EXISTS idx_queue_pending
                ON QueueTelemetry (IsSending, Timestamp);
        ");

        // Guard against a partial merged schema (MetricsJson present, QualitiesJson not yet
        // added): patch the missing column instead of dropping data. No-ops when present.
        try
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE QueueTelemetry ADD COLUMN QualitiesJson TEXT NOT NULL DEFAULT '{{}}';");
        }
        catch {}
    }

    // ─────────────────────────────────────────────────────────────────────────
    // CACHING UTILITIES
    // ─────────────────────────────────────────────────────────────────────────
    private readonly ConcurrentDictionary<string, bool> _enabledDataSourceCache = new();
    private DateTime _lastCacheRefresh = DateTime.MinValue;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);

    /// <summary>
    /// Checks if a data source is enabled, utilizing a thread-safe in-memory cache refreshed every 10 seconds.
    /// This avoids repetitive SQLite disk read queries during high-frequency telemetry loops.
    /// </summary>
    public async Task<bool> IsDataSourceEnabledAsync(string dataSourceId)
    {
        if (string.IsNullOrEmpty(dataSourceId)) return false;

        if (DateTime.UtcNow - _lastCacheRefresh > TimeSpan.FromSeconds(10))
        {
            await _cacheLock.WaitAsync();
            try
            {
                if (DateTime.UtcNow - _lastCacheRefresh > TimeSpan.FromSeconds(10))
                {
                    using var db = new QueueDbContext();
                    var list = await db.DataSources.Select(x => new { x.Id, x.IsEnabled }).ToListAsync();
                    _enabledDataSourceCache.Clear();
                    foreach (var item in list)
                    {
                        _enabledDataSourceCache[item.Id] = item.IsEnabled;
                    }
                    _lastCacheRefresh = DateTime.UtcNow;
                }
            }
            catch
            {
                // Ignore errors to allow fallback to cache/default
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        return _enabledDataSourceCache.TryGetValue(dataSourceId, out bool enabled) ? enabled : true;
    }

    // Fetches the saved configuration, if any
    public async Task<DeviceConfig?> GetDeviceConfigAsync()
    {
        using var db = new QueueDbContext();
        return await db.DeviceConfigs.FirstOrDefaultAsync();
    }

    /// <summary>
    /// Records the cloud's history-paused state (edge contract §5.4): a quota (<c>iot</c>,
    /// <c>storage</c>, <c>unknown</c>) and its since, or an empty quota to clear it. Touches only
    /// these two columns (EF updates just the modified properties), so it never races the other
    /// config writers. A no-op when no device config exists yet.
    /// </summary>
    public async Task SetHistoryPauseAsync(string quota, DateTime? sinceUtc)
    {
        using var db = new QueueDbContext();
        var existing = await db.DeviceConfigs.FirstOrDefaultAsync();
        if (existing == null) return;
        existing.HistoryPausedQuota = quota;
        existing.HistoryPausedSince = string.IsNullOrEmpty(quota) ? null : sinceUtc;
        await db.SaveChangesAsync();
    }

    // Saves the configuration, replacing any older one
    public async Task SaveDeviceConfigAsync(DeviceConfig config)
    {
        using var db = new QueueDbContext();
        var existing = await db.DeviceConfigs.FirstOrDefaultAsync();
        if (existing != null)
        {
            if (existing.Id != config.Id)
            {
                db.DeviceConfigs.Remove(existing);
                db.DeviceConfigs.Add(config);
            }
            else
            {
                existing.SerialNumber = config.SerialNumber;
                existing.SiteId = config.SiteId;
                existing.SiteName = config.SiteName;
                existing.ApiKey = config.ApiKey;
                existing.Version = config.Version;
                existing.IsSyncEnabled = config.IsSyncEnabled;
                existing.CloudEndpoint = config.CloudEndpoint;
                existing.CloudEdgeId = config.CloudEdgeId;
                existing.ClaimSecret = config.ClaimSecret;
                existing.CloudStatus = config.CloudStatus;
                existing.PairingToken = config.PairingToken;
                existing.PairingShortCode = config.PairingShortCode;
                existing.PairingExpiresAt = config.PairingExpiresAt;
                existing.PairingBaseUrl = config.PairingBaseUrl;
                existing.OrganizationId = config.OrganizationId;
                existing.OrganizationName = config.OrganizationName;
                db.DeviceConfigs.Update(existing);
            }
        }
        else
        {
            db.DeviceConfigs.Add(config);
        }
        await db.SaveChangesAsync();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // STORE AND FORWARD TELEMETRY QUEUE (merged-metrics design)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Adds one reading to the buffer. Readings with the same source and millisecond share a row.
    /// Returns at once: the row waits in memory and is written to disk within a few seconds if the
    /// cloud has not taken it by then.
    /// </summary>
    public Task EnqueueTelemetryAsync(string dataSourceId, DateTime timestamp, string metricName, double? value, string quality)
    {
        Buffer.Enqueue(dataSourceId, timestamp, [new(metricName, (value, quality))]);
        return Task.CompletedTask;
    }

    /// <summary>Adds all readings of one poll tick of a source to the buffer, as one row.</summary>
    public Task EnqueueTelemetryBatchAsync(string dataSourceId, DateTime timestamp, Dictionary<string, (double? Value, string Quality)> metrics)
    {
        if (metrics is { Count: > 0 }) Buffer.Enqueue(dataSourceId, timestamp, metrics);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Takes up to batchSize rows for sending, oldest first. Every row must come back through
    /// CompleteTelemetryBatchAsync or FailTelemetryBatchAsync.
    /// </summary>
    public Task<List<QueueTelemetry>> GetPendingTelemetryBatchAsync(int batchSize = 50) =>
        Task.Run(() => Buffer.Claim(batchSize));

    /// <summary>Takes rows from the last seconds only, from memory.</summary>
    public Task<List<QueueTelemetry>> GetLiveTelemetryBatchAsync(int batchSize) => Task.Run(() => Buffer.ClaimLive(batchSize));

    /// <summary>Takes rows that missed the live lane, oldest first, from disk.</summary>
    public Task<List<QueueTelemetry>> GetBacklogTelemetryBatchAsync(int batchSize) => Task.Run(() => Buffer.ClaimBacklog(batchSize));

    /// <summary>Writes the rows in memory to disk now.</summary>
    public Task FlushTelemetryAsync() => Task.Run(() => Buffer.Flush());

    /// <summary>True while rows that missed the live lane still wait.</summary>
    public Task<bool> HasTelemetryBacklogAsync() => Task.Run(() => Buffer.HasBacklog());

    /// <summary>How fast the backlog may be sent, so catching up does not use the whole line.</summary>
    public int BackfillRowsPerSecond => Buffer.Limits.BackfillRowsPerSecond;

    /// <summary>
    /// The latest cloud answer said it understands late rows. Only known in the process that
    /// uploads; in split dev mode the API never sees it.
    /// </summary>
    public bool CloudTakesLateRows { get; set; }

    /// <summary>Removes rows the cloud took.</summary>
    public Task CompleteTelemetryBatchAsync(IEnumerable<long> ids) => Task.Run(() => Buffer.Complete(ids));

    /// <summary>Puts rows back after a failed upload; they are the first to be tried again.</summary>
    public Task FailTelemetryBatchAsync(IEnumerable<long> ids) => Task.Run(() => Buffer.Fail(ids));

    public Task<BufferStatus> GetBufferStatusAsync() => Task.Run(() => Buffer.Status());

    public Task<long> CountPendingTelemetryAsync() => Task.Run(() => Buffer.PendingRows());

    public Task<List<QueueTelemetry>> GetNewestPendingTelemetryAsync(int limit) => Task.Run(() => Buffer.Newest(limit));

    /// <summary>Factory reset: deletes every waiting row, on disk and in memory.</summary>
    public Task ClearTelemetryAsync() => Task.Run(() => Buffer.Clear());

    // ── Buffer settings ──────────────────────────────────────────────────────

    public async Task<BufferSettings> GetBufferSettingsAsync()
    {
        using var db = new QueueDbContext();
        return await db.BufferSettings.AsNoTracking().FirstOrDefaultAsync() ?? new BufferSettings();
    }

    public async Task SaveBufferSettingsAsync(BufferSettings settings)
    {
        using var db = new QueueDbContext();
        var existing = await db.BufferSettings.FirstOrDefaultAsync();
        if (existing == null) db.BufferSettings.Add(existing = new BufferSettings());
        existing.MaxBufferMb = settings.MaxBufferMb;
        existing.MinFreeDiskMb = settings.MinFreeDiskMb;
        existing.MemorySeconds = settings.MemorySeconds;
        existing.BackfillRowsPerSecond = settings.BackfillRowsPerSecond;
        await db.SaveChangesAsync();
        // The Agent process (split mode) picks the change up by itself within 30 seconds.
        await Task.Run(() => Buffer.ReloadLimits());
    }

    private static BufferLimits LoadBufferLimits(string databasePath, MachineInfo machine, long usedBytes)
    {
        BufferSettings? settings = null;
        try
        {
            using var db = new QueueDbContext(databasePath);
            settings = db.BufferSettings.AsNoTracking().FirstOrDefault();
        }
        catch (SqliteException)
        {
            // First start: the table does not exist yet. Automatic limits until the next reload.
        }
        return BufferProfiles.Resolve(settings ?? new BufferSettings(), machine, usedBytes);
    }

    private static void WriteBufferNotice(string databasePath, BufferNotice notice)
    {
        using var db = new QueueDbContext(databasePath);
        db.DiagnosticEvents.Add(new DiagnosticEvent
        {
            TimestampUtc = DateTime.UtcNow,
            Level = notice.Level,
            Category = typeof(TelemetryBuffer).FullName ?? nameof(TelemetryBuffer),
            EventCode = notice.Code,
            Message = notice.Message,
            Details = notice.Details,
        });
        db.SaveChanges();
    }

    // ── Rows the cloud refused ───────────────────────────────────────────────

    /// <summary>Oldest refused rows are deleted above this count, so a wrong mapping cannot fill the disk.</summary>
    public const int MaxRejectedRows = 10_000;

    /// <summary>
    /// Keeps rows the cloud refused, with its reason, and takes them out of the buffer. They are
    /// stored before they leave the buffer, so a crash in between can only store one twice.
    /// </summary>
    public async Task SetTelemetryAsideAsync(IReadOnlyCollection<(QueueTelemetry Row, string Reason)> refused)
    {
        if (refused.Count == 0) return;
        var now = DateTime.UtcNow;
        using (var db = new QueueDbContext())
        {
            db.RejectedTelemetry.AddRange(refused.Select(r => new RejectedTelemetry
            {
                DataSourceId = r.Row.DataSourceId,
                Timestamp = r.Row.Timestamp,
                MetricsJson = r.Row.MetricsJson,
                QualitiesJson = r.Row.QualitiesJson,
                Reason = r.Reason.Length > 500 ? r.Reason[..500] : r.Reason,
                RejectedAtUtc = now,
            }));
            await db.SaveChangesAsync();
            var deleted = await db.Database.ExecuteSqlAsync(
                $"DELETE FROM RejectedTelemetry WHERE Id <= (SELECT MAX(Id) FROM RejectedTelemetry) - {MaxRejectedRows}");
            if (deleted > 0) ReportRefusedLoss(deleted, now);
        }
        await CompleteTelemetryBatchAsync(refused.Select(r => r.Row.Id));
    }

    /// <summary>
    /// Puts refused rows back in the buffer, for use after the cause was fixed in the cloud. Rows
    /// older than the buffer keeps are left where they are. Each group is in its block file
    /// before it is deleted here, so a crash in between can only send it twice.
    /// </summary>
    public async Task<int> RetryRejectedTelemetryAsync()
    {
        var oldest = DateTime.UtcNow - TelemetryBuffer.MaxAge;
        using var db = new QueueDbContext();
        var rows = await db.RejectedTelemetry.AsNoTracking().Where(x => x.Timestamp > oldest).OrderBy(x => x.Timestamp).ToListAsync();
        foreach (var group in rows.Chunk(1_000))
        {
            var waiting = group.Select(r => new QueueTelemetry { DataSourceId = r.DataSourceId, Timestamp = r.Timestamp, MetricsJson = r.MetricsJson, QualitiesJson = r.QualitiesJson }).ToList();
            await Task.Run(() => Buffer.Import(waiting));
            var ids = group.Select(r => r.Id).ToList();
            await db.RejectedTelemetry.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
        }
        return rows.Count;
    }

    private readonly object _refusedLossLock = new();
    private long _refusedLoss;
    private DateTime _refusedLossReportedUtc;

    private void ReportRefusedLoss(int rows, DateTime now)
    {
        long total;
        lock (_refusedLossLock)
        {
            _refusedLoss += rows;
            if (now - _refusedLossReportedUtc < TimeSpan.FromMinutes(15)) return;
            (total, _refusedLoss, _refusedLossReportedUtc) = (_refusedLoss, 0, now);
        }
        Buffer.Report(new BufferNotice("Critical", "BUFFER_DATA_LOSS",
            $"{total:N0} reading(s) the cloud refused were deleted, because only the newest {MaxRejectedRows:N0} are kept.",
            "Look at the reasons on the Buffer page and correct the cause."));
    }

    // ── Upgrade from the QueueTelemetry table ────────────────────────────────

    /// <summary>
    /// Makes the buffer's tables in edge.db and moves the old queue. A full disk must not stop
    /// the edge from starting: polling and the web page are what the operator needs to fix it. The old
    /// rows stay safe in their table, and the work is tried again in the background until it is done.
    /// Returns the background work, or null when everything was done at once.
    /// </summary>
    public static async Task<Task?> PrepareBufferAsync(string databasePath, TelemetryBuffer buffer, TimeSpan retryEvery, CancellationToken cancellationToken = default)
    {
        var written = new HashSet<long>();
        DateTime? reportedUtc = null;
        if (await TryAsync()) return null;
        return Task.Run(async () =>
        {
            do { await Task.Delay(retryEvery, cancellationToken); }
            while (!await TryAsync());
        }, cancellationToken);

        async Task<bool> TryAsync()
        {
            try
            {
                using var db = new QueueDbContext(databasePath);
                await EnsureBufferTablesAsync(db);
                await MoveOldQueueAsync(db, buffer, written);
                return true;
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or DbUpdateException or IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow - reportedUtc < TimeSpan.FromHours(1)) return false;
                reportedUtc = DateTime.UtcNow;
                buffer.Report(new BufferNotice("Error", "BUFFER_UPGRADE_WAITING",
                    "Readings left by the previous version could not be moved to the new buffer. They are safe and will be moved when the disk can be written.", ex.Message));
                return false;
            }
        }
    }

    /// <summary>
    /// Moves rows an older version left in edge.db into the block files, oldest first. Each group
    /// is on disk in its block before it is deleted here; after a crash in between, that group is
    /// sent twice, which the cloud treats as the same readings. <paramref name="written"/>
    /// remembers a group whose delete failed, so a retry does not write it to the full disk again.
    /// </summary>
    public static async Task<int> MoveOldQueueAsync(QueueDbContext db, TelemetryBuffer buffer, HashSet<long>? written = null)
    {
        written ??= [];
        var moved = 0;
        while (true)
        {
            var rows = await db.QueueTelemetry.AsNoTracking().OrderBy(x => x.Timestamp).ThenBy(x => x.Id).Take(1_000).ToListAsync();
            if (rows.Count == 0) return moved;
            var ids = rows.Select(r => r.Id).ToList();
            buffer.Import(rows.Where(r => !written.Contains(r.Id)).ToList());
            written.UnionWith(ids);
            await db.QueueTelemetry.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
            written.Clear();
            moved += rows.Count;
        }
    }

    // Startup crash sweep: hands OEE messages that were being sent when the process died back to
    // the sender. Not safe while a send is running, so InitializeAsync calls it once per process.
    // Public so a test can simulate a restart. (Telemetry needs no sweep: "being sent" is only
    // kept in memory.) A bulk UPDATE, because a row that disappears meanwhile must not fail the rest.
    public async Task ResetSendingStatusAsync()
    {
        using var db = new QueueDbContext();
        await db.OeeOutboxMessages
            .Where(x => x.IsSending)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsSending, false));
    }
}
