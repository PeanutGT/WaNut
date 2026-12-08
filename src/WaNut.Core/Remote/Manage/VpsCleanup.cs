using System.Globalization;
using System.Text.RegularExpressions;
using WaNut.Core.Remote.Files;
using WaNut.Core.Remote.Run;

namespace WaNut.Core.Remote.Manage;

/// <summary>
/// The VPS-level clean-up: finds what WaNut left in ~/wanut that nothing uses any more, and removes what the person
/// ticked. Only names WaNut itself would make are touched, links are never followed or removed, and each item is checked
/// again on the VPS (still there, not a link, not in use) right before it goes. Orphan server folders go to
/// ~/wanut/trash first.
/// </summary>
public static partial class VpsCleanup
{
    /// <summary>Days a folder stays in ~/wanut/trash before it is deleted.</summary>
    public const int TrashDays = 7;

    public const string TrashFolder = "wanut/trash";

    /// <summary>A leftover younger than this may belong to an upload or download that is still going.</summary>
    public static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(1);

    private const string TrashMark = ".trash-";

    /// <summary>Exit code of an item command that found its target gone, changed or in use, and so left it alone.</summary>
    private const int Skipped = 3;

    /// <summary>
    /// Shell functions every command starts with. inuse: a process works in or runs from the folder; running: a WaNut
    /// runner or server started there is still alive, or inuse. Contains no single quote.
    /// </summary>
    private const string Prelude =
        "W=\"$HOME/wanut\"; now=$(date +%s); " +
        "inuse() { for l in /proc/[0-9]*/cwd /proc/[0-9]*/exe; do case \"$(readlink \"$l\" 2>/dev/null)\" in \"$1\"|\"$1\"/*) return 0;; esac; done; return 1; }; " +
        "running() { for f in \"$1/.wanut-run/java.pid\" \"$1/.wanut-run/pid\"; do p=$(cat \"$f\" 2>/dev/null) && [ -n \"$p\" ] && kill -0 \"$p\" 2>/dev/null && return 0; done; inuse \"$1\"; }; ";

    /// <summary>Lists the candidates, one "key=age-seconds size-kb in-use name" per line.</summary>
    public const string ScanScript = Prelude +
        "age() { m=$(stat -c %Y \"$1\" 2>/dev/null) || m=$now; echo $((now - m)); }; " +
        "kb() { s=$(du -sk \"$1\" 2>/dev/null | cut -f1); echo \"${s:-0}\"; }; " +
        "line() { echo \"$1=$(age \"$2\") $(kb \"$2\") $3 $(basename \"$2\")\"; }; " +
        "for d in \"$W\"/servers/*/; do d=${d%/}; [ -d \"$d\" ] && [ ! -L \"$d\" ] || continue; b=0; running \"$d\" && b=1; line server \"$d\" $b; " +
        "i=\"$d/.wanut-incoming\"; [ -d \"$i\" ] && [ ! -L \"$i\" ] && echo \"incoming=$(age \"$i\") $(kb \"$i\") $b $(basename \"$d\")\"; done; " +
        "for d in \"$W\"/java/*/; do d=${d%/}; [ -d \"$d\" ] && [ ! -L \"$d\" ] || continue; b=0; inuse \"$d\" && b=1; line java \"$d\" $b; done; " +
        "for f in \"$W\"/java/*.wanut-part; do [ -f \"$f\" ] && [ ! -L \"$f\" ] && line javapart \"$f\" 0; done; " +
        "for d in \"$W\"/packhost/*/; do d=${d%/}; [ -d \"$d\" ] && [ ! -L \"$d\" ] || continue; b=0; inuse \"$d\" && b=1; line packhost \"$d\" $b; done; " +
        "for d in \"$W\"/trash/*; do [ -e \"$d\" ] && [ ! -L \"$d\" ] && line trash \"$d\" 0; done; true";

    public static string ScanCommand => "sh -c " + RemoteShell.Quote(ScanScript);

