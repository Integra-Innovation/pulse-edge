using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pulse.Edge.Cloud.Services;
using Pulse.Edge.Storage;
using Pulse.Edge.Storage.Models;
using Pulse.Edge.Storage.Services;
using Xunit;

namespace Pulse.Edge.Tests;

// pulse-project#215 — edge contract docs/edge-contract/onboarding.md §5.4: at the IoT allowance or
// storage limit PULSE Cloud still answers POST /edge/telemetry with 202, accepted = 0, and
// quota_exceeded { quota: iot | storage, history: "paused", since }. The batch is delivered (never
// retried, never kept for backfill); the operator sees a stable status; a plain 202 clears it.
public class HistoryPauseParsingTests
{
    private const string BaseUrl = "http://localhost:3000";

    private static List<QueueTelemetry> Batch() => new()
    {
        new QueueTelemetry { Id = 1, DataSourceId = "DS001", Timestamp = DateTime.UtcNow, MetricsJson = "{\"kw\":1}", QualitiesJson = "{\"kw\":\"Good\"}" },
    };

    private static Task<TelemetrySendOutcome> Send(HttpStatusCode status, string body) =>
        new CloudClient(NullLogger<CloudClient>.Instance, new ScriptedHandler(status, body))
            .SendTelemetryBatchWithOutcomeAsync(BaseUrl, "dev", "key", Batch());

    [Fact]
    public void Normal202_HasCounts_AndNoNotice()
    {
        var (res, pause) = CloudClient.ParseTelemetryAccepted("{\"accepted\":2,\"rejected\":0,\"errors\":[]}");
        Assert.Equal(2, res!.Accepted);
        Assert.Null(pause);
    }

    [Theory]
    [InlineData("iot", "iot")]
    [InlineData("storage", "storage")]
    [InlineData("bandwidth", "unknown")] // a reason this edge doesn't know yet is still a pause
    public void Paused202_EachQuotaReason(string wire, string expected)
    {
        var (res, pause) = CloudClient.ParseTelemetryAccepted(
            $"{{\"accepted\":0,\"rejected\":0,\"errors\":[],\"quota_exceeded\":{{\"quota\":\"{wire}\",\"history\":\"paused\",\"since\":\"2026-10-31T04:12:00.000Z\"}}}}");
        Assert.Equal(0, res!.Accepted);
        Assert.Equal(expected, pause!.Quota);
        Assert.Equal(new DateTime(2026, 10, 31, 4, 12, 0, DateTimeKind.Utc), pause.SinceUtc);
        Assert.Equal(DateTimeKind.Utc, pause.SinceUtc!.Value.Kind);
    }

    [Fact]
    public void Since_WithOffset_IsNormalizedToUtc()
    {
        var (_, pause) = CloudClient.ParseTelemetryAccepted(
            "{\"accepted\":0,\"quota_exceeded\":{\"quota\":\"iot\",\"history\":\"paused\",\"since\":\"2026-10-31T11:12:00+07:00\"}}");
        Assert.Equal(new DateTime(2026, 10, 31, 4, 12, 0, DateTimeKind.Utc), pause!.SinceUtc);
    }

    [Fact]
    public void UnknownFields_AreIgnored()
    {
        var (res, pause) = CloudClient.ParseTelemetryAccepted(
            "{\"accepted\":0,\"rejected\":0,\"errors\":[],\"newTopLevel\":{\"x\":1},\"quota_exceeded\":{\"quota\":\"storage\",\"history\":\"paused\",\"since\":\"2026-10-31T04:12:00Z\",\"limitBytes\":123,\"hint\":\"upgrade\"}}");
        Assert.NotNull(res);
        Assert.Equal("storage", pause!.Quota);
    }

    [Theory]
    [InlineData("\"quota_exceeded\":null")]
    [InlineData("\"quota_exceeded\":\"paused\"")]                                        // not an object
    [InlineData("\"quota_exceeded\":[1,2]")]
    [InlineData("\"quota_exceeded\":{\"quota\":\"iot\",\"since\":\"2026-10-31T04:12:00Z\"}\n")] // no history
    [InlineData("\"quota_exceeded\":{\"quota\":\"iot\",\"history\":\"recording\"}")]       // a future non-paused value
    [InlineData("\"quota_exceeded\":{\"quota\":\"iot\",\"history\":true}")]                // wrong type
    public void NotAPausedNotice_GivesNoNotice_AndStillReadsCounts(string fragment)
    {
        var (res, pause) = CloudClient.ParseTelemetryAccepted($"{{\"accepted\":3,\"rejected\":0,{fragment}}}");
        Assert.Equal(3, res!.Accepted);
        Assert.Null(pause);
    }

