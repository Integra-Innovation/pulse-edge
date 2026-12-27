using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Pulse.Edge.Cloud.Services;
using Pulse.Edge.Storage;
using Pulse.Edge.Storage.Models;
using Pulse.Edge.Storage.Services;

namespace Pulse.Edge.Tests;

/// <summary>
/// The two upload lanes against a scripted cloud. Backlog rows are put straight into the block
/// files, as if they had waited there since an outage. In the EdgeApi collection because it uses
/// the shared buffer and device configuration.
/// </summary>
[Collection("EdgeApi")]
public sealed class SyncServiceLaneTests : IAsyncLifetime
{
    private const string Url = "http://localhost:3000";
    private const string Late = """{"accepted":1,"rejected":0,"errors":[],"supports":["historical","backlog-header"]}""";
    private const string HeaderlessCloud = """{"accepted":1,"rejected":0,"errors":[],"supports":["historical"]}""";
    private const string OldCloud = """{"accepted":1,"rejected":0,"errors":[]}""";
    private const string LatePaused = """{"accepted":0,"rejected":0,"errors":[],"supports":["historical","backlog-header"],"quota_exceeded":{"quota":"iot","history":"paused","since":"2026-12-01T00:00:00.000Z"}}""";

    private sealed record Sent(string Source, DateTime Ts, bool Historical);

    private sealed class Cloud : HttpMessageHandler
    {
        public readonly List<List<Sent>> Requests = [];
        public readonly List<bool> BacklogWaiting = [];
        public readonly List<int> Bytes = [];
        public Action<int> OnRequest = _ => { };
        public Func<List<Sent>, (HttpStatusCode, string)> Answer = _ => (HttpStatusCode.Accepted, Late);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var body = JsonDocument.Parse(json);
            var rows = body.RootElement.EnumerateArray().Select(f => new Sent(
                f.GetProperty("dataSource").GetString()!,
                f.GetProperty("ts").GetDateTime(),
                f.TryGetProperty("historical", out var h) && h.GetBoolean())).ToList();
            Requests.Add(rows);
            BacklogWaiting.Add(request.Headers.Contains("X-Pulse-Backlog"));
            Bytes.Add(json.Length);
            OnRequest(json.Length);
            var (status, text) = Answer(rows);
            return new HttpResponseMessage(status) { Content = new StringContent(text) };
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private readonly QueueStorageService _storage = new();
    private readonly Cloud _cloud = new();
    private readonly Clock _clock = new();
    private readonly DateTime _now = DateTime.UtcNow;
    private DeviceConfig _config = null!;
    private SyncService _sync = null!;

    public async Task InitializeAsync()
    {
        await _storage.InitializeAsync();
        if (await _storage.GetDeviceConfigAsync() == null)
            await _storage.SaveDeviceConfigAsync(new DeviceConfig { Id = Guid.NewGuid().ToString(), ApiKey = "test-key", CloudStatus = "Connected" });
        await ResetAsync();
        await _storage.SaveBufferSettingsAsync(new BufferSettings { BackfillRowsPerSecond = 100 });
        _config = (await _storage.GetDeviceConfigAsync())!;
        _config.ApiKey = "test-key";
        _sync = Restarted();
        // The usual case: the edge has talked to this cloud before the outage.
        await LiveAsync("HELLO");
        await StepAsync();
        _cloud.Requests.Clear();
        _cloud.BacklogWaiting.Clear();
        _cloud.Bytes.Clear();
    }

    public async Task DisposeAsync()
    {
        await ResetAsync();
        await _storage.SaveBufferSettingsAsync(new BufferSettings());
    }

    private async Task ResetAsync()
    {
        await _storage.ClearTelemetryAsync();
        await _storage.SetHistoryPauseAsync(string.Empty, null);
        using var db = new QueueDbContext();
        await db.RejectedTelemetry.ExecuteDeleteAsync();
    }

    private SyncService Restarted() => new(NullLogger<SyncService>.Instance, _storage,
        new CloudClient(NullLogger<CloudClient>.Instance, _cloud), _clock);

    private Task<SyncService.TelemetryStep> StepAsync() => _sync.SyncTelemetryOnceAsync(_config, Url);

