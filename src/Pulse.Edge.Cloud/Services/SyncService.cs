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

    private const int MaxBadRowsInARow = 3;
    private int _badRequestsInARow; // single rows answered with 400 since the last success

    public SyncService(
        ILogger<SyncService> logger,
        QueueStorageService storageService,
        CloudClient cloudClient)
    {
        _logger = logger;
        _storageService = storageService;
        _cloudClient = cloudClient;
    }

    // Runs indefinitely in the background to send buffered records to PULSE Cloud
    public async Task StartSyncLoopAsync(string deviceId, string apiKey, CancellationToken stoppingToken)
    {
        _logger.LogInformation("PULSE Cloud Sync loop started.");

        bool isSyncCurrentlyPaused = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            bool processedAnyData = false;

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

            // If no data was present in the queues, sleep for 2 seconds before looking again
            if (!processedAnyData)
            {
                await Task.Delay(2000, stoppingToken);
            }
        }
    }

    /// <summary>What one telemetry step did: whether a batch was sent, and whether to back off.</summary>
    public readonly record struct TelemetryStep(bool ProcessedAny, bool BackOff);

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
    /// Takes one pending telemetry batch from the buffer, oldest first, and sends it.
    /// </summary>
    public async Task<TelemetryStep> SyncTelemetryOnceAsync(DeviceConfig config, string baseUrl)
    {
        var batch = await _storageService.GetPendingTelemetryBatchAsync(batchSize: 100);
        return batch.Count == 0 ? default : await SendAsync(config, baseUrl, batch);
    }

    private async Task<TelemetryStep> SendAsync(DeviceConfig config, string baseUrl, List<QueueTelemetry> rows)
    {
        try
        {
            return await SendPartsAsync(config, baseUrl, rows);
        }
        catch
        {
            // For example edge.db was busy. Without this the rows would count as "being sent" until
            // a restart. Rows settled before the failure are gone from the buffer and ignored here.
            await _storageService.FailTelemetryBatchAsync(rows.Select(r => r.Id));
            throw;
        }
    }

    /// <summary>
    /// Sends claimed rows and settles every one of them: delivered, set aside, or back for a retry.
    /// A 202 delivers them, except the ones it names as refused. This holds even when the cloud
    /// paused history (accepted = 0 is expected then; a retry would be dropped the same way).
    /// A request the server refuses as a whole (400, 413) is cut in half and tried again, so one
    /// bad row is set aside alone instead of taking its neighbours with it.
    /// </summary>
    private async Task<TelemetryStep> SendPartsAsync(DeviceConfig config, string baseUrl, List<QueueTelemetry> rows)
    {
        var parts = new Stack<List<QueueTelemetry>>([rows]);
        while (parts.TryPop(out var part))
        {
            var outcome = await _cloudClient.SendTelemetryBatchWithOutcomeAsync(baseUrl, config.Id, config.ApiKey, part);

            switch (outcome.Result)
            {
                case TelemetrySyncResult.Success:
                    _badRequestsInARow = 0;
                    await SettleDeliveredAsync(config, part, outcome);
                    break;

                case TelemetrySyncResult.ClientError when _badRequestsInARow >= MaxBadRowsInARow:
                    // Single rows were refused one after another. Either they are all bad, or a proxy
                    // or a wrong address answers 400 to anything. The newest row tells which.
                    var waiting = part.Concat(parts.SelectMany(p => p)).ToList();
                    if (waiting.Count > 1)
                    {
                        List<QueueTelemetry> newest = [waiting[^1]];
                        var probe = await _cloudClient.SendTelemetryBatchWithOutcomeAsync(baseUrl, config.Id, config.ApiKey, newest);
                        if (probe.Result == TelemetrySyncResult.Success)
                        {
                            _badRequestsInARow = 0;
                            await SettleDeliveredAsync(config, newest, probe);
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

                default: // TransientError
                    await PutBackAsync(part, parts);
                    _logger.LogWarning("[Sync] Telemetry upload failed with TransientError. Re-queued items for retry.");
                    return new TelemetryStep(true, true);
            }
        }
        return new TelemetryStep(true, false);
    }

    /// <summary>Settles rows a 202 answered: refused ones are set aside with the reason, the rest leaves the buffer.</summary>
    private async Task SettleDeliveredAsync(DeviceConfig config, List<QueueTelemetry> part, TelemetrySendOutcome outcome)
    {
        await ApplyHistoryPauseAsync(config, outcome.HistoryPause);
        var refused = (outcome.RefusedRows ?? [])
            .Where(e => e.Index >= 0 && e.Index < part.Count)
            .DistinctBy(e => e.Index)
            .Select(e => (part[e.Index], e.Reason ?? string.Empty))
            .ToList();
        await _storageService.SetTelemetryAsideAsync(refused);
        await _storageService.CompleteTelemetryBatchAsync(part.Select(r => r.Id));
        _logger.LogInformation("[Sync] Sent {Count} telemetry records; {Refused} refused by the cloud and set aside.", part.Count - refused.Count, refused.Count);
    }

    /// <summary>Returns the failed part and everything not tried yet to the buffer.</summary>
    private Task PutBackAsync(List<QueueTelemetry> part, Stack<List<QueueTelemetry>> rest) =>
        _storageService.FailTelemetryBatchAsync(part.Concat(rest.SelectMany(p => p)).Select(r => r.Id));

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