    [Theory]
    [InlineData("\"since\":\"yesterday\"")]
    [InlineData("\"since\":12345")]
    [InlineData("\"since\":null")]
    [InlineData("\"other\":1")] // since missing
    public void MalformedOrMissingSince_StillPaused_WithUnknownSince(string sinceFragment)
    {
        var (_, pause) = CloudClient.ParseTelemetryAccepted(
            $"{{\"accepted\":0,\"quota_exceeded\":{{\"quota\":\"iot\",\"history\":\"paused\",{sinceFragment}}}}}");
        Assert.Equal("iot", pause!.Quota);
        Assert.Null(pause.SinceUtc);
    }

    [Fact]
    public void MalformedQuota_StillPaused_AsUnknown()
    {
        var (_, pause) = CloudClient.ParseTelemetryAccepted("{\"quota_exceeded\":{\"quota\":7,\"history\":\"paused\"}}");
        Assert.Equal("unknown", pause!.Quota);
    }

    [Fact]
    public void MalformedCounts_StillParseTheNotice()
    {
        var (res, pause) = CloudClient.ParseTelemetryAccepted(
            "{\"accepted\":\"lots\",\"quota_exceeded\":{\"quota\":\"iot\",\"history\":\"paused\",\"since\":\"2026-10-31T04:12:00Z\"}}");
        Assert.Null(res);
        Assert.Equal("iot", pause!.Quota);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"accepted\":")]
    public void UnreadableBody_GivesNothing_WithoutThrowing(string body)
    {
        var (res, pause) = CloudClient.ParseTelemetryAccepted(body);
        Assert.Null(res);
        Assert.Null(pause);
    }

    [Fact]
    public async Task Send_Paused202_IsSuccess_WithTheNotice()
    {
        var outcome = await Send(HttpStatusCode.Accepted,
            "{\"accepted\":0,\"rejected\":0,\"errors\":[],\"quota_exceeded\":{\"quota\":\"iot\",\"history\":\"paused\",\"since\":\"2026-10-31T04:12:00.000Z\"}}");
        Assert.Equal(TelemetrySyncResult.Success, outcome.Result);
        Assert.Equal("iot", outcome.HistoryPause!.Quota);
    }

    [Fact]
    public async Task Send_Normal202_IsSuccess_WithoutNotice()
    {
        var outcome = await Send(HttpStatusCode.Accepted, "{\"accepted\":1,\"rejected\":0,\"errors\":[]}");
        Assert.Equal(TelemetrySyncResult.Success, outcome.Result);
        Assert.Null(outcome.HistoryPause);
    }

    [Fact]
    public async Task Send_Unreadable202_IsStillSuccess_NotARetryLoop()
    {
        // Before #215 a 202 body that failed to deserialize threw, was caught, and came back as
        // TransientError: the batch was re-sent forever although the server had taken it.
        var outcome = await Send(HttpStatusCode.Accepted, "<html>proxy page</html>");
        Assert.Equal(TelemetrySyncResult.Success, outcome.Result);
        Assert.Null(outcome.HistoryPause);
        Assert.Equal(TelemetrySyncResult.Success, await new CloudClient(NullLogger<CloudClient>.Instance,
            new ScriptedHandler(HttpStatusCode.Accepted, "{\"accepted\":\"x\"}")).SendTelemetryBatchAsync(BaseUrl, "dev", "key", Batch()));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, TelemetrySyncResult.TransientError)]
    [InlineData(HttpStatusCode.InternalServerError, TelemetrySyncResult.TransientError)]
    [InlineData(HttpStatusCode.BadRequest, TelemetrySyncResult.ClientError)]
    [InlineData(HttpStatusCode.Unauthorized, TelemetrySyncResult.Unauthorized)]
    public async Task Send_NonAccepted_KeepsItsMeaning_AndNeverCarriesANotice(HttpStatusCode status, TelemetrySyncResult expected)
    {
        // Even if a non-202 body happened to contain the notice, it is not a delivered batch.
        var outcome = await Send(status, "{\"quota_exceeded\":{\"quota\":\"iot\",\"history\":\"paused\"}}");
        Assert.Equal(expected, outcome.Result);
        Assert.Null(outcome.HistoryPause);
    }
}

