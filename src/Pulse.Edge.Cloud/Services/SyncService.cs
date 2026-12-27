using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Pulse.Edge.Storage.Models;
using Pulse.Edge.Storage.Services;

namespace Pulse.Edge.Cloud.Services;

public class SyncService
{
    private readonly ILogger<SyncService> _logger;
    private readonly QueueStorageService _storageService;
    private readonly CloudClient _cloudClient;
    private readonly TimeProvider _clock;

    private const int MaxBadRowsInARow = 3;
    private int _badRequestsInARow; // single rows answered with 400 since the last success

    private const int MaxBatchRows = 500;
    private const int MaxRequestBytes = 900_000;
    private const int MinRequestBytes = 10_000;
    private static readonly TimeSpan SlowRequest = TimeSpan.FromSeconds(10); // live rows wait behind it
    private static readonly TimeSpan PausedBacklogInterval = TimeSpan.FromMinutes(1);

    // What the latest 202 said, null until the first one after a start.
    private bool? _cloudTakesLateRows;
    private readonly Dictionary<string, DateTime> _newestSent = []; // per source, unmarked rows only
    private long _nextBacklogAt = long.MinValue;
    private int _requestBytes = MaxRequestBytes; // smaller on a slow line

    public SyncService(
        ILogger<SyncService> logger,
        QueueStorageService storageService,
        CloudClient cloudClient,
        TimeProvider? clock = null)
    {
        _logger = logger;
        _storageService = storageService;
        _cloudClient = cloudClient;
        _clock = clock ?? TimeProvider.System;
    }

