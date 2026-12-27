using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Pulse.Edge.Storage;
using Pulse.Edge.Storage.Buffering;
using Pulse.Edge.Storage.Models;
using Pulse.Edge.Storage.Services;
using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pulse.Edge.Api.Endpoints;

public static class BufferEndpoints
{
    public static void MapBufferEndpoints(this IEndpointRouteBuilder routes)
    {
        // GET /api/buffer/telemetry - The 50 newest rows still waiting for the cloud
        routes.MapGet("/api/buffer/telemetry", async ([FromServices] QueueStorageService storage) =>
            Results.Ok(await storage.GetNewestPendingTelemetryAsync(50)));

        // GET /api/buffer/status - Size, limits, and how long an outage the buffer can hold
        routes.MapGet("/api/buffer/status", async ([FromServices] QueueStorageService storage) =>
            Results.Ok(await StatusAsync(storage)));

        // PUT /api/buffer/settings - null means automatic. Admin only.
        routes.MapPut("/api/buffer/settings", async (BufferSettingsRequest request, [FromServices] QueueStorageService storage, HttpContext context) =>
        {
            if (!context.User.IsInRole("Admin")) return Results.Forbid();
            if (request.Validate() is { } error) return Results.BadRequest(new { error });

            await storage.SaveBufferSettingsAsync(new BufferSettings
            {
                MaxBufferMb = request.MaxBufferMb,
                MinFreeDiskMb = request.MinFreeDiskMb,
                MemorySeconds = request.MemorySeconds,
                BackfillRowsPerSecond = request.BackfillRowsPerSecond,
            });
            return Results.Ok(await StatusAsync(storage));
        });

        // GET /api/buffer/rejected - Rows the cloud refused, newest first
        routes.MapGet("/api/buffer/rejected", async () =>
        {
            using var db = new QueueDbContext();
            return Results.Ok(new
            {
                Total = await db.RejectedTelemetry.CountAsync(),
                Rows = await db.RejectedTelemetry.AsNoTracking().OrderByDescending(x => x.Id).Take(50).ToListAsync(),
            });
        });

        // GET /api/buffer/rejected/export - All of them as CSV
        routes.MapGet("/api/buffer/rejected/export", async () =>
        {
            using var db = new QueueDbContext();
            var csv = new StringBuilder("rejected_at,data_source,timestamp,metrics,qualities,reason\r\n");
            await foreach (var row in db.RejectedTelemetry.AsNoTracking().OrderBy(x => x.Id).AsAsyncEnumerable())
            {
                csv.AppendJoin(',', Iso(row.RejectedAtUtc), Csv(row.DataSourceId), Iso(row.Timestamp), Csv(row.MetricsJson), Csv(row.QualitiesJson), Csv(row.Reason)).Append("\r\n");
            }
            // The byte-order mark makes Excel read the file as UTF-8 (Thai names).
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            return Results.File(bytes, "text/csv", $"pulse-edge-refused-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
        });

        // POST /api/buffer/rejected/retry - Sends them again as late rows. Admin only.
        routes.MapPost("/api/buffer/rejected/retry", async ([FromServices] QueueStorageService storage, HttpContext context) =>
        {
            if (!context.User.IsInRole("Admin")) return Results.Forbid();
            // Without the late mark, an old reading would be taken as the current value and could clear an alarm.
            if (!storage.CloudTakesLateRows) return Results.Conflict(new { error = "The cloud has not confirmed yet that it accepts late readings. Try again when the edge is connected." });
            return Results.Ok(new { requeued = await storage.RetryRejectedTelemetryAsync() });
        });

        // DELETE /api/buffer/rejected - Admin only
        routes.MapDelete("/api/buffer/rejected", async (HttpContext context) =>
        {
            if (!context.User.IsInRole("Admin")) return Results.Forbid();
            using var db = new QueueDbContext();
            return Results.Ok(new { deleted = await db.RejectedTelemetry.ExecuteDeleteAsync() });
        });
    }

    private static async Task<object> StatusAsync(QueueStorageService storage)
    {
        var status = await storage.GetBufferStatusAsync();
        var settings = await storage.GetBufferSettingsAsync();
        using var db = new QueueDbContext();
        return new
        {
            Profile = status.Limits.Profile.ToString().ToLowerInvariant(),
            status.UsedBytes,
            MaxBytes = status.UsableBytes, // what the disk leaves of the limit
            status.Limits.MinFreeBytes,
            status.DiskFreeBytes,
            MemorySeconds = (int)status.Limits.MemoryTime.TotalSeconds,
            status.Limits.BackfillRowsPerSecond,
            status.PendingRows,
            status.MemoryRows,
            status.OldestPendingUtc,
            RowsPerSecond = Math.Round(status.RowsPerSecond, 2),
            DaysAtCurrentRate = status.DaysAtCurrentRate is { } days ? Math.Round(days, 2) : (double?)null,
            MaxDays = (int)TelemetryBuffer.MaxAge.TotalDays,
            RejectedRows = await db.RejectedTelemetry.CountAsync(),
            Settings = new { settings.MaxBufferMb, settings.MinFreeDiskMb, settings.MemorySeconds, settings.BackfillRowsPerSecond },
        };
    }

    private static string Iso(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string Csv(string value)
    {
        // A cell that starts like a formula would run in Excel; the quote makes it plain text.
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}

/// <summary>Every field is optional; null = let the edge choose from the machine it runs on.</summary>
public record BufferSettingsRequest(long? MaxBufferMb, long? MinFreeDiskMb, int? MemorySeconds, int? BackfillRowsPerSecond)
{
    private const long MaxMb = 10_000_000; // 10 TB

    public string? Validate()
    {
        if (MaxBufferMb is < BufferProfiles.MinBufferMb or > MaxMb) return $"The size limit must be between {BufferProfiles.MinBufferMb} MB and {MaxMb} MB.";
        if (MinFreeDiskMb is < 100 or > MaxMb) return $"The free space to keep must be between 100 MB and {MaxMb} MB.";
        if (MemorySeconds is < 1 or > 60) return "The seconds kept in memory must be between 1 and 60.";
        if (BackfillRowsPerSecond is < 10 or > 50_000) return "The catch-up speed must be between 10 and 50000 rows per second.";
        return null;
    }
}
