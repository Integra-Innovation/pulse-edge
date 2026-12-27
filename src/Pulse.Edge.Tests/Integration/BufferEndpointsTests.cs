using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulse.Edge.Storage;
using Pulse.Edge.Storage.Models;
using Pulse.Edge.Storage.Services;

namespace Pulse.Edge.Tests.Integration;

[Collection("EdgeApi")]
public sealed class BufferEndpointsTests(PulseEdgeAppFactory factory) : IClassFixture<PulseEdgeAppFactory>
{
    private async Task<HttpClient> AdminAsync()
    {
        await factory.ResetDatabaseAsync();
        return await factory.CreateClientLoggedInAsync("Admin", TestCredentials.AdminUsername, TestCredentials.Password);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    [Fact]
    public async Task Settings_apply_at_once_and_null_returns_to_automatic()
    {
        var client = await AdminAsync();
        var automatic = await JsonAsync(await client.GetAsync("/api/buffer/status"));

        var manual = await JsonAsync(await client.PutAsJsonAsync("/api/buffer/settings", new { maxBufferMb = 300, minFreeDiskMb = 150, memorySeconds = 7, backfillRowsPerSecond = 250 }));
        Assert.Equal(250, manual.GetProperty("backfillRowsPerSecond").GetInt32());
        Assert.Equal(300L * 1024 * 1024, manual.GetProperty("maxBytes").GetInt64());
        Assert.Equal(150L * 1024 * 1024, manual.GetProperty("minFreeBytes").GetInt64());
        Assert.Equal(7, manual.GetProperty("memorySeconds").GetInt32());
        Assert.Equal(300, manual.GetProperty("settings").GetProperty("maxBufferMb").GetInt32());

        var back = await JsonAsync(await client.PutAsJsonAsync("/api/buffer/settings", new { }));
        Assert.Equal(automatic.GetProperty("memorySeconds").GetInt32(), back.GetProperty("memorySeconds").GetInt32());
        Assert.Equal(JsonValueKind.Null, back.GetProperty("settings").GetProperty("maxBufferMb").ValueKind);
    }

    [Theory]
    [InlineData("{\"maxBufferMb\":63}")]
    [InlineData("{\"minFreeDiskMb\":0}")]
    [InlineData("{\"memorySeconds\":0}")]
    [InlineData("{\"memorySeconds\":61}")]
    [InlineData("{\"backfillRowsPerSecond\":9}")]
    public async Task Settings_out_of_range_are_refused(string body)
    {
        var client = await AdminAsync();
        var response = await client.PutAsync("/api/buffer/settings", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("must be between", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Waiting_rows_are_listed_and_counted()
    {
        var client = await AdminAsync();
        var storage = new QueueStorageService();
        await storage.ClearTelemetryAsync();
        await storage.EnqueueTelemetryAsync("DS-LIST", DateTime.UtcNow, "kw", 1.5, "Good");
        try
        {
            var rows = await JsonAsync(await client.GetAsync("/api/buffer/telemetry"));
            Assert.Equal("DS-LIST", rows[0].GetProperty("dataSourceId").GetString());
            Assert.Equal(1, (await JsonAsync(await client.GetAsync("/api/buffer/status"))).GetProperty("pendingRows").GetInt32());
            Assert.Equal(1, (await JsonAsync(await client.GetAsync("/api/dashboard"))).GetProperty("queue").GetProperty("pendingTelemetry").GetInt32());
        }
        finally
        {
            await storage.ClearTelemetryAsync();
        }
    }

    [Fact]
    public async Task Refused_rows_can_be_seen_exported_and_deleted()
    {
        var client = await AdminAsync();
        using (var db = new QueueDbContext())
        {
            await db.RejectedTelemetry.ExecuteDeleteAsync();
            db.RejectedTelemetry.Add(new RejectedTelemetry
            {
                DataSourceId = "=DS\"1", Timestamp = DateTime.UtcNow, MetricsJson = "{\"kw\":1}", QualitiesJson = "{}", Reason = "unknown data source", RejectedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var list = await JsonAsync(await client.GetAsync("/api/buffer/rejected"));
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal("unknown data source", list.GetProperty("rows")[0].GetProperty("reason").GetString());

        var export = await client.GetAsync("/api/buffer/rejected/export");
        Assert.Equal("text/csv", export.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"'=DS\"\"1\"", await export.Content.ReadAsStringAsync());

        Assert.Equal(1, (await JsonAsync(await client.DeleteAsync("/api/buffer/rejected"))).GetProperty("deleted").GetInt32());
        Assert.Equal(0, (await JsonAsync(await client.GetAsync("/api/buffer/rejected"))).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Refused_rows_go_back_to_the_buffer_only_when_the_cloud_takes_late_rows()
    {
        var client = await AdminAsync();
        var storage = factory.Services.GetRequiredService<QueueStorageService>();
        await storage.ClearTelemetryAsync();
        using (var db = new QueueDbContext())
        {
            await db.RejectedTelemetry.ExecuteDeleteAsync();
            foreach (var daysAgo in new[] { 1, 8 })
                db.RejectedTelemetry.Add(new RejectedTelemetry { DataSourceId = $"D{daysAgo}", Timestamp = DateTime.UtcNow.AddDays(-daysAgo), MetricsJson = "{\"kw\":1}", RejectedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        try
        {
            storage.CloudTakesLateRows = false;
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/buffer/rejected/retry", null)).StatusCode);

            storage.CloudTakesLateRows = true;
            Assert.Equal(1, (await JsonAsync(await client.PostAsync("/api/buffer/rejected/retry", null))).GetProperty("requeued").GetInt32());
            Assert.Equal("D1", Assert.Single(await storage.GetNewestPendingTelemetryAsync(10)).DataSourceId);
            // Older than the buffer keeps: it stays in the refused list instead of vanishing.
            Assert.Equal("D8", (await JsonAsync(await client.GetAsync("/api/buffer/rejected"))).GetProperty("rows")[0].GetProperty("dataSourceId").GetString());
        }
        finally
        {
            storage.CloudTakesLateRows = false;
            await storage.ClearTelemetryAsync();
            await client.DeleteAsync("/api/buffer/rejected");
        }
    }
}
