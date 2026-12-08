using System.Diagnostics;
using WaNut.Core.Remote.Manage;
using WaNut.Core.Tests.Hotplug;

namespace WaNut.Core.Tests.Remote.Manage;

/// <summary>Runs the real scan, clean-up and restore commands on this machine's sh against a made-up home folder.</summary>
[Trait("Category", "Ssh")]
public sealed class VpsCleanupShTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "wanut-clean-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "wanut-outside-" + Guid.NewGuid().ToString("N"));
    private readonly HomeRunner _sh;

    public VpsCleanupShTests()
    {
        _sh = new HomeRunner(_home);
        Directory.CreateDirectory(Path.Combine(_outside, "keep"));
        File.WriteAllText(Path.Combine(_outside, "keep", "precious.txt"), "x");
        Make("wanut/servers/mine/world");
        Make("wanut/servers/orphan/world");
        Make("wanut/java/java-17/bin");
        Make("wanut/java/java-21/bin");
        Directory.CreateSymbolicLink(Path.Combine(_home, "wanut", "servers", "linked"), _outside);
        Directory.CreateSymbolicLink(Path.Combine(_home, "wanut", "java", "java-8"), _outside);
    }

    [Fact]
    public async Task Scan_ListsFoldersAndSkipsLinks()
    {
        var scan = await VpsCleanup.ScanAsync(_sh);

        Assert.Equal(["mine", "orphan"], scan.Where(e => e.Key == "server").Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["java-17", "java-21"], scan.Where(e => e.Key == "java").Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.All(scan, e => Assert.False(e.InUse));
    }

    [Fact]
    public async Task Execute_OrphanAndJava_MovesOrphanToTrashAndDeletesJava()
    {
        var scan = await VpsCleanup.ScanAsync(_sh);
        var plan = VpsCleanup.Plan(scan, [new VpsKnownServer("mine", 21, false)], DateTime.UtcNow);

        var result = await VpsCleanup.ExecuteAsync(_sh, plan);

        Assert.Equal(new VpsCleanupResult(2, 0, plan.Single(i => i.Kind == VpsCleanupKind.UnusedJava).Bytes), result);
        Assert.False(Directory.Exists(Path.Combine(_home, "wanut", "servers", "orphan")));
        Assert.False(Directory.Exists(Path.Combine(_home, "wanut", "java", "java-17")));
        Assert.True(Directory.Exists(Path.Combine(_home, "wanut", "java", "java-21")));
        var trashed = Assert.Single(VpsCleanup.Trash(await VpsCleanup.ScanAsync(_sh), DateTime.UtcNow));
        Assert.Equal("orphan", trashed.OriginalName);
        Assert.True(Directory.Exists(Path.Combine(_home, "wanut", "trash", trashed.Name, "world")));

        Assert.True(await VpsCleanup.RestoreAsync(_sh, trashed));
        Assert.True(Directory.Exists(Path.Combine(_home, "wanut", "servers", "orphan", "world")));
    }

    [Fact]
    public async Task Execute_LinkedTarget_SkippedAndOutsideKept()
    {
        var items = new[]
        {
            new VpsCleanupItem(VpsCleanupKind.OrphanServer, "linked", 0, true),
            new VpsCleanupItem(VpsCleanupKind.UnusedJava, "java-8", 0, true),
            new VpsCleanupItem(VpsCleanupKind.UnusedJava, "java-99", 0, true),
        };

        var result = await VpsCleanup.ExecuteAsync(_sh, items);

        Assert.Equal(new VpsCleanupResult(0, 3, 0), result);
        Assert.True(File.Exists(Path.Combine(_outside, "keep", "precious.txt")));
        Assert.True(Directory.Exists(Path.Combine(_home, "wanut", "servers", "linked")));
    }

    [Fact]
    public async Task Execute_FolderInUse_Skipped()
    {
        var folder = Path.Combine(_home, "wanut", "servers", "orphan");
        using var process = Process.Start(new ProcessStartInfo("sleep", "30") { WorkingDirectory = folder })!;
        try
        {
            var scan = await VpsCleanup.ScanAsync(_sh);
            Assert.True(scan.Single(e => e.Key == "server" && e.Name == "orphan").InUse);

            var result = await VpsCleanup.ExecuteAsync(_sh, [new VpsCleanupItem(VpsCleanupKind.OrphanServer, "orphan", 0, true)]);

            Assert.Equal(new VpsCleanupResult(0, 1, 0), result);
            Assert.True(Directory.Exists(folder));
        }
        finally
        {
            process.Kill();
        }
    }

    [Fact]
    public async Task Restore_NameTakenAgain_Refused()
    {
        var name = VpsCleanup.TrashName("mine", 1);
        Make($"wanut/trash/{name}");

        Assert.False(await VpsCleanup.RestoreAsync(_sh, new VpsTrashEntry(name, "mine", DateTime.UtcNow, 0)));
        Assert.True(Directory.Exists(Path.Combine(_home, "wanut", "trash", name)));
    }

    public void Dispose()
    {
        Directory.Delete(_home, true);
        Directory.Delete(_outside, true);
    }

    private void Make(string relative) => Directory.CreateDirectory(Path.Combine(_home, relative));

    /// <summary>Runs each command with HOME pointing at the made-up home folder.</summary>
    private sealed class HomeRunner(string home) : WaNut.Core.Remote.Files.IRemoteCommandRunner
    {
        private readonly LocalShRunner _sh = new();

        public Task<WaNut.Core.Remote.Files.RemoteCommandResult> RunAsync(string command, string? input = null, CancellationToken cancellationToken = default) =>
            _sh.RunAsync($"HOME={home} {command}", input, cancellationToken);
    }
}
