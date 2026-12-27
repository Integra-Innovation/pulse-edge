namespace Pulse.Edge.Storage.Models;

/// <summary>
/// The operator's telemetry-buffer settings: one row (Id = 1). A null value means "automatic",
/// chosen from the machine (see BufferProfiles). Kept out of DeviceConfig because they belong to
/// the hardware and must survive a new cloud pairing.
/// </summary>
public class BufferSettings
{
    public int Id { get; set; } = 1;
    public long? MaxBufferMb { get; set; }
    public long? MinFreeDiskMb { get; set; }
    public int? MemorySeconds { get; set; }
    public int? BackfillRowsPerSecond { get; set; }
}