    public static async Task<IReadOnlyList<VpsScanEntry>> ScanAsync(IRemoteCommandRunner runner, CancellationToken cancellationToken = default)
    {
        var result = await runner.RunAsync(ScanCommand, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseScan(result.Output);
    }

    public static IReadOnlyList<VpsScanEntry> ParseScan(string output)
    {
        var entries = new List<VpsScanEntry>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var equals = line.IndexOf('=');
            if (equals <= 0 || line[(equals + 1)..].Split(' ', 4) is not [var age, var kb, var inUse, var name]
                || !long.TryParse(age, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds)
                || !long.TryParse(kb, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                || !IsSafeName(name))
            {
                continue;
            }

            entries.Add(new VpsScanEntry(line[..equals], name, TimeSpan.FromSeconds(Math.Max(seconds, 0)), size * 1024, inUse == "1"));
        }

        return entries;
    }

    /// <summary>
    /// What can go. Orphan folders and Java wait for a tick; leftovers and expired trash start ticked. Nothing in use is
    /// offered, and neither is anything of a server WaNut is busy with right now.
    /// </summary>
    public static IReadOnlyList<VpsCleanupItem> Plan(IReadOnlyList<VpsScanEntry> scan, IReadOnlyList<VpsKnownServer> known, DateTime nowUtc)
    {
        var knownIds = known.Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
        var busyIds = known.Where(k => k.IsBusy).Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
        var servers = scan.Where(e => e.Key == "server").ToList();
        var runningIds = servers.Where(s => s.InUse).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var orphans = servers.Where(s => !knownIds.Contains(s.Name)).ToList();
        var neededJava = known.Select(k => k.JavaMajor).ToHashSet();

        var items = new List<VpsCleanupItem>();
        items.AddRange(orphans.Where(s => !s.InUse)
            .Select(s => new VpsCleanupItem(VpsCleanupKind.OrphanServer, s.Name, s.Bytes, false)));

        // Another PC's server may need a Java here, so with orphans around nothing is ticked for the person.
        items.AddRange(scan.Where(e => e.Key == "java" && !e.InUse && JavaMajor(e.Name) is { } major && !neededJava.Contains(major))
            .Select(e => new VpsCleanupItem(VpsCleanupKind.UnusedJava, e.Name, e.Bytes, orphans.Count == 0)));

        items.AddRange(scan.Where(e => e.Key == "incoming" && !e.InUse && e.Age > LeftoverAge && !busyIds.Contains(e.Name))
            .Select(e => new VpsCleanupItem(VpsCleanupKind.StaleUpload, e.Name, e.Bytes, true)));

        items.AddRange(scan.Where(e => e.Key == "javapart" && e.Age > LeftoverAge)
            .Select(e => new VpsCleanupItem(VpsCleanupKind.JavaDownloadPart, e.Name, e.Bytes, true)));

        items.AddRange(scan.Where(e => e.Key == "packhost" && !e.InUse && e.Age > LeftoverAge
                && !runningIds.Contains(e.Name) && !busyIds.Contains(e.Name))
            .Select(e => new VpsCleanupItem(VpsCleanupKind.PackHost, e.Name, e.Bytes, true)));

        items.AddRange(Trash(scan, nowUtc).Where(t => t.PurgeAtUtc <= nowUtc)
            .Select(t => new VpsCleanupItem(VpsCleanupKind.ExpiredTrash, t.Name, t.Bytes, true)));

        return [.. items.OrderBy(i => i.Kind).ThenByDescending(i => i.Bytes)];
    }

    /// <summary>What waits in ~/wanut/trash, newest first. Something without WaNut's time mark counts from its last change.</summary>
    public static IReadOnlyList<VpsTrashEntry> Trash(IReadOnlyList<VpsScanEntry> scan, DateTime nowUtc) =>
        [.. scan.Where(e => e.Key == "trash").Select(e => ToTrashEntry(e, nowUtc)).OrderByDescending(t => t.TrashedAtUtc)];

    /// <summary>The time mark is the UNIX time the VPS had when the folder moved.</summary>
    public static string TrashName(string serverFolder, long unixSeconds) => $"{serverFolder}{TrashMark}{unixSeconds}";

    public static string RelativePath(VpsCleanupKind kind, string name) => kind switch
    {
        VpsCleanupKind.OrphanServer => $"wanut/servers/{name}",
        VpsCleanupKind.UnusedJava or VpsCleanupKind.JavaDownloadPart => $"wanut/java/{name}",
        VpsCleanupKind.StaleUpload => $"wanut/servers/{name}/{Sync.TarCommands.StageFolder}",
        VpsCleanupKind.PackHost => $"wanut/packhost/{name}",
        VpsCleanupKind.ExpiredTrash => $"{TrashFolder}/{name}",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// The sh command for one item. It exits with 3 (and changes nothing) when the target is gone, became a link, or a
    /// process uses it; an orphan server folder is moved into the trash, everything else is deleted.
    /// </summary>
    /// <exception cref="ArgumentException">The name is not one WaNut makes.</exception>
    public static string ItemCommand(VpsCleanupItem item)
    {
        RequireSafeName(item.Name);
        var path = "\"$HOME\"/" + item.RelativePath;
        var guard = item.Kind == VpsCleanupKind.StaleUpload
            ? $"s=\"$HOME\"/wanut/servers/{item.Name}; [ -d \"$s\" ] && [ ! -L \"$s\" ] || exit {Skipped}; running \"$s\" && exit {Skipped}; "
            : string.Empty;
        var check = $"t={path}; [ -e \"$t\" ] && [ ! -L \"$t\" ] || exit {Skipped}; ";
        var inUse = item.Kind == VpsCleanupKind.OrphanServer ? "running \"$t\"" : "inuse \"$t\"";
        var act = item.Kind == VpsCleanupKind.OrphanServer
            ? $"mkdir -p \"$W/trash\" && [ ! -L \"$W/trash\" ] || exit 1; mv -- \"$t\" \"$W/trash/{item.Name}{TrashMark}$now\""
            : "rm -rf -- \"$t\"";
        return "sh -c " + RemoteShell.Quote(Prelude + guard + check + $"{inUse} && exit {Skipped}; " + act);
    }

    /// <summary>Puts a trashed folder back in ~/wanut/servers; exits with 3 when it is gone or the name is taken again.</summary>
    /// <exception cref="ArgumentException">A name is not one WaNut makes.</exception>
    public static string RestoreCommand(VpsTrashEntry entry)
    {
        RequireSafeName(entry.Name);
        RequireSafeName(entry.OriginalName);
        return "sh -c " + RemoteShell.Quote(Prelude +
            $"s=\"$W/trash/{entry.Name}\"; d=\"$W/servers/{entry.OriginalName}\"; " +
            $"[ -d \"$s\" ] && [ ! -L \"$s\" ] && [ ! -e \"$d\" ] && [ ! -L \"$d\" ] || exit {Skipped}; " +
            "mkdir -p \"$W/servers\" && mv -- \"$s\" \"$d\"");
    }

    /// <summary>Runs <paramref name="items"/> one by one; one that is skipped or fails doesn't stop the rest.</summary>
    public static async Task<VpsCleanupResult> ExecuteAsync(IRemoteCommandRunner runner, IEnumerable<VpsCleanupItem> items, CancellationToken cancellationToken = default)
    {
        int done = 0, skipped = 0;
        long freed = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await runner.RunAsync(ItemCommand(item), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.ExitStatus == 0)
            {
                done++;
                freed += item.Kind == VpsCleanupKind.OrphanServer ? 0 : item.Bytes;
            }
            else
            {
                skipped++;
            }
        }

        return new VpsCleanupResult(done, skipped, freed);
    }

    /// <summary>True when the folder is back in ~/wanut/servers.</summary>
    public static async Task<bool> RestoreAsync(IRemoteCommandRunner runner, VpsTrashEntry entry, CancellationToken cancellationToken = default)
    {
        var result = await runner.RunAsync(RestoreCommand(entry), cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ExitStatus == 0;
    }

    /// <summary>
    /// Folder and file names WaNut makes: ids, java-21, *.wanut-part, *.trash-123. Nothing with a slash, a space, a
    /// quote or a leading dot, so a name can never step out of its folder or out of the command.
    /// </summary>
    public static bool IsSafeName(string name) => SafeName().IsMatch(name);

    private static void RequireSafeName(string name)
    {
        if (!IsSafeName(name))
        {
            throw new ArgumentException($"Not a name WaNut makes: {name}", nameof(name));
        }
    }

    private static VpsTrashEntry ToTrashEntry(VpsScanEntry e, DateTime nowUtc)
    {
        var mark = e.Name.LastIndexOf(TrashMark, StringComparison.Ordinal);
        if (mark > 0 && long.TryParse(e.Name[(mark + TrashMark.Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out var unix))
        {
            return new VpsTrashEntry(e.Name, e.Name[..mark], DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime, e.Bytes);
        }

        return new VpsTrashEntry(e.Name, e.Name, nowUtc - e.Age, e.Bytes);
    }

    private static int? JavaMajor(string name) =>
        name.StartsWith("java-", StringComparison.Ordinal)
        && int.TryParse(name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : null;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex SafeName();
}