public class HistoryPauseDecisionTests
{
    private static readonly DateTime Since = new(2026, 10, 31, 4, 12, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstPausedResponse_Sets() =>
        Assert.Equal(SyncService.HistoryPauseChange.Set, SyncService.DecideHistoryPause("", null, new HistoryPauseNotice("iot", Since)));

    [Fact]
    public void RepeatedIdenticalPausedResponse_ChangesNothing() =>
        Assert.Equal(SyncService.HistoryPauseChange.None, SyncService.DecideHistoryPause("iot", Since, new HistoryPauseNotice("iot", Since)));

    [Fact]
    public void RepeatedPausedResponse_WithUnknownSince_ChangesNothing() =>
        Assert.Equal(SyncService.HistoryPauseChange.None, SyncService.DecideHistoryPause("unknown", null, new HistoryPauseNotice("unknown", null)));

    [Fact]
    public void ReasonOrSinceChange_UpdatesTheState()
    {
        Assert.Equal(SyncService.HistoryPauseChange.Set, SyncService.DecideHistoryPause("iot", Since, new HistoryPauseNotice("storage", Since)));
        Assert.Equal(SyncService.HistoryPauseChange.Set, SyncService.DecideHistoryPause("iot", Since, new HistoryPauseNotice("iot", Since.AddDays(1))));
    }

    [Fact]
    public void PlainResponseWhilePaused_Clears() =>
        Assert.Equal(SyncService.HistoryPauseChange.Clear, SyncService.DecideHistoryPause("storage", Since, null));

    [Fact]
    public void PlainResponseWhileRecording_ChangesNothing()
    {
        Assert.Equal(SyncService.HistoryPauseChange.None, SyncService.DecideHistoryPause("", null, null));
        Assert.Equal(SyncService.HistoryPauseChange.None, SyncService.DecideHistoryPause(null, null, null));
    }
}

// Drives the real sync step against the suite's SQLite DB and a scripted cloud. [Collection("EdgeApi")]
// (DisableParallelization) because it claims the global telemetry batch and writes the single
// DeviceConfig row, both shared with other test classes.
[Collection("EdgeApi")]
public class SyncServiceHistoryPauseTests
{
    private const string Paused =
        "{\"accepted\":0,\"rejected\":0,\"errors\":[],\"quota_exceeded\":{\"quota\":\"iot\",\"history\":\"paused\",\"since\":\"2026-10-31T04:12:00.000Z\"}}";
    private const string Normal = "{\"accepted\":2,\"rejected\":0,\"errors\":[]}";
    private static readonly DateTime Since = new(2026, 10, 31, 4, 12, 0, DateTimeKind.Utc);
    private static readonly DateTime T0 = DateTime.UtcNow.AddHours(-1);

    private static async Task<(QueueStorageService Storage, DeviceConfig Config, string Ds)> Arrange()
    {
        var storage = new QueueStorageService();
        await storage.InitializeAsync();
        if (await storage.GetDeviceConfigAsync() == null)
        {
            await storage.SaveDeviceConfigAsync(new DeviceConfig { Id = Guid.NewGuid().ToString(), ApiKey = "test-key", CloudStatus = "Connected" });
        }
        await storage.SetHistoryPauseAsync(string.Empty, null);
        var config = (await storage.GetDeviceConfigAsync())!;
        config.ApiKey = "test-key"; // used only for this scripted request; not saved
        // Recent rows (the queue's age TTL purges old ones on every write). The EdgeApi collection
        // runs alone, so these are the batch the step claims.
        var ds = "hp-ds-" + Guid.NewGuid().ToString("N");
        var t0 = T0;
        await storage.EnqueueTelemetryAsync(ds, t0, "kw", 1.5, "Good");
        await storage.EnqueueTelemetryAsync(ds, t0.AddSeconds(1), "kw", 1.6, "Good");
        return (storage, config, ds);
    }

    private static SyncService Service(QueueStorageService storage, HttpStatusCode status, string body) =>
        new(NullLogger<SyncService>.Instance, storage, new CloudClient(NullLogger<CloudClient>.Instance, new ScriptedHandler(status, body)));

    private static async Task<List<QueueTelemetry>> Rows(string ds)
    {
        var waiting = await new QueueStorageService().GetNewestPendingTelemetryAsync(1_000);
        return waiting.Where(x => x.DataSourceId == ds).ToList();
    }

    private static async Task Cleanup(QueueStorageService storage, string ds)
    {
        await storage.ClearTelemetryAsync();
        await storage.SetHistoryPauseAsync(string.Empty, null);
    }

