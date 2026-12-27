using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Pulse.Edge.Storage;
using Pulse.Edge.Storage.Buffering;
using Pulse.Edge.Storage.Models;
using Pulse.Edge.Storage.Services;
using Xunit;

namespace Pulse.Edge.Tests;

/// <summary>Each test has its own directory, clock and limits, so none of this touches the shared buffer.</summary>
public sealed class TelemetryBufferTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pulse-edge-buffer-tests-{Guid.NewGuid():N}");
    private readonly List<BufferNotice> _notices = [];
    private readonly List<TelemetryBuffer> _open = [];
    private DateTime _now = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private TimeSpan _clockError; // how far the clock is from real time
    private long? _diskFree = 100 * BufferProfiles.Gb;
    private BufferLimits _limits = new(BufferProfile.Small, 4 * BufferProfiles.Gb, BufferProfiles.Gb, TimeSpan.FromSeconds(5), 500);

    public void Dispose()
    {
        foreach (var buffer in _open) buffer.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private TelemetryBuffer Open()
    {
        var buffer = new TelemetryBuffer(_dir, new TelemetryBuffer.Options
        {
            LoadLimits = _ => _limits,
            Notify = _notices.Add,
            DiskFreeBytes = () => _diskFree,
            UtcNow = () => _now,
            Uptime = () => _now - _clockError - new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            RunTimer = false,
        });
        _open.Add(buffer);
        return buffer;
    }

    private void Add(TelemetryBuffer buffer, int count, string source = "DS1", int padding = 0)
    {
        for (var i = 0; i < count; i++)
        {
            _now = _now.AddSeconds(1);
            buffer.Enqueue(source, _now, [new("kw" + new string('x', padding), (i, "Good"))]);
        }
    }

    private void TickAfter(TelemetryBuffer buffer, int seconds)
    {
        _now = _now.AddSeconds(seconds);
        buffer.Tick();
    }

    private string[] Files(string pattern = "*.db") => Directory.Exists(_dir) ? Directory.GetFiles(_dir, pattern).Order().ToArray() : [];

    /// <summary>Sends everything and returns the timestamps in the order they were handed out.</summary>
    private static List<DateTime> Drain(TelemetryBuffer buffer, int batch = 100)
    {
        var sent = new List<DateTime>();
        while (true)
        {
            var rows = buffer.Claim(batch);
            if (rows.Count == 0) return sent;
            sent.AddRange(rows.Select(r => r.Timestamp));
            buffer.Complete(rows.Select(r => r.Id));
        }
    }

    [Fact]
    public void The_live_lane_hands_out_recent_rows_and_the_backlog_lane_the_older_ones()
    {
        var buffer = Open();
        Add(buffer, 100, "OLD");
        TickAfter(buffer, 6);   // on disk
        TickAfter(buffer, 31);  // too old for the live lane
        Add(buffer, 3, "NEW");

        Assert.Equal(["NEW", "NEW", "NEW"], buffer.ClaimLive(500).Select(r => r.DataSourceId));
        Assert.Empty(buffer.ClaimLive(500));
        var backlog = buffer.ClaimBacklog(500);
        Assert.Equal(100, backlog.Count);
        Assert.All(backlog, r => Assert.Equal("OLD", r.DataSourceId));
        Assert.Equal(backlog.OrderBy(r => r.Timestamp).Select(r => r.Id), backlog.Select(r => r.Id));
    }

    [Fact]
    public void A_row_that_fails_in_the_live_lane_becomes_backlog_and_is_handed_out_once()
    {
        var buffer = Open();
        Add(buffer, 5);
        buffer.Fail(buffer.ClaimLive(500).Select(r => r.Id));
        TickAfter(buffer, 6);
        Assert.Empty(buffer.ClaimBacklog(500)); // still live
        TickAfter(buffer, 31);

        Assert.Empty(buffer.ClaimLive(500));
        var backlog = buffer.ClaimBacklog(500);
        Assert.Equal(5, backlog.Count);
        Assert.Empty(buffer.ClaimBacklog(500));
        buffer.Complete(backlog.Select(r => r.Id));
        Assert.Equal(0, buffer.PendingRows());
        Assert.Empty(Drain(buffer));
    }

    [Fact]
    public void Live_rows_delivered_before_the_backlog_are_not_read_again_from_the_same_file()
    {
        var buffer = Open();
        Add(buffer, 50);
        TickAfter(buffer, 31);
        TickAfter(buffer, 1);
        Add(buffer, 10, "LIVE");
        TickAfter(buffer, 6);   // the live rows are now in the file too, behind the backlog
        buffer.Complete(buffer.ClaimLive(500).Select(r => r.Id));

        Assert.Equal(50, buffer.PendingRows());
        Assert.Equal(50, Drain(buffer, 7).Distinct().Count());
        Assert.Equal(0, buffer.PendingRows());
    }

    [Fact]
    public void While_the_cloud_answers_nothing_is_written_to_disk()
    {
        var buffer = Open();
        for (var i = 0; i < 50; i++)
        {
            Add(buffer, 2);
            Assert.Equal(2, Drain(buffer).Count);
            buffer.Tick();
        }
        Assert.Empty(Files());
        Assert.Equal(0, buffer.PendingRows());
    }

    [Fact]
    public void Readings_of_one_tick_share_a_row_until_it_is_taken()
    {
        var buffer = Open();
        buffer.Enqueue("DS1", _now, [new("a", (1, "Good"))]);
        buffer.Enqueue("DS1", _now, [new("b", (null, "DeviceTimeout"))]);
        buffer.Enqueue("DS1", _now, [new("a", (2, "Good")), new("line.speed", (3.5, "Good"))]);
        buffer.Enqueue("DS2", _now, [new("a", (9, "Good"))]);

        var rows = buffer.Claim(10);
        Assert.Equal(2, rows.Count);
        Assert.Equal("""{"a":2,"line.speed":3.5}""", rows[0].MetricsJson);
        Assert.Equal("""{"a":"Good","b":"DeviceTimeout","line.speed":"Good"}""", rows[0].QualitiesJson);

        // The row is on its way: a late reading must not be lost, so it gets its own row.
        buffer.Enqueue("DS1", _now, [new("c", (4, "Good"))]);
        var late = Assert.Single(buffer.Claim(10));
        Assert.Equal("""{"c":4}""", late.MetricsJson);
    }

    [Fact]
    public void A_value_json_cannot_hold_does_not_block_the_others()
    {
        var buffer = Open();
        buffer.Enqueue("DS1", _now, [new("a", (double.NaN, "Good")), new("b", (double.PositiveInfinity, "Stale")), new("c", (1, "Good"))]);
        buffer.Flush();
        var row = Assert.Single(buffer.Claim(10));
        Assert.Equal("""{"c":1}""", row.MetricsJson);
        Assert.Equal("""{"a":"Uncertain","b":"Stale","c":"Good"}""", row.QualitiesJson);
    }

    [Fact]
    public void An_outage_survives_a_crash_and_everything_is_sent_in_order()
    {
        var first = Open();
        var start = _now;
        for (var i = 0; i < 20; i++)
        {
            Add(first, 100);
            first.Tick();
        }
        Assert.NotEmpty(Files());

        // No Dispose: the process just died. Everything was older than the memory time.
        var second = Open();
        Assert.Equal(2_000, second.PendingRows());
        var sent = Drain(second);
        Assert.Equal(Enumerable.Range(1, 2_000).Select(i => start.AddSeconds(i)), sent);
        Assert.Equal(0, second.PendingRows());
    }

    [Fact]
    public void A_power_cut_loses_only_what_is_younger_than_the_memory_time()
    {
        var first = Open();
        Add(first, 10);
        first.Tick();  // the oldest row waited 9 s: all are written together
        Add(first, 4);
        first.Tick();  // 3 s: still in memory
        Assert.Equal(4, first.Status().MemoryRows);
        Assert.Equal(10, Open().PendingRows());
    }

    [Fact]
    public void A_normal_stop_loses_nothing()
    {
        var first = Open();
        Add(first, 3);
        first.Dispose();
        Assert.Equal(3, Open().PendingRows());
    }

    [Fact]
    public void Progress_survives_a_restart_and_a_finished_block_is_deleted()
    {
        var first = Open();
        Add(first, 300);
        first.Flush();
        var batch = first.Claim(100);
        first.Complete(batch.Select(r => r.Id));
        TickAfter(first, 10);

        var second = Open();
        Assert.Equal(200, second.PendingRows());
        Assert.Equal(200, Drain(second).Count);
        TickAfter(second, 10);
        Assert.Empty(Files());
    }

    [Fact]
    public void A_failed_batch_is_tried_again_first_and_counts_its_retries()
    {
        var buffer = Open();
        Add(buffer, 30);
        buffer.Flush();
        var batch = buffer.Claim(10);
        buffer.Fail(batch.Select(r => r.Id));

        var again = buffer.Claim(10);
        Assert.Equal(batch.Select(r => r.Timestamp), again.Select(r => r.Timestamp));
        Assert.All(again, r => Assert.Equal(1, r.RetryCount));
        // Rows on their way are never handed out twice.
        Assert.Empty(buffer.Claim(100).Select(r => r.Timestamp).Intersect(again.Select(r => r.Timestamp)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rows_written_to_disk_while_being_sent_are_settled_by_the_answer(bool delivered)
    {
        var buffer = Open();
        Add(buffer, 5);
        var batch = buffer.Claim(3);
        TickAfter(buffer, 10); // the answer is slow: all five are safe on disk now
        Assert.Equal(0, buffer.Status().MemoryRows);
        Assert.Equal(5, Open().PendingRows());

        if (delivered) buffer.Complete(batch.Select(r => r.Id));
        else buffer.Fail(batch.Select(r => r.Id));

        Assert.Equal(delivered ? 2 : 5, buffer.PendingRows());
        var rest = Drain(buffer);
        Assert.Equal(delivered ? 2 : 5, rest.Count);
        Assert.Equal(rest.Order(), rest);
        Assert.Equal(rest.Count, rest.Distinct().Count());
    }

    [Fact]
    public void Over_the_size_limit_the_oldest_file_goes_and_the_operator_is_told()
    {
        _limits = _limits with { MaxBytes = 8 * BufferProfiles.Mb };
        var buffer = Open();
        var start = _now;
        for (var i = 0; i < 24; i++)
        {
            Add(buffer, 500, padding: 1_000);
            buffer.Tick();
        }

        var status = buffer.Status();
        Assert.True(status.UsedBytes <= _limits.MaxBytes + _limits.BlockBytes, $"used {status.UsedBytes:N0}");
        Assert.True(Files().Length > 1);
        Assert.InRange(status.PendingRows, 1, 11_999);
        var loss = _notices.First(n => n.Code == "BUFFER_DATA_LOSS");
        Assert.Equal("Critical", loss.Level);
        Assert.Contains("size limit", loss.Message, StringComparison.Ordinal);

        // What is left is the newest data, without a hole.
        var left = Drain(buffer);
        Assert.Equal(_now, left[^1]);
        Assert.Equal(left.Count - 1, (left[^1] - left[0]).TotalSeconds);
        Assert.True(left[0] > start.AddSeconds(1));
    }

    /// <summary>Fills the buffer with 20 KB rows.</summary>
    private TelemetryBuffer OpenWithMegabytes(int megabytes)
    {
        var buffer = Open();
        for (var i = 0; i < megabytes / 10; i++)
        {
            Add(buffer, 500, padding: 10_000);
            buffer.Tick();
        }
        return buffer;
    }

    [Fact]
    public void A_nearly_full_disk_takes_back_only_what_the_reserve_needs()
    {
        var buffer = OpenWithMegabytes(100);
        var used = buffer.Status().UsedBytes;
        _diskFree = _limits.MinFreeBytes - 20 * BufferProfiles.Mb;
        TickAfter(buffer, 10);

        var status = buffer.Status();
        Assert.InRange(used - status.UsedBytes, 20 * BufferProfiles.Mb, 20 * BufferProfiles.Mb + 2 * _limits.BlockBytes);
        Assert.Contains(_notices, n => n.Code == "BUFFER_DATA_LOSS" && n.Message.Contains("almost full", StringComparison.Ordinal));
    }

    [Fact]
    public void A_disk_filled_by_something_else_or_not_readable_does_not_cost_the_stored_minimum()
    {
        var buffer = OpenWithMegabytes(40);
        Assert.True(Files().Length > 1);
        foreach (var free in new long?[] { 0, null })
        {
            _diskFree = free;
            TickAfter(buffer, 10);
            Assert.Equal(2_000, buffer.PendingRows());
            Assert.Equal(free, buffer.Status().DiskFreeBytes);
        }
    }

    [Fact]
    public void The_days_are_counted_from_the_space_the_disk_really_leaves()
    {
        var buffer = OpenWithMegabytes(10);
        var roomy = buffer.Status();
        _diskFree = _limits.MinFreeBytes + 190 * BufferProfiles.Mb;
        var tight = buffer.Status();
        Assert.Equal(_limits.MaxBytes, roomy.UsableBytes);
        Assert.Equal(tight.UsedBytes + 190 * BufferProfiles.Mb, tight.UsableBytes);
        Assert.Equal(roomy.DaysAtCurrentRate!.Value * tight.UsableBytes / roomy.UsableBytes, tight.DaysAtCurrentRate!.Value, 3);
    }

    [Fact]
    public void A_clock_that_jumps_ahead_does_not_empty_the_buffer()
    {
        var buffer = Open();
        Add(buffer, 10);
        TickAfter(buffer, 7_200);
        buffer.Tick();
        _now = _now.AddDays(400);
        _clockError = TimeSpan.FromDays(400);
        TickAfter(buffer, 10);
        Assert.Equal(10, buffer.PendingRows());

        _now = _now.AddDays(-400); // set right again
        _clockError = TimeSpan.Zero;
        TickAfter(buffer, 7_200);
        Assert.Equal(10, buffer.PendingRows());
    }

    [Fact]
    public void A_file_number_is_not_used_twice()
    {
        var buffer = Open();
        Add(buffer, 1);
        buffer.Flush();
        var first = Files().Single();
        buffer.Clear();
        Add(buffer, 1);
        buffer.Flush();
        Assert.True(string.CompareOrdinal(Files().Single(), first) > 0);
    }

    [Fact]
    public async Task Old_rows_that_cannot_be_moved_wait_in_their_table_and_move_later()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pulse-edge-old-queue-{Guid.NewGuid():N}", "edge.db");
        await using (var db = new QueueDbContext(path))
        {
            await db.Database.EnsureCreatedAsync();
            for (var i = 0; i < 1_500; i++) db.QueueTelemetry.Add(new QueueTelemetry { DataSourceId = "OLD", Timestamp = _now.AddSeconds(-i) });
            await db.SaveChangesAsync();
        }
        File.WriteAllText(_dir, "a file where the directory should be"); // stands for a disk that cannot be written

        var buffer = Open();
        var background = await QueueStorageService.PrepareBufferAsync(path, buffer, TimeSpan.FromMilliseconds(20));
        Assert.NotNull(background);
        Assert.Contains(_notices, n => n.Code == "BUFFER_UPGRADE_WAITING");
        await using (var db = new QueueDbContext(path)) Assert.Equal(1_500, await db.QueueTelemetry.CountAsync());

        File.Delete(_dir);
        await background.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1_500, Drain(buffer).Count);
        await using (var db = new QueueDbContext(path)) Assert.Equal(0, await db.QueueTelemetry.CountAsync());
        SqliteConnection.ClearAllPools();
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void Data_older_than_seven_days_is_dropped_and_reported()
    {
        var first = Open();
        Add(first, 10);
        first.Dispose();
        _now = _now.AddDays(6);
        var second = Open();
        Add(second, 10);
        second.Flush();
        second.Tick();
        Assert.Equal(20, second.PendingRows());

        // The first file is closed after a restart; its newest row is now past 7 days.
        TickAfter(second, 2 * 86_400);
        Assert.Equal(10, second.PendingRows());
        Assert.Contains(_notices, n => n.Code == "BUFFER_DATA_LOSS" && n.Message.StartsWith("10 ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_damaged_file_is_set_aside_and_the_rest_is_still_sent()
    {
        var first = Open();
        Add(first, 10);
        first.Dispose();
        File.WriteAllText(Files()[0], new string('x', 8_192));

        var second = Open();
        Add(second, 5);
        Assert.Equal(5, Drain(second).Count);
        second.Tick();
        Assert.Single(Files("*.damaged"));
        Assert.Contains(_notices, n => n.Code == "BUFFER_BLOCK_DAMAGED");
    }

    [Fact]
    public void Two_processes_can_share_the_directory()
    {
        // Split dev mode: the API writes webhook readings, the Agent sends.
        var api = Open();
        var agent = Open();
        for (var round = 0; round < 3; round++)
        {
            Add(api, 5, "API");
            Add(agent, 5, "AGENT");
            api.Flush();
            agent.Flush();
            Assert.Equal(10, Drain(agent).Count);
            // The agent deletes the API's finished file while the API still means to use it.
            TickAfter(agent, 10);
            TickAfter(api, 10);
        }
        Assert.Equal(0, Open().PendingRows());
    }

    [Fact]
    public void When_the_disk_cannot_be_written_readings_wait_in_memory()
    {
        File.WriteAllText(_dir, "a file where the directory should be");
        var buffer = Open();
        Add(buffer, 10);
        TickAfter(buffer, 10);
        Assert.Equal(10, buffer.PendingRows());
        Assert.Contains(_notices, n => n.Code == "BUFFER_WRITE_FAILED");

        File.Delete(_dir);
        TickAfter(buffer, 1);
        Assert.Equal(10, Open().PendingRows());
        Assert.Equal(10, Drain(buffer).Count);
    }

    [Fact]
    public void Status_estimates_how_long_the_buffer_lasts()
    {
        var buffer = Open();
        for (var i = 0; i < 15; i++)
        {
            Add(buffer, 100);
            buffer.Tick();
        }
        var status = buffer.Status();
        Assert.Equal(1_500, status.PendingRows);
        Assert.InRange(status.RowsPerSecond, 0.9, 1.1);
        Assert.True(status.DaysAtCurrentRate > 7);
        Assert.Equal(new DateTime(2026, 12, 1, 8, 0, 1, DateTimeKind.Utc), status.OldestPendingUtc);
        Assert.Equal(1_500, buffer.Newest(5_000).Count);
        Assert.Equal(_now, buffer.Newest(1)[0].Timestamp);
    }

    [Fact]
    public async Task Rows_of_the_old_queue_table_move_into_the_buffer()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pulse-edge-old-queue-{Guid.NewGuid():N}", "edge.db");
        await using var db = new QueueDbContext(path);
        await db.Database.EnsureCreatedAsync();
        for (var i = 0; i < 2_500; i++)
        {
            db.QueueTelemetry.Add(new QueueTelemetry { DataSourceId = "OLD", Timestamp = _now.AddSeconds(-i), MetricsJson = $"{{\"kw\":{i}}}", QualitiesJson = "{\"kw\":\"Good\"}", IsSending = i % 2 == 0 });
        }
        await db.SaveChangesAsync();

        var buffer = Open();
        Assert.Equal(2_500, await QueueStorageService.MoveOldQueueAsync(db, buffer));
        Assert.Equal(0, await db.QueueTelemetry.CountAsync());

        var after = Open(); // on disk already, not only in memory
        var sent = Drain(after);
        Assert.Equal(Enumerable.Range(0, 2_500).Select(i => _now.AddSeconds(-i)).Order(), sent);
        SqliteConnection.ClearAllPools();
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Theory]
    [InlineData(1, 4, true, 32, 20, BufferProfile.Small, 4_096)]          // Raspberry Pi, 32 GB card: the cap
    [InlineData(1, 4, true, 16, 8, BufferProfile.Small, 2_048)]           // a smaller card: a quarter of what is free
    [InlineData(8, 4, true, 256, 200, BufferProfile.Small, 4_096)]        // Pi 5 with a big card: the cap
    [InlineData(8, 4, false, 256, 40, BufferProfile.Standard, 10_240)]    // industrial PC
    [InlineData(64, 16, false, 2_000, 1_500, BufferProfile.Server, 102_400)]
    [InlineData(8, 4, false, 256, 0, BufferProfile.Standard, 64)]         // a full disk still gets the minimum
    public void The_profile_fits_the_machine(int ramGb, int cpus, bool arm, int diskGb, int freeGb, BufferProfile profile, long expectedMb)
    {
        var machine = new MachineInfo(ramGb * BufferProfiles.Gb, cpus, arm, diskGb * BufferProfiles.Gb, freeGb * BufferProfiles.Gb);
        var limits = BufferProfiles.Resolve(new BufferSettings(), machine, 0);
        Assert.Equal(profile, limits.Profile);
        Assert.Equal(expectedMb, limits.MaxBytes / BufferProfiles.Mb);
        Assert.Equal(profile == BufferProfile.Small ? 5 : 3, limits.MemoryTime.TotalSeconds);

        // The automatic limit must not shrink because the buffer itself used the space.
        var half = limits.MaxBytes / 2;
        if (freeGb > 0) Assert.Equal(limits.MaxBytes, BufferProfiles.Resolve(new BufferSettings(), machine with { DiskFreeBytes = machine.DiskFreeBytes - half }, half).MaxBytes);

        // An unknown disk is neither full nor endless.
        Assert.Equal(1_024, BufferProfiles.Resolve(new BufferSettings(), machine with { DiskTotalBytes = null, DiskFreeBytes = null }, 0).MaxBytes / BufferProfiles.Mb);

        var manual = BufferProfiles.Resolve(new BufferSettings { MaxBufferMb = 500, MinFreeDiskMb = 200, MemorySeconds = 3 }, machine, 0);
        Assert.Equal((500 * BufferProfiles.Mb, 200 * BufferProfiles.Mb, 3d), (manual.MaxBytes, manual.MinFreeBytes, manual.MemoryTime.TotalSeconds));
    }
}
