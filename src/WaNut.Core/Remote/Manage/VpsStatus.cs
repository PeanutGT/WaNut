namespace WaNut.Core.Remote.Manage;

/// <summary>What <see cref="VpsStatusProbe"/> read from a VPS: load, memory, disk and what WaNut keeps in ~/wanut.</summary>
public sealed record VpsStatus
{
    /// <summary>Round trip of one tiny command on an open connection; null when not measured.</summary>
    public TimeSpan? Latency { get; init; }

    public TimeSpan Uptime { get; init; }

    /// <summary>Load average over the last minute; compare with <see cref="Cpus"/>.</summary>
    public double Load { get; init; }

    public int Cpus { get; init; }

    public long MemoryTotalBytes { get; init; }

    public long MemoryAvailableBytes { get; init; }

    public long MemoryUsedBytes => Math.Max(MemoryTotalBytes - MemoryAvailableBytes, 0);

    /// <summary>The disk that holds the home folder, where WaNut keeps everything.</summary>
    public long DiskTotalBytes { get; init; }

    public long DiskUsedBytes { get; init; }

    public long DiskFreeBytes { get; init; }

    /// <summary>Each folder in ~/wanut/servers, named by the server id.</summary>
    public IReadOnlyList<VpsFolderUsage> Servers { get; init; } = [];

    /// <summary>The other folders in ~/wanut, such as java, bridge and trash.</summary>
    public IReadOnlyList<VpsFolderUsage> Folders { get; init; } = [];

    /// <summary>Each Java in ~/wanut/java, such as java-21.</summary>
    public IReadOnlyList<VpsFolderUsage> Java { get; init; } = [];

    /// <summary>Bridge services when the account has systemd and sudo (/opt/wanut-bridge).</summary>
    public IReadOnlyList<VpsBridgeUnit> BridgeUnits { get; init; } = [];

    /// <summary>A bridge runs from ~/wanut/bridge as a plain process (no systemd service).</summary>
    public bool BridgeProcessRunning { get; init; }

    /// <summary>Less than 10 % or 2 GB of the disk left: worlds and backups may soon fail to save.</summary>
    public bool IsDiskLow => DiskTotalBytes > 0
        && (DiskFreeBytes < HostInfo.MinFreeDiskBytes || DiskFreeBytes < DiskTotalBytes / 10);

    /// <summary>Everything WaNut keeps in ~/wanut.</summary>
    public long WaNutBytes => Servers.Sum(s => s.Bytes) + Folders.Sum(f => f.Bytes);
}