    [Fact]
    public async Task PausedResponse_DeliversTheBatch_SetsAStableStatus_AndAPlainResponseClearsIt()
    {
        var (storage, config, ds) = await Arrange();
        try
        {
            // 1. Paused 202: the batch is delivered (deleted locally, no retry, no backlog kept).
            var step = await Service(storage, HttpStatusCode.Accepted, Paused).SyncTelemetryOnceAsync(config, "http://localhost:3000");
            Assert.True(step.ProcessedAny);
            Assert.False(step.BackOff);
            Assert.Empty(await Rows(ds));
            var stored = (await storage.GetDeviceConfigAsync())!;
            Assert.Equal("iot", stored.HistoryPausedQuota);
            Assert.Equal(Since, DateTime.SpecifyKind(stored.HistoryPausedSince!.Value, DateTimeKind.Utc));

            // 2. The next batch, still paused: delivered again, state unchanged (no churn).
            await storage.EnqueueTelemetryAsync(ds, T0.AddSeconds(5), "kw", 1.7, "Good");
            step = await Service(storage, HttpStatusCode.Accepted, Paused).SyncTelemetryOnceAsync(config, "http://localhost:3000");
            Assert.False(step.BackOff);
            Assert.Empty(await Rows(ds));
            Assert.Equal("iot", (await storage.GetDeviceConfigAsync())!.HistoryPausedQuota);

            // 3. A failed request (503) is not recovery: the batch stays queued for retry and the
            //    paused status stays.
            await storage.EnqueueTelemetryAsync(ds, T0.AddSeconds(6), "kw", 1.8, "Good");
            step = await Service(storage, HttpStatusCode.ServiceUnavailable, "{}").SyncTelemetryOnceAsync(config, "http://localhost:3000");
            Assert.True(step.BackOff);
            var kept = Assert.Single(await Rows(ds));
            Assert.Equal(1, kept.RetryCount);
            Assert.False(kept.IsSending);
            Assert.Equal("iot", (await storage.GetDeviceConfigAsync())!.HistoryPausedQuota);

            // 4. A network failure is not recovery either.
            step = await new SyncService(NullLogger<SyncService>.Instance, storage,
                    new CloudClient(NullLogger<CloudClient>.Instance, new ThrowingHandler()))
                .SyncTelemetryOnceAsync(config, "http://localhost:3000");
            Assert.True(step.BackOff);
            Assert.Equal(2, Assert.Single(await Rows(ds)).RetryCount);
            Assert.Equal("iot", (await storage.GetDeviceConfigAsync())!.HistoryPausedQuota);

            // 5. A plain 202 (history recording again) delivers the retried batch and clears it.
            step = await Service(storage, HttpStatusCode.Accepted, Normal).SyncTelemetryOnceAsync(config, "http://localhost:3000");
            Assert.False(step.BackOff);
            Assert.Empty(await Rows(ds));
            var cleared = (await storage.GetDeviceConfigAsync())!;
            Assert.Equal(string.Empty, cleared.HistoryPausedQuota);
            Assert.Null(cleared.HistoryPausedSince);
        }
        finally
        {
            await Cleanup(storage, ds);
        }
    }

    [Fact]
    public async Task RefusedRows_AreSetAsideWithTheReason_AndTheRestIsDelivered()
    {
        var (storage, config, ds) = await Arrange();
        try
        {
            const string partly = "{\"accepted\":1,\"rejected\":1,\"errors\":[{\"index\":1,\"reason\":\"unknown data source\"},{\"index\":7,\"reason\":\"out of range\"}]}";
            var step = await Service(storage, HttpStatusCode.Accepted, partly).SyncTelemetryOnceAsync(config, "http://localhost:3000");
            Assert.False(step.BackOff);
            Assert.Empty(await Rows(ds));
            var refused = Assert.Single(await Refused(ds));
            Assert.Equal("unknown data source", refused.Reason);
            Assert.Equal("{\"kw\":1.6}", refused.MetricsJson);

            // A refused request (400) blocks nothing and deletes nothing either.
            await storage.EnqueueTelemetryAsync(ds, T0.AddSeconds(9), "kw", 1.9, "Good");
            step = await Service(storage, HttpStatusCode.BadRequest, "body must be an array").SyncTelemetryOnceAsync(config, "http://localhost:3000");
            Assert.False(step.BackOff);
            Assert.Empty(await Rows(ds));
            Assert.Contains("body must be an array", (await Refused(ds))[1].Reason, StringComparison.Ordinal);
        }
        finally
        {
            using (var db = new QueueDbContext()) await db.RejectedTelemetry.ExecuteDeleteAsync();
            await Cleanup(storage, ds);
        }
    }

