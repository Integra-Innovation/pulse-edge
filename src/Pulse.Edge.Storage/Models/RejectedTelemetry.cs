using System;

namespace Pulse.Edge.Storage.Models;

/// <summary>A telemetry row PULSE Cloud refused, kept with the reason so nobody loses it silently.</summary>
public class RejectedTelemetry
{
    public long Id { get; set; }
    public string DataSourceId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
    public string MetricsJson { get; set; } = "{}";
    public string QualitiesJson { get; set; } = "{}";
    public string Reason { get; set; } = string.Empty;
    public DateTime RejectedAtUtc { get; set; }
}