    // Runs indefinitely in the background to send buffered records to PULSE Cloud
    public async Task StartSyncLoopAsync(string deviceId, string apiKey, CancellationToken stoppingToken)
    {
        _logger.LogInformation("PULSE Cloud Sync loop started.");

        bool isSyncCurrentlyPaused = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            bool processedAnyData = false;
            var idleTime = TimeSpan.FromSeconds(2);

            try
            {
                // Check if Cloud Sync is enabled in the database configuration
                var config = await _storageService.GetDeviceConfigAsync();
                if (config == null)
                {
                    await Task.Delay(2000, stoppingToken);
                    continue;
                }

                bool syncEnabled = config.IsSyncEnabled;
                string currentApiKey = config.ApiKey;

                if (syncEnabled)
                {
                    if (isSyncCurrentlyPaused)
                    {
                        _logger.LogInformation("[Sync] Cloud sync has been resumed. Draining queues...");
                        isSyncCurrentlyPaused = false;
                    }

                    string currentBaseUrl = config?.CloudEndpoint ?? "http://localhost:3000";

                    if (!string.IsNullOrEmpty(currentApiKey))
                    {
                        var step = await SyncTelemetryOnceAsync(config!, currentBaseUrl);
                        processedAnyData = step.ProcessedAny;
                        if (step.NextBacklogIn is { } next && next < idleTime) idleTime = next;
                        if (step.BackOff)
                        {
                            // Back off slightly on failure
                            await Task.Delay(3000, stoppingToken);
                        }
                    }
                }
                else
                {
                    if (!isSyncCurrentlyPaused)
                    {
                        _logger.LogWarning("[Sync] Cloud sync has been paused by the user. Telemetry is kept in the local buffer.");
                        isSyncCurrentlyPaused = true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in Sync Service worker loop.");
            }

            // If no data was present in the queues, sleep before looking again: 2 seconds,
            // or less when the backlog lane may go on sooner
            if (!processedAnyData)
            {
                await Task.Delay(idleTime, stoppingToken);
            }
        }
    }

    /// <summary>What one telemetry step did: whether a batch was sent, whether to back off, and when the backlog lane may send again.</summary>
    public readonly record struct TelemetryStep(bool ProcessedAny, bool BackOff, TimeSpan? NextBacklogIn = null);

    /// <summary>How the stored history-paused state must change after a delivered (202) batch.</summary>
    public enum HistoryPauseChange { None, Set, Clear }

    /// <summary>
    /// Edge contract §5.4. A 202 with the paused notice sets the state; a later 202 without it
    /// clears it. Identical repeated notices change nothing, so the operator sees one stable
    /// status rather than a stream of updates. Only delivered batches reach here: a failed
    /// request never announces recovery.
    /// </summary>
    public static HistoryPauseChange DecideHistoryPause(string? storedQuota, DateTime? storedSinceUtc, HistoryPauseNotice? notice)
    {
        bool storedPaused = !string.IsNullOrEmpty(storedQuota);
        if (notice == null) return storedPaused ? HistoryPauseChange.Clear : HistoryPauseChange.None;
        if (storedPaused && storedQuota == notice.Quota && storedSinceUtc == notice.SinceUtc) return HistoryPauseChange.None;
        return HistoryPauseChange.Set;
    }

    /// <summary>
    /// One upload round. Two lanes, so an operator sees current readings right after an outage
    /// instead of hours later:
    ///
    ///   1. live: rows from the last seconds, straight from memory, as fast as they come;
    ///   2. backlog: older rows from the block files, oldest first, at a limited speed.
    ///
    /// A backlog row older than one already sent for the same source is marked <c>historical</c>,
    /// so the cloud stores it but does not judge alarms by it. A cloud that does not say it
    /// understands the mark gets everything in one line, oldest first, unmarked.
    /// </summary>
    public async Task<TelemetryStep> SyncTelemetryOnceAsync(DeviceConfig config, string baseUrl)
    {
        if (_cloudTakesLateRows == false)
        {
            var oldestFirst = await _storageService.GetPendingTelemetryBatchAsync(MaxBatchRows);
            return oldestFirst.Count == 0 ? default : await SendAsync(config, baseUrl, oldestFirst, backlog: false);
        }

        // Right after a start it is not known which cloud this is. An older one would count a live
        // reading before the backlog and lose a counter reset, so the backlog asks first.
        if (_cloudTakesLateRows == null && await _storageService.HasTelemetryBacklogAsync())
        {
            var asked = await SendBacklogAsync(config, baseUrl, default);
            // Refused with 400 says nothing about the cloud, and more bad rows may follow. Live rows
            // must not wait behind them, so the next live answer tells instead.
            if (_cloudTakesLateRows == null && _badRequestsInARow > 0) _cloudTakesLateRows = true;
            return asked;
        }

        var live = await _storageService.GetLiveTelemetryBatchAsync(MaxBatchRows);
        var liveStep = default(TelemetryStep);
        if (live.Count > 0)
        {
            liveStep = await SendAsync(config, baseUrl, live, backlog: false);
            // Not delivered, or the answer just told us to go oldest-first: the next round decides.
            if (liveStep.BackOff || _cloudTakesLateRows != true || string.IsNullOrEmpty(config.ApiKey)) return liveStep;
        }

        return await SendBacklogAsync(config, baseUrl, liveStep);
    }

    /// <summary>The next backlog rows, when their turn has come. Returns <paramref name="liveStep"/> when there is nothing to send.</summary>
    private async Task<TelemetryStep> SendBacklogAsync(DeviceConfig config, string baseUrl, TelemetryStep liveStep)
    {
        var now = _clock.GetTimestamp();
        if (now < _nextBacklogAt) return liveStep with { NextBacklogIn = _clock.GetElapsedTime(now, _nextBacklogAt) };

        // While history is paused the cloud would drop the backlog, so it stays on disk and one row
        // a minute asks whether recording is back (live rows ask too, when there are any).
        var paused = !string.IsNullOrEmpty(config.HistoryPausedQuota);
        var rowsPerSecond = _storageService.BackfillRowsPerSecond;
        var backlog = await _storageService.GetBacklogTelemetryBatchAsync(paused ? 1 : Math.Min(MaxBatchRows, rowsPerSecond));
        if (backlog.Count == 0) return liveStep;

        var step = await SendAsync(config, baseUrl, backlog, backlog: true);
        // The minute is for an answer that said "paused", not for a failure: after a start, live
        // rows wait for the first answer.
        var wait = string.IsNullOrEmpty(config.HistoryPausedQuota) || step.BackOff ? TimeSpan.FromSeconds((double)backlog.Count / rowsPerSecond) : PausedBacklogInterval;
        _nextBacklogAt = now + (long)(wait.TotalSeconds * _clock.TimestampFrequency);
        return step;
    }

    /// <summary>
    /// Sends claimed rows and settles every one of them: delivered, set aside, or back for a retry.
    /// A request the server refuses as a whole (400, 413) is cut in half and tried again, so one
    /// bad row is set aside alone instead of taking its neighbours with it.
    /// </summary>
    private async Task<TelemetryStep> SendAsync(DeviceConfig config, string baseUrl, List<QueueTelemetry> rows, bool backlog)
    {
        try
        {
            return await SendPartsAsync(config, baseUrl, rows, backlog);
        }
        catch
        {
            // For example edge.db was busy. Without this the rows would count as "being sent" until
            // a restart. Rows settled before the failure are gone from the buffer and ignored here.
            await _storageService.FailTelemetryBatchAsync(rows.Select(r => r.Id));
            throw;
        }
    }

    private async Task<TelemetryStep> SendPartsAsync(DeviceConfig config, string baseUrl, List<QueueTelemetry> rows, bool backlog)
    {
        var parts = new Stack<List<QueueTelemetry>>(SplitBySize(rows).Reverse());
        var roundStarted = _clock.GetTimestamp();
        while (parts.TryPop(out var part))
        {
            // On a slow line the rest of the backlog lets the live rows go first.
            if (backlog && _clock.GetElapsedTime(roundStarted) > SlowRequest)
            {
                await PutBackAsync(part, parts);
                return new TelemetryStep(true, false);
            }
            var lateIds = LateIds(part, backlog);
            var backlogWaiting = await BacklogWaitsBehindAsync(backlog);
            var started = _clock.GetTimestamp();
            var outcome = await _cloudClient.SendTelemetryBatchWithOutcomeAsync(baseUrl, config.Id, config.ApiKey, part, lateIds, backlogWaiting);
            FitRequestToLine(part.Sum(SizeOf), outcome.Result, _clock.GetElapsedTime(started));

            switch (outcome.Result)
            {
                case TelemetrySyncResult.Success:
                    _badRequestsInARow = 0;
                    if (!await SettleDeliveredAsync(config, part, outcome, backlog, lateIds))
                    {
                        await PutBackAsync(part, parts);
                        return new TelemetryStep(true, false);
                    }
                    break;

                case TelemetrySyncResult.ClientError when _badRequestsInARow >= MaxBadRowsInARow:
                    // Single rows were refused one after another. Either they are all bad, or a proxy
                    // or a wrong address answers 400 to anything. The newest row tells which.
                    var waiting = part.Concat(parts.SelectMany(p => p)).ToList();
                    if (waiting.Count > 1)
                    {
                        List<QueueTelemetry> newest = [waiting[^1]];
                        var probeLateIds = LateIds(newest, backlog);
                        var probe = await _cloudClient.SendTelemetryBatchWithOutcomeAsync(baseUrl, config.Id, config.ApiKey, newest, probeLateIds, backlogWaiting);
                        if (probe.Result == TelemetrySyncResult.Success)
                        {
                            _badRequestsInARow = 0;
                            if (!await SettleDeliveredAsync(config, newest, probe, backlog, probeLateIds))
                            {
                                await PutBackAsync(part, parts);
                                return new TelemetryStep(true, false);
                            }
                            parts.Clear();
                            parts.Push(waiting[..^1]);
                            break;
                        }
                    }
                    await PutBackAsync(part, parts);
                    if (_badRequestsInARow++ == MaxBadRowsInARow)
                    {
                        _logger.LogError("[Sync] The cloud address answers every telemetry upload with 400. Readings are kept in the buffer and tried again. Check the cloud address and any proxy in between. Last answer: {Error}", outcome.Error);
                    }
                    return new TelemetryStep(true, true);

                case TelemetrySyncResult.ClientError or TelemetrySyncResult.TooLarge when part.Count > 1:
                    parts.Push(part[(part.Count / 2)..]);
                    parts.Push(part[..(part.Count / 2)]);
                    break;

                case TelemetrySyncResult.ClientError or TelemetrySyncResult.TooLarge:
                    // The same request would fail again and block everything behind it. Set the row
                    // aside instead of deleting it.
                    if (outcome.Result == TelemetrySyncResult.ClientError) _badRequestsInARow++;
                    var reason = string.IsNullOrWhiteSpace(outcome.Error) ? "The cloud refused the request (400)." : $"The cloud refused the request: {outcome.Error}";
                    await _storageService.SetTelemetryAsideAsync([(part[0], reason)]);
                    _logger.LogError("[Sync] The cloud refused a telemetry record of {DataSource}. It was set aside so it does not block the buffer.", part[0].DataSourceId);
                    break;

                case TelemetrySyncResult.Unauthorized:
                    await PutBackAsync(part, parts);
                    _logger.LogError("[Sync] Telemetry upload failed with Unauthorized (401). API Key has been revoked. Stopping sync loop.");

                    // Clear API key and mark status as Revoked
                    config.ApiKey = "";
                    config.SiteId = "";
                    config.SiteName = "";
                    config.CloudStatus = "Revoked";
                    await _storageService.SaveDeviceConfigAsync(config);
                    return new TelemetryStep(true, false);

                default: // TransientError, TimedOut
                    await PutBackAsync(part, parts);
                    _logger.LogWarning("[Sync] Telemetry upload failed with TransientError. Re-queued items for retry.");
                    return new TelemetryStep(true, true);
            }
        }
        return new TelemetryStep(true, false);
    }

    /// <summary>
    /// Settles rows a 202 answered: refused ones are set aside with the reason, the rest leaves the
    /// buffer. Returns false when the rows are backlog and history is paused: the cloud kept nothing
    /// of them, so they must go back. Live rows are different: their latest value was used, and
    /// there is no second chance to be current.
    /// </summary>
    private async Task<bool> SettleDeliveredAsync(DeviceConfig config, List<QueueTelemetry> part, TelemetrySendOutcome outcome, bool backlog, HashSet<long>? lateIds)
    {
        _cloudTakesLateRows = outcome.TakesLateRows;
        _storageService.CloudTakesLateRows = outcome.TakesLateRows;
        await ApplyHistoryPauseAsync(config, outcome.HistoryPause);
        if (backlog && outcome.HistoryPause != null) return false;

        var refused = (outcome.RefusedRows ?? [])
            .Where(e => e.Index >= 0 && e.Index < part.Count)
            .DistinctBy(e => e.Index)
            .Select(e => (part[e.Index], e.Reason ?? string.Empty))
            .ToList();
        await _storageService.SetTelemetryAsideAsync(refused);
        await _storageService.CompleteTelemetryBatchAsync(part.Select(r => r.Id));
        // Only rows the cloud took as current: a late row says nothing about what is current.
        foreach (var row in part.Where(r => lateIds?.Contains(r.Id) != true))
        {
            if (!_newestSent.TryGetValue(row.DataSourceId, out var newest) || row.Timestamp > newest) _newestSent[row.DataSourceId] = row.Timestamp;
        }
        _logger.LogInformation("[Sync] Sent {Count} telemetry records ({Late} late); {Refused} refused by the cloud and set aside.", part.Count - refused.Count, lateIds?.Count ?? 0, refused.Count);
        return true;
    }

    /// <summary>Returns the failed part and everything not tried yet to the buffer.</summary>
    private Task PutBackAsync(List<QueueTelemetry> part, Stack<List<QueueTelemetry>> rest) =>
        _storageService.FailTelemetryBatchAsync(part.Concat(rest.SelectMany(p => p)).Select(r => r.Id));

    /// <summary>
    /// The cloud finds a counter reset by comparing neighbours, so it must not use a live reading
    /// before the older ones arrived. Asked for every live request, because the backlog can end at any time.
    /// </summary>
    private async Task<bool> BacklogWaitsBehindAsync(bool backlog) =>
        !backlog && _cloudTakesLateRows != false && await _storageService.HasTelemetryBacklogAsync();

    private HashSet<long>? LateIds(List<QueueTelemetry> rows, bool backlog) => backlog ? rows.Where(IsLate).Select(r => r.Id).ToHashSet() : null;

    /// <summary>
    /// A newer row of this source went out before this one. Unknown (the edge restarted with a
    /// backlog) counts as late: a missed alarm check on an old reading is harmless, while an old
    /// reading taken as current could clear a real alarm.
    /// </summary>
    private bool IsLate(QueueTelemetry row) =>
        // A source that was refused for days and is sent again has nothing newer, but is not current.
        _clock.GetUtcNow().UtcDateTime - row.Timestamp > TimeSpan.FromDays(1) ||
        !_newestSent.TryGetValue(row.DataSourceId, out var newest) || row.Timestamp < newest;

    /// <summary>
    /// Requests that take long are halved: live rows wait behind them, and one that hits the HTTP
    /// timeout would fail at the same size forever. A full request that was fast doubles it again.
    /// </summary>
    private void FitRequestToLine(int size, TelemetrySyncResult result, TimeSpan took)
    {
        if (result == TelemetrySyncResult.TimedOut || (result == TelemetrySyncResult.Success && took > SlowRequest))
        {
            // A small request is slow for another reason than its size.
            if (size >= MinRequestBytes) _requestBytes = Math.Max(MinRequestBytes, Math.Min(_requestBytes, size) / 2);
        }
        else if (result == TelemetrySyncResult.Success && took < SlowRequest / 4 && size > _requestBytes / 2)
            _requestBytes = Math.Min(MaxRequestBytes, _requestBytes * 2);
    }

    // 100: the field names, the timestamp and the mark around the row's own text.
    private static int SizeOf(QueueTelemetry row) => row.MetricsJson.Length + row.QualitiesJson.Length + row.DataSourceId.Length + 100;

    /// <summary>Keeps each request under the server's 1 MB body limit, and shorter on a slow line.</summary>
    private IEnumerable<List<QueueTelemetry>> SplitBySize(List<QueueTelemetry> rows)
    {
        var part = new List<QueueTelemetry>();
        var size = 0;
        foreach (var row in rows)
        {
            var rowSize = SizeOf(row);
            if (part.Count > 0 && size + rowSize > _requestBytes)
            {
                yield return part;
                part = [];
                size = 0;
            }
            part.Add(row);
            size += rowSize;
        }
        if (part.Count > 0) yield return part;
    }

    private async Task ApplyHistoryPauseAsync(DeviceConfig config, HistoryPauseNotice? notice)
    {
        switch (DecideHistoryPause(config.HistoryPausedQuota, config.HistoryPausedSince, notice))
        {
            case HistoryPauseChange.Set:
                await _storageService.SetHistoryPauseAsync(notice!.Quota, notice.SinceUtc);
                config.HistoryPausedQuota = notice.Quota;
                config.HistoryPausedSince = notice.SinceUtc;
                _logger.LogWarning(
                    "[Sync] PULSE Cloud paused history recording (quota: {Quota}, since: {Since}). Telemetry is still delivered, so live readings and alarms keep working, but history sent during the pause is not stored and will not be backfilled.",
                    notice.Quota, notice.SinceUtc?.ToString("o", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown");
                break;
            case HistoryPauseChange.Clear:
                await _storageService.SetHistoryPauseAsync(string.Empty, null);
                config.HistoryPausedQuota = string.Empty;
                config.HistoryPausedSince = null;
                _logger.LogInformation("[Sync] PULSE Cloud is recording history again.");
                break;
        }
    }
}