    [Fact]
    public async Task Endless_400_answers_keep_the_backlog_instead_of_setting_it_aside()
    {
        var (storage, config, ds) = await Arrange();
        try
        {
            for (var i = 0; i < 300; i++) await storage.EnqueueTelemetryAsync(ds, T0.AddSeconds(10 + i), "kw", i, "Good");
            var service = Service(storage, HttpStatusCode.BadRequest, "<html>proxy</html>");
            for (var i = 0; i < 5; i++) await service.SyncTelemetryOnceAsync(config, "http://localhost:3000");

            Assert.Equal(3, (await Refused(ds)).Count);
            Assert.Equal(299, (await Rows(ds)).Count);
            Assert.True((await service.SyncTelemetryOnceAsync(config, "http://localhost:3000")).BackOff);
        }
        finally
        {
            using (var db = new QueueDbContext()) await db.RejectedTelemetry.ExecuteDeleteAsync();
            await Cleanup(storage, ds);
        }
    }

    private sealed class RefusesBadRows : System.Net.Http.HttpMessageHandler
    {
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            var bad = (await request.Content!.ReadAsStringAsync(ct)).Contains("\"bad\"", StringComparison.Ordinal);
            return new System.Net.Http.HttpResponseMessage(bad ? HttpStatusCode.BadRequest : HttpStatusCode.Accepted) { Content = new System.Net.Http.StringContent(bad ? "bad row" : Normal) };
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(10)]
    public async Task Many_bad_rows_at_the_front_do_not_block_the_good_ones(int badRows)
    {
        var (storage, config, ds) = await Arrange();
        try
        {
            await storage.ClearTelemetryAsync();
            for (var i = 0; i < 300; i++) await storage.EnqueueTelemetryAsync(ds, T0.AddSeconds(i), i < badRows ? "bad" : "kw", i, "Good");
            var service = new SyncService(NullLogger<SyncService>.Instance, storage, new CloudClient(NullLogger<CloudClient>.Instance, new RefusesBadRows()));
            for (var i = 0; i < 3; i++) Assert.False((await service.SyncTelemetryOnceAsync(config, "http://localhost:3000")).BackOff);

            Assert.Empty(await Rows(ds));
            Assert.Equal(badRows, (await Refused(ds)).Count);
        }
        finally
        {
            using (var db = new QueueDbContext()) await db.RejectedTelemetry.ExecuteDeleteAsync();
            await Cleanup(storage, ds);
        }
    }

    [Fact]
    public async Task A_failure_while_settling_leaves_the_rows_ready_to_be_sent_again()
    {
        var (storage, config, ds) = await Arrange();
        using var db = new QueueDbContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE RejectedTelemetry RENAME TO RejectedTelemetryAway");
        try
        {
            const string oneRefused = "{\"accepted\":1,\"rejected\":1,\"errors\":[{\"index\":0,\"reason\":\"no\"}]}";
            await Assert.ThrowsAnyAsync<Exception>(() => Service(storage, HttpStatusCode.Accepted, oneRefused).SyncTelemetryOnceAsync(config, "http://localhost:3000"));
            var rows = await Rows(ds);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.False(r.IsSending));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE RejectedTelemetryAway RENAME TO RejectedTelemetry");
            await Cleanup(storage, ds);
        }
    }

    private static async Task<List<RejectedTelemetry>> Refused(string ds)
    {
        using var db = new QueueDbContext();
        return await db.RejectedTelemetry.AsNoTracking().Where(x => x.DataSourceId == ds).OrderBy(x => x.Id).ToListAsync();
    }

    [Fact]
    public async Task SavingAnOlderConfigCopy_DoesNotBringAClearedPauseBack()
    {
        var (storage, _, ds) = await Arrange();
        try
        {
            await storage.SetHistoryPauseAsync("storage", Since);
            var staleCopy = (await storage.GetDeviceConfigAsync())!; // carries the paused state
            await storage.SetHistoryPauseAsync(string.Empty, null);   // recovery
            await storage.SaveDeviceConfigAsync(staleCopy);           // e.g. the provisioning service saving its copy
            Assert.Equal(string.Empty, (await storage.GetDeviceConfigAsync())!.HistoryPausedQuota);
        }
        finally
        {
            await Cleanup(storage, ds);
        }
    }
}

/// <summary>Simulates a network failure (no HTTP response at all).</summary>
internal sealed class ThrowingHandler : System.Net.Http.HttpMessageHandler
{
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken ct) =>
        throw new System.Net.Http.HttpRequestException("network unreachable");
}