    private Task LiveAsync(string source = "DS1", int secondsAgo = 0) =>
        _storage.EnqueueTelemetryAsync(source, _now.AddSeconds(-secondsAgo), "kw", 1, "Good");

    /// <summary>Rows one second apart, ending an hour ago.</summary>
    private async Task BacklogAsync(int count, string source = "DS1", string metrics = "{\"kw\":1}")
    {
        using var db = new QueueDbContext();
        db.RejectedTelemetry.AddRange(Enumerable.Range(0, count).Select(i => new RejectedTelemetry
        {
            DataSourceId = source, Timestamp = _now.AddHours(-1).AddSeconds(i - count), MetricsJson = metrics, QualitiesJson = "{\"kw\":\"Good\"}", RejectedAtUtc = _now,
        }));
        await db.SaveChangesAsync();
        Assert.Equal(count, await _storage.RetryRejectedTelemetryAsync());
    }

    private static async Task<List<RejectedTelemetry>> RefusedAsync()
    {
        using var db = new QueueDbContext();
        return await db.RejectedTelemetry.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Live_rows_go_first_unmarked_then_the_backlog_oldest_first_and_marked()
    {
        await BacklogAsync(5);
        await LiveAsync();
        await StepAsync();

        Assert.Equal(2, _cloud.Requests.Count);
        Assert.False(Assert.Single(_cloud.Requests[0]).Historical);
        Assert.Equal(5, _cloud.Requests[1].Count);
        Assert.All(_cloud.Requests[1], r => Assert.True(r.Historical));
        Assert.Equal(_cloud.Requests[1].Select(r => r.Ts).Order(), _cloud.Requests[1].Select(r => r.Ts));
        Assert.Equal(0, await _storage.CountPendingTelemetryAsync());
    }

    [Fact]
    public async Task Live_requests_say_that_a_backlog_waits_until_it_is_gone()
    {
        await BacklogAsync(150);
        for (var i = 0; i < 3; i++)
        {
            await LiveAsync(secondsAgo: 3 - i);
            await StepAsync();
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        // live, backlog 100, live, backlog 50, live: only a live request with a backlog behind it says so.
        Assert.Equal([1, 100, 1, 50, 1], _cloud.Requests.Select(r => r.Count));
        Assert.Equal([true, false, true, false, false], _cloud.BacklogWaiting);
    }

    [Fact]
    public async Task Live_rows_that_are_also_on_disk_are_not_a_backlog()
    {
        await LiveAsync();
        await _storage.FlushTelemetryAsync();
        await StepAsync();
        Assert.Equal([false], _cloud.BacklogWaiting);
    }

    [Fact]
    public async Task The_backlog_keeps_to_its_speed_while_live_rows_go_out_at_once()
    {
        await BacklogAsync(250);
        await StepAsync();
        Assert.Equal(100, _cloud.Requests.Single().Count);

        await LiveAsync();
        var step = await StepAsync(); // same moment: live only
        Assert.Single(_cloud.Requests[1]);
        Assert.Equal(2, _cloud.Requests.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), step.NextBacklogIn);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await StepAsync();
        Assert.Equal(100, _cloud.Requests[2].Count);
    }

    [Fact]
    public async Task A_backlog_row_that_is_still_the_newest_of_its_source_is_not_marked()
    {
        await LiveAsync("SLOW", secondsAgo: 7200); // the edge has sent this source before
        await StepAsync();
        await BacklogAsync(1, "SLOW");
        await BacklogAsync(1, "UNKNOWN");
        await StepAsync();

        var rows = _cloud.Requests[1].ToDictionary(r => r.Source, r => r.Historical);
        Assert.False(rows["SLOW"]);
        Assert.True(rows["UNKNOWN"]);
    }

    [Fact]
    public async Task Right_after_a_start_the_backlog_asks_first_which_cloud_this_is()
    {
        // An older cloud would count the live reading before the backlog and lose a counter reset.
        await BacklogAsync(5);
        await LiveAsync();
        _sync = Restarted();
        await StepAsync();
        await StepAsync();
        Assert.Equal([5, 1], _cloud.Requests.Select(r => r.Count));
        Assert.All(_cloud.Requests[0], r => Assert.True(r.Historical));
        Assert.False(_cloud.Requests[1][0].Historical);
    }

    [Fact]
    public async Task After_a_restart_while_paused_a_failed_request_does_not_hold_live_rows_for_a_minute()
    {
        _config.HistoryPausedQuota = "iot";
        await BacklogAsync(5);
        await LiveAsync();
        _sync = Restarted();
        _cloud.Answer = _ => (HttpStatusCode.ServiceUnavailable, "");
        Assert.True((await StepAsync()).BackOff);

        _cloud.Answer = _ => (HttpStatusCode.Accepted, LatePaused);
        _clock.Advance(TimeSpan.FromSeconds(3)); // the loop's pause after a failure
        await StepAsync();
        await StepAsync();
        Assert.False(Assert.Single(_cloud.Requests[^1]).Historical);
    }

    [Fact]
    public async Task After_a_restart_live_rows_do_not_wait_behind_refused_ones()
    {
        await BacklogAsync(150, "BAD");
        await LiveAsync();
        _sync = Restarted();
        _cloud.Answer = rows => rows.Any(r => r.Source == "BAD") ? (HttpStatusCode.BadRequest, "no") : (HttpStatusCode.Accepted, Late);
        await StepAsync();
        await StepAsync();
        Assert.Contains(_cloud.Requests, rows => rows is [{ Source: "DS1", Historical: false }]);
    }

    [Fact]
    public async Task On_a_slow_line_requests_shrink_until_they_are_quick_and_grow_back()
    {
        await _storage.SaveBufferSettingsAsync(new BufferSettings { BackfillRowsPerSecond = 500 });
        await BacklogAsync(3000, metrics: "{\"kw\":\"" + new string('x', 1000) + "\"}");
        var bytesPerSecond = 4_000; // a full request needs over 100 s
        _cloud.OnRequest = bytes =>
        {
            var took = TimeSpan.FromSeconds((double)bytes / bytesPerSecond);
            _clock.Advance(took < TimeSpan.FromSeconds(100) ? took : TimeSpan.FromSeconds(100));
            if (took > TimeSpan.FromSeconds(100)) throw new TaskCanceledException();
        };
        for (var i = 0; i < 8; i++) { await StepAsync(); _clock.Advance(TimeSpan.FromSeconds(3)); }
        Assert.True(_cloud.Bytes[0] > 400_000);
        Assert.InRange(_cloud.Bytes[^1], 10_000, 45_000);
        var before = _clock.GetTimestamp();
        await StepAsync();
        Assert.True(_clock.GetElapsedTime(before) < TimeSpan.FromSeconds(22)); // how long a live row can wait

        bytesPerSecond = 10_000_000;
        var slow = _cloud.Bytes.Count;
        while (await _storage.CountPendingTelemetryAsync() > 0) { await StepAsync(); _clock.Advance(TimeSpan.FromSeconds(3)); }
        Assert.True(_cloud.Bytes.Skip(slow).Max() > 400_000);
        var delivered = _cloud.Requests.SelectMany(r => r).Select(r => r.Ts).Distinct().Count();
        Assert.Equal(3000, delivered);
    }

    [Fact]
    public async Task After_an_outage_that_ended_every_request_in_a_timeout_they_grow_back_to_full_size()
    {
        await _storage.SaveBufferSettingsAsync(new BufferSettings { BackfillRowsPerSecond = 500 });
        await BacklogAsync(5000, metrics: "{\"kw\":\"" + new string('x', 1000) + "\"}");
        _cloud.OnRequest = _ => throw new TaskCanceledException();
        for (var i = 0; i < 12; i++) { await StepAsync(); _clock.Advance(TimeSpan.FromSeconds(3)); }
        Assert.True(_cloud.Bytes[^1] < 11_000);

        _cloud.OnRequest = _ => _clock.Advance(TimeSpan.FromMilliseconds(100));
        for (var i = 0; i < 9; i++) { await StepAsync(); _clock.Advance(TimeSpan.FromSeconds(1)); }
        Assert.True(_cloud.Bytes.Skip(12).Max() > 400_000);
    }

    [Fact]
    public async Task A_reading_older_than_a_day_is_never_sent_as_current()
    {
        // The source was refused for days, so nothing newer of it was ever sent.
        await _storage.SetTelemetryAsideAsync([(new QueueTelemetry { DataSourceId = "GONE", Timestamp = _now.AddDays(-2), MetricsJson = "{\"kw\":1}", QualitiesJson = "{\"kw\":\"Good\"}" }, "unknown data source")]);
        Assert.Equal(1, await _storage.RetryRejectedTelemetryAsync());
        await LiveAsync("GONE", secondsAgo: 172_801); // knows the source, with an even older row
        await StepAsync();
        Assert.True(_cloud.Requests.SelectMany(r => r).Single(r => r.Ts > _now.AddDays(-2).AddMilliseconds(-1)).Historical);
    }

    [Theory]
    [InlineData(OldCloud)]
    [InlineData(HeaderlessCloud)] // stores late rows, but would not keep its counters in time order
    public async Task A_cloud_that_does_not_support_live_first_gets_everything_oldest_first_and_unmarked(string answer)
    {
        _cloud.Answer = _ => (HttpStatusCode.Accepted, answer);
        await LiveAsync();
        await StepAsync();
        Assert.False(_storage.CloudTakesLateRows);

        await BacklogAsync(150);
        await LiveAsync();
        await StepAsync();
        await StepAsync();
        var sent = _cloud.Requests.Skip(1).SelectMany(r => r).ToList();
        Assert.Equal(151, sent.Count);
        Assert.All(sent, r => Assert.False(r.Historical));
        Assert.Equal(sent.Select(r => r.Ts).Order(), sent.Select(r => r.Ts));
    }

    [Fact]
    public async Task While_history_is_paused_the_backlog_stays_and_one_row_a_minute_asks_again()
    {
        _cloud.Answer = _ => (HttpStatusCode.Accepted, LatePaused);
        await BacklogAsync(50);
        await StepAsync();
        Assert.Equal(50, await _storage.CountPendingTelemetryAsync());

        await LiveAsync();
        await StepAsync(); // the live row is delivered, the backlog is not touched
        Assert.Equal(2, _cloud.Requests.Count);
        Assert.Equal(50, await _storage.CountPendingTelemetryAsync());

        _clock.Advance(TimeSpan.FromMinutes(1));
        _cloud.Answer = _ => (HttpStatusCode.Accepted, Late);
        await StepAsync();
        Assert.Single(_cloud.Requests[2]);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await StepAsync();
        Assert.Equal(49, _cloud.Requests[3].Count);
        Assert.Equal(0, await _storage.CountPendingTelemetryAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task One_row_that_fails_the_whole_request_is_set_aside_alone(HttpStatusCode refusal)
    {
        await BacklogAsync(40);
        await BacklogAsync(1, "BAD");
        await BacklogAsync(40, "DS2");
        _cloud.Answer = rows => rows.Any(r => r.Source == "BAD") ? (refusal, "no") : (HttpStatusCode.Accepted, Late);
        await StepAsync();

        Assert.Equal("BAD", Assert.Single(await RefusedAsync()).DataSourceId);
        Assert.Equal(0, await _storage.CountPendingTelemetryAsync());
        var delivered = _cloud.Requests.Where(r => r.All(x => x.Source != "BAD")).Sum(r => r.Count);
        Assert.Equal(80, delivered);
    }

    [Fact]
    public async Task A_failure_part_way_keeps_exactly_the_rows_that_were_not_delivered()
    {
        await BacklogAsync(20, metrics: "{\"kw\":1,\"" + new string('x', 100_000) + "\":1}");
        _cloud.Answer = _ => _cloud.Requests.Count == 1 ? (HttpStatusCode.Accepted, Late) : (HttpStatusCode.ServiceUnavailable, "");
        var step = await StepAsync();

        Assert.True(step.BackOff);
        Assert.Equal(8, _cloud.Requests[0].Count); // eight rows of 100 KB stay under the limit
        Assert.Equal(12, await _storage.CountPendingTelemetryAsync());
    }

    [Fact]
    public async Task After_a_restart_the_backlog_is_marked_until_the_edge_knows_better()
    {
        await LiveAsync();
        await StepAsync();
        await BacklogAsync(250);
        _sync = Restarted();
        for (var i = 0; i < 3; i++)
        {
            await StepAsync();
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        var late = _cloud.Requests.Skip(1).SelectMany(r => r).ToList();
        Assert.Equal(250, late.Count);
        Assert.All(late, r => Assert.True(r.Historical)); // also the batches after the first one
    }
}
