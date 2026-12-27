using System.Runtime.InteropServices;
using Pulse.Edge.Storage.Models;

namespace Pulse.Edge.Storage.Buffering;

public enum BufferProfile { Small, Standard, Server }

/// <summary>What the automatic profile is chosen from. Null disk numbers = the system could not tell, for example on a network path.</summary>
public sealed record MachineInfo(long RamBytes, int CpuCount, bool IsArm, long? DiskTotalBytes, long? DiskFreeBytes)
{
    public static MachineInfo Read(string directory)
    {
        long? total = null, free = null;
        try
        {
            var drive = new DriveInfo(Path.GetFullPath(directory));
            (total, free) = (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unknown is not "full": treating it as full would delete waiting readings.
        }

        return new MachineInfo(
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            Environment.ProcessorCount,
            RuntimeInformation.OSArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Armv6,
            total,
            free);
    }
}

/// <summary>The limits the buffer works with, after the profile and any manual settings are applied.</summary>
public sealed record BufferLimits(
    BufferProfile Profile,
    long MaxBytes,
    long MinFreeBytes,
    TimeSpan MemoryTime,
    int BackfillRowsPerSecond)
{
    /// <summary>
    /// Size at which a block file is closed. The buffer frees space one whole file at a time, so
    /// this is also the smallest amount it can drop: about 0.4 % of the limit.
    /// </summary>
    public long BlockBytes => Math.Clamp(MaxBytes / 256, 2 * BufferProfiles.Mb, 64 * BufferProfiles.Mb);

    /// <summary>
    /// What the buffer may really use now: the size limit, or less when the disk has no room for
    /// it beside the reserve. Never under the guaranteed minimum, so a disk that something else
    /// filled does not cost the readings that are already stored.
    /// </summary>
    public long UsableBytes(long usedBytes, long? diskFreeBytes) =>
        diskFreeBytes is not { } free ? MaxBytes
            : Math.Min(MaxBytes, Math.Max(BufferProfiles.MinBufferMb * BufferProfiles.Mb, usedBytes + free - MinFreeBytes));
}

public static class BufferProfiles
{
    public const long Mb = 1024 * 1024;
    public const long Gb = 1024 * Mb;
    public const long MinBufferMb = 64;

    /// <summary>
    /// Small = Raspberry Pi class (ARM, or little memory or disk, usually an SD card).
    /// Server = 8+ cores, 16 GB+ memory and a 500 GB+ disk. Everything else is Standard.
    /// </summary>
    public static BufferProfile Detect(MachineInfo machine)
    {
        if (machine.IsArm || machine.RamBytes < 3 * Gb || machine.DiskTotalBytes < 64 * Gb) return BufferProfile.Small;
        // 15 GB, not 16: the system reports a little less than the installed memory.
        if (machine.CpuCount >= 8 && machine.RamBytes >= 15 * Gb && machine.DiskTotalBytes >= 450 * Gb) return BufferProfile.Server;
        return BufferProfile.Standard;
    }

    /// <summary>
    /// Applies the settings on top of the profile; a null setting means automatic. The automatic
    /// size is a quarter of the space the buffer could use (free space plus what it already
    /// holds, so the limit does not shrink as the buffer fills), up to the profile's cap.
    /// </summary>
    public static BufferLimits Resolve(BufferSettings settings, MachineInfo machine, long bufferUsedBytes)
    {
        var profile = Detect(machine);
        var (cap, minFree, memorySeconds, rate) = profile switch
        {
            BufferProfile.Small => (4 * Gb, 1 * Gb, 5, 500),
            // Longer than the sender's 2 s pause, or rows would reach the disk while the cloud answers.
            BufferProfile.Server => (100 * Gb, 10 * Gb, 3, 5_000),
            _ => (20 * Gb, 5 * Gb, 3, 2_000),
        };

        // On a small disk the profile's reserve can be more than is ever free.
        if (machine.DiskTotalBytes is { } total) minFree = Math.Min(minFree, total / 20);
        var automatic = machine.DiskFreeBytes is { } free ? Math.Clamp((free + bufferUsedBytes) / 4, MinBufferMb * Mb, cap) : 1 * Gb;
        return new BufferLimits(
            profile,
            settings.MaxBufferMb is { } mb ? Math.Max(mb, MinBufferMb) * Mb : automatic,
            settings.MinFreeDiskMb is { } reserve ? reserve * Mb : minFree,
            TimeSpan.FromSeconds(settings.MemorySeconds ?? memorySeconds),
            settings.BackfillRowsPerSecond ?? rate);
    }
}
