using System.Diagnostics;
using System.Globalization;
using WaNut.Core.Remote.Files;

namespace WaNut.Core.Remote.Manage;

/// <summary>Reads a VPS's load, memory, disk and ~/wanut usage with one POSIX sh command, one "key=value" per line.</summary>
public static class VpsStatusProbe
{
    /// <summary>
    /// Contains no single quote, so it can sit inside sh -c '...'. du doesn't follow links and the server loop skips a
    /// linked folder, so space outside ~/wanut is never counted. Server folders are measured on their own because du
    /// counts a hard-linked file once per call. "[w]anut" keeps pgrep from matching this command's own sh.
    /// </summary>
    public const string Script =
        "W=\"$HOME/wanut\"; " +
        "echo \"uptime=$(cut -d\" \" -f1 /proc/uptime 2>/dev/null)\"; " +
        "echo \"load=$(cut -d\" \" -f1 /proc/loadavg 2>/dev/null)\"; " +
        "echo \"cpus=$(nproc 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null)\"; " +
        "grep -E \"^(MemTotal|MemAvailable):\" /proc/meminfo 2>/dev/null | while read k v u; do echo \"mem_${k%:}=$v\"; done; " +
        "df -Pk \"$HOME\" 2>/dev/null | tail -n 1 | { read fs total used avail rest; echo \"disk=$total $used $avail\"; }; " +
        "for d in \"$W\"/servers/*/; do [ -d \"$d\" ] && [ ! -L \"${d%/}\" ] && echo \"server=$(du -sk \"$d\" 2>/dev/null | cut -f1) $(basename \"$d\")\"; done; " +
        "for d in \"$W\"/*/; do n=$(basename \"$d\"); [ -d \"$d\" ] && [ ! -L \"${d%/}\" ] && [ \"$n\" != servers ] && echo \"folder=$(du -sk \"$d\" 2>/dev/null | cut -f1) $n\"; done; " +
        "for d in \"$W\"/java/*/; do [ -d \"$d\" ] && [ ! -L \"${d%/}\" ] && echo \"java=$(du -sk \"$d\" 2>/dev/null | cut -f1) $(basename \"$d\")\"; done; " +
        "if command -v systemctl >/dev/null 2>&1; then systemctl list-units --all --plain --no-legend \"wanut-bridge-*\" 2>/dev/null | while read u l a s rest; do echo \"bridge=$u $a\"; done; fi; " +
        "echo \"bridgeproc=$(pgrep -cf \"[w]anut/bridge/\" 2>/dev/null)\"; true";

    public static string Command => $"sh -c '{Script}'";

    /// <summary>Only the disk line, for the quick check behind the low-disk banner.</summary>
    public const string DiskScript = "df -Pk \"$HOME\" 2>/dev/null | tail -n 1 | { read fs total used avail rest; echo \"disk=$total $used $avail\"; }";

    public static string DiskCommand => $"sh -c '{DiskScript}'";

    /// <summary>Reads the status. The first command opens the connection, so the second one's time is the latency.</summary>
    public static async Task<VpsStatus> ReadAsync(IRemoteCommandRunner runner, CancellationToken cancellationToken = default)
    {
        await runner.RunAsync("true", cancellationToken: cancellationToken).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        await runner.RunAsync("true", cancellationToken: cancellationToken).ConfigureAwait(false);
        var latency = watch.Elapsed;
        var result = await runner.RunAsync(Command, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Parse(result.Output) with { Latency = latency };
    }

    public static VpsStatus Parse(string output)
    {
        var status = new VpsStatus();
        var servers = new List<VpsFolderUsage>();
        var folders = new List<VpsFolderUsage>();
        var java = new List<VpsFolderUsage>();
        var bridges = new List<VpsBridgeUnit>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var equals = line.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var key = line[..equals];
            var value = line[(equals + 1)..].Trim();
            switch (key)
            {
                case "uptime" when Number(value) is { } seconds:
                    status = status with { Uptime = TimeSpan.FromSeconds(seconds) };
                    break;
                case "load" when Number(value) is { } load:
                    status = status with { Load = load };
                    break;
                case "cpus" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var cpus):
                    status = status with { Cpus = cpus };
                    break;
                case "mem_MemTotal":
                    status = status with { MemoryTotalBytes = Kilobytes(value) };
                    break;
                case "mem_MemAvailable":
                    status = status with { MemoryAvailableBytes = Kilobytes(value) };
                    break;
                case "disk" when value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var total, var used, var free]:
                    status = status with { DiskTotalBytes = Kilobytes(total), DiskUsedBytes = Kilobytes(used), DiskFreeBytes = Kilobytes(free) };
                    break;
                case "server" when Usage(value) is { } server:
                    servers.Add(server);
                    break;
                case "folder" when Usage(value) is { } folder:
                    folders.Add(folder);
                    break;
                case "java" when Usage(value) is { } runtime:
                    java.Add(runtime);
                    break;
                case "bridge" when value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var unit, var active, ..]:
                    bridges.Add(new VpsBridgeUnit(unit, active == "active"));
                    break;
                case "bridgeproc":
                    status = status with { BridgeProcessRunning = int.TryParse(value, CultureInfo.InvariantCulture, out var count) && count > 0 };
                    break;
            }
        }

        return status with
        {
            Servers = [.. servers.OrderByDescending(s => s.Bytes)],
            Folders = [.. folders.OrderByDescending(f => f.Bytes)],
            Java = [.. java.OrderBy(j => j.Name, StringComparer.Ordinal)],
            BridgeUnits = bridges,
        };
    }

    /// <summary>
    /// The server folders on the VPS with the name of the server in this WaNut that uses each, keyed by server id.
    /// Folders no server points at come back as orphans.
    /// </summary>
    public static IReadOnlyList<VpsServerEntry> ServerEntries(VpsStatus status, IReadOnlyDictionary<string, string> serverNames) =>
        [.. status.Servers.Select(s => new VpsServerEntry(s.Name, s.Bytes, serverNames.GetValueOrDefault(s.Name)))];

    /// <summary>"12 name": du's size in KB, a space, then a file name that may itself contain spaces.</summary>
    private static VpsFolderUsage? Usage(string value)
    {
        var space = value.IndexOf(' ');
        if (space > 0 && space < value.Length - 1 && long.TryParse(value[..space], NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return new VpsFolderUsage(value[(space + 1)..], Kilobytes(value[..space]));
        }

        // du couldn't read the folder: it still exists, its size is unknown.
        return value.Length == 0 ? null : new VpsFolderUsage(value, 0);
    }

    private static double? Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static long Kilobytes(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : 0;
}
