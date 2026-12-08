using System.Formats.Tar;
using System.IO.Compression;
using WaNut.Core.Remote;
using WaNut.Core.Remote.Files;
using WaNut.Core.Remote.Run;
using WaNut.Core.Storage;
using WaNut.Core.Tests.TestSupport;

namespace WaNut.Core.Tests.Remote.Files;

/// <summary>
/// Through a real SSH server. Needs WANUT_TEST_SSH_HOST, WANUT_TEST_SSH_USER and WANUT_TEST_SSH_KEY (a private key
/// file), plus WANUT_TEST_SSH_PORT when it isn't 22. Run with --filter Category=Ssh; CI skips it.
/// </summary>
[Trait("Category", "Ssh")]
public sealed class RemoteVpsAdapterSshTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly string _root = $"wanut-test/{Guid.NewGuid():N}";
    private VpsSession _session = null!;

    public async Task InitializeAsync()
    {
        var connector = new VpsConnector(new SecretStore(new LauncherPaths(_dir.Path), new FakeProtector()));
        var profile = new VpsProfile
        {
            Name = "test",
            Host = Need("WANUT_TEST_SSH_HOST"),
            Port = int.TryParse(Environment.GetEnvironmentVariable("WANUT_TEST_SSH_PORT"), out var p) ? p : 22,
            User = Need("WANUT_TEST_SSH_USER"),
            Login = VpsLogin.KeyFile,
            KeyFile = Need("WANUT_TEST_SSH_KEY"),
        };

        // The first connection asks the user to confirm the host key; the test confirms it.
        var asked = await Assert.ThrowsAsync<HostKeyException>(() => connector.ConnectAsync(profile));
        _session = new VpsSession(connector, profile with { HostKey = asked.Fingerprint });
        await _session.RunAsync($"mkdir -p {RemoteShell.Home(_root)}");
    }

    public async Task DisposeAsync()
    {
        await _session.RunAsync($"rm -rf {RemoteShell.Home("wanut-test")}");
        await _session.DisposeAsync();
        _dir.Dispose();
    }

    [Fact]
    public async Task OpenAsync_HomeFolder_Refused()
    {
        var e = await Assert.ThrowsAsync<WorkspaceRootException>(() => RemoteVpsAdapter.OpenAsync(_session, string.Empty));

        Assert.Equal(WorkspaceRootProblem.HomeFolder, e.Problem);
    }

    [Fact]
    public async Task OpenAsync_SystemFolder_Refused()
    {
        var e = await Assert.ThrowsAsync<WorkspaceRootException>(() => RemoteVpsAdapter.OpenAsync(_session, "/etc"));

        Assert.Equal(WorkspaceRootProblem.SystemFolder, e.Problem);
    }

    [Fact]
    public async Task OpenAsync_MissingFolder_ThrowsDirectoryNotFound() =>
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => RemoteVpsAdapter.OpenAsync(_session, _root + "/nope"));

    [Fact]
    public async Task OpenAsync_LinkToHome_RefusedByRealPath()
    {
        await _session.RunAsync($"ln -s \"$HOME\" {RemoteShell.Home(_root + "/home-link")}");

        var e = await Assert.ThrowsAsync<WorkspaceRootException>(() => RemoteVpsAdapter.OpenAsync(_session, _root + "/home-link"));

        Assert.Equal(WorkspaceRootProblem.HomeFolder, e.Problem);
    }

    [Fact]
    public async Task WriteThenList_ListsLikeLocalAdapter()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "motd=héllo");
        await files.WriteAllTextAsync("world/region/r.0.0.mca", "r");
        await files.WriteAllTextAsync("logs/latest.log", "log");
        await files.WriteAllTextAsync("Banner.txt", "b");

        var all = await files.ListDirectoryAsync(string.Empty, recursive: true);
        var top = await files.ListDirectoryAsync(string.Empty);
        var world = await files.ListDirectoryAsync("world", recursive: true);

        Assert.True(files.IsRemote);
        Assert.StartsWith("/", files.WorkspaceRoot);
        Assert.Equal(["logs", "logs/latest.log", "world", "world/region", "world/region/r.0.0.mca", "Banner.txt", "server.properties"], all.Select(n => n.Path));
        Assert.Equal(["logs", "world", "Banner.txt", "server.properties"], top.Select(n => n.Path));
        Assert.Equal(["world/region", "world/region/r.0.0.mca"], world.Select(n => n.Path));
        Assert.Equal(McFileCategory.WorldData, world[1].Category);
        Assert.Equal(11, all.Single(n => n.Path == "server.properties").SizeBytes);
        Assert.Equal("motd=héllo", await files.ReadAllTextAsync("server.properties"));
        Assert.True(await files.ExistsAsync("world/region"));
        Assert.False(await files.ExistsAsync("nope"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => files.ListDirectoryAsync("nope"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.ReadAllTextAsync("nope.txt"));
    }

    [Fact]
    public async Task UploadThenDownload_RoundTripsWithProgress()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        var local = Path.Combine(_dir.Path, "big.bin");
        var bytes = new byte[300_000];
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(local, bytes);
        var reported = new List<double>();
        var progress = new SyncProgress(reported.Add);

        await files.UploadFileAsync(local, "mods/big.jar", progress);
        var back = Path.Combine(_dir.Path, "back/big.jar");
        await files.DownloadFileAsync("mods/big.jar", back, progress);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(back));
        Assert.Equal(1, reported[^1]);
        Assert.False(File.Exists(back + ".wanut-part"));
    }

    [Fact]
    public async Task DeleteBatchAsync_NoServerFiles_RefusedAndKeepsFiles()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("notes.txt", "keep");

        var e = await Assert.ThrowsAsync<WorkspaceRootException>(() => files.DeleteBatchAsync(["notes.txt"]));

        Assert.Equal(WorkspaceRootProblem.NoServerFiles, e.Problem);
        Assert.True(await files.ExistsAsync("notes.txt"));
    }

    [Fact]
    public async Task DeleteBatchAsync_ServerFolder_DeletesAndSkipsMissing()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("eula.txt", "eula=true");
        await files.WriteAllTextAsync("logs/old.log.gz", "x");
        await files.WriteAllTextAsync("logs/latest.log", "x");
        await files.WriteAllTextAsync("crash-reports/a.txt", "x");

        await files.DeleteBatchAsync(["logs/old.log.gz", "crash-reports", "gone/never.txt", "-rf"]);

        Assert.False(await files.ExistsAsync("logs/old.log.gz"));
        Assert.False(await files.ExistsAsync("crash-reports"));
        Assert.True(await files.ExistsAsync("logs/latest.log"));
        await Assert.ThrowsAsync<ArgumentException>(() => files.DeleteBatchAsync(["."]));
        await Assert.ThrowsAsync<ArgumentException>(() => files.DeleteBatchAsync(["../x"]));
    }

    [Fact]
    public async Task DeleteBatchAsync_ThroughLinkOutOfFolder_RefusesWholeBatch()
    {
        var outside = _root + "-outside";
        await _session.RunAsync($"mkdir -p {RemoteShell.Home(outside)} && echo keep > {RemoteShell.Home(outside + "/precious.txt")} && ln -s \"$HOME\"/{RemoteShell.Quote(outside)} {RemoteShell.Home(_root + "/escape")}");
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "x");
        await files.WriteAllTextAsync("logs/a.log", "x");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => files.DeleteBatchAsync(["logs/a.log", "escape/precious.txt"]));
        Assert.True(await files.ExistsAsync("logs/a.log"));
        var stillThere = await _session.RunAsync($"cat {RemoteShell.Home(outside + "/precious.txt")}");
        Assert.Equal("keep\n", stillThere.Output);

        // The link itself is inside the folder: deleting it removes the link, not what it points to.
        await files.DeleteBatchAsync(["escape"]);
        Assert.False(await files.ExistsAsync("escape"));
        Assert.Equal("keep\n", (await _session.RunAsync($"cat {RemoteShell.Home(outside + "/precious.txt")}")).Output);
    }

    [Fact]
    public async Task ShellSensitiveNames_StayLiteral()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        const string name = "a $(touch pwned); `touch pwned2` 'q' \"d\" * x.txt";
        await files.WriteAllTextAsync("server.properties", "x");
        await files.WriteAllTextAsync(name, "x");

        Assert.Contains(await files.ListDirectoryAsync(string.Empty), n => n.Name == name);
        await files.DeleteBatchAsync([name]);
        var archive = await files.CreateArchiveAsync(["server.properties"], "backups/it's $(x).tar.gz");

        Assert.False(await files.ExistsAsync(name));
        Assert.True(await files.ExistsAsync(archive));
        Assert.False(await files.ExistsAsync("pwned"));
        Assert.False(await files.ExistsAsync("pwned2"));
    }

    [Fact]
    public async Task CreateArchiveAsync_PacksTargetsOnTheVps()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("world/level.dat", "level");
        await files.WriteAllTextAsync("world_nether/DIM-1/r.mca", "nether");
        await files.WriteAllTextAsync("server.properties", "x");

        var archive = await files.CreateArchiveAsync(["world", "world_nether"], "backups/world.tar.gz");
        var local = Path.Combine(_dir.Path, "world.tar.gz");
        await files.DownloadFileAsync(archive, local);

        Assert.Equal("backups/world.tar.gz", archive);
        Assert.Equal(["world/level.dat", "world_nether/DIM-1/r.mca"], ReadTarFiles(local));
        Assert.DoesNotContain(await files.ListDirectoryAsync(string.Empty), n => n.Name.StartsWith(".wanut-", StringComparison.Ordinal));
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.CreateArchiveAsync(["missing"], "backups/x.tar.gz"));
    }

    [Fact]
    public async Task FileOrganizer_OverSsh_DeletesAndPacksButKeepsTheWorld()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "level-name=world\n");
        await files.WriteAllTextAsync("world/region/r.0.0.mca", "live");
        await files.WriteAllTextAsync("logs/2026-01-01-1.log.gz", "old");
        await files.WriteAllTextAsync("logs/latest.log", "now");
        await files.WriteAllTextAsync("mods/a.jar.disabled", "mod");
        await files.WriteAllTextAsync("world_backup/region/r.0.0.mca", "copy");
        await _session.RunAsync($"touch -d '2026-01-01' {RemoteShell.Home(_root + "/logs/2026-01-01-1.log.gz")} {RemoteShell.Home(_root + "/logs/latest.log")}");
        var organizer = new Core.Workspace.FileOrganizer(files, TimeProvider.System);

        var plan = await organizer.EvaluateAsync(new Core.Workspace.CleanupRules());
        var result = await organizer.ExecutePlanAsync(plan.Items);

        Assert.Equal(["logs/2026-01-01-1.log.gz", "mods/a.jar.disabled", "world_backup"], plan.Items.Select(i => i.Path).Order(StringComparer.Ordinal));
        Assert.Equal((2, 1), (result.Deleted, result.Archived));
        var left = (await files.ListDirectoryAsync(string.Empty, true)).Select(n => n.Path).ToList();
        Assert.Contains("world/region/r.0.0.mca", left);
        Assert.Contains("logs/latest.log", left);
        Assert.Contains("backups/world_backup.tar.gz", left);
        Assert.DoesNotContain("world_backup", left);
        Assert.DoesNotContain("mods/a.jar.disabled", left);
    }

    [Fact]
    public async Task MoveAsync_RenamesAndNeverReplaces()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("mods/a.jar", "a");
        await files.WriteAllTextAsync("mods/b.jar", "b");

        await files.MoveAsync("mods/a.jar", "mods-disabled/it's $(x).jar");

        Assert.False(await files.ExistsAsync("mods/a.jar"));
        Assert.Equal("a", await files.ReadAllTextAsync("mods-disabled/it's $(x).jar"));
        await Assert.ThrowsAsync<IOException>(() => files.MoveAsync("mods/b.jar", "mods-disabled/it's $(x).jar"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.MoveAsync("mods/missing.jar", "mods/c.jar"));
        Assert.Equal("b", await files.ReadAllTextAsync("mods/b.jar"));
    }

    [Fact]
    public async Task MoveAsync_Folder_MovesWithContentsAndNeverReplaces()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("world/DIM-1/region/r.mca", "n");
        await files.WriteAllTextAsync("taken/x.txt", "x");

        await files.MoveAsync("world/DIM-1", "world_nether/DIM-1");

        Assert.False(await files.ExistsAsync("world/DIM-1"));
        Assert.Equal("n", await files.ReadAllTextAsync("world_nether/DIM-1/region/r.mca"));
        await Assert.ThrowsAsync<IOException>(() => files.MoveAsync("world_nether/DIM-1", "taken"));
        Assert.Equal("x", await files.ReadAllTextAsync("taken/x.txt"));
    }

    [Fact]
    public async Task DeleteServerFolderAsync_DeletesOnlyThatFolder()
    {
        var server = $"{_root}/servers/my-server";
        var sibling = $"{_root}/servers/other";
        await _session.RunAsync($"mkdir -p {RemoteShell.Home(server + "/world")} {RemoteShell.Home(sibling)} && touch {RemoteShell.Home(server + "/server.properties")} {RemoteShell.Home(sibling + "/server.properties")}");
        var outside = $"{_root}/outside";
        await _session.RunAsync($"mkdir -p {RemoteShell.Home(outside)} && touch {RemoteShell.Home(outside + "/keep.txt")} && ln -s \"$HOME\"/{RemoteShell.Quote(outside)} {RemoteShell.Home(server + "/link")}");
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, server);

        await files.DeleteServerFolderAsync("my-server", "wanut-test-my-server.service");

        var left = await _session.RunAsync($"ls -A {RemoteShell.Home(_root + "/servers")}; ls {RemoteShell.Home(outside)}");
        Assert.Equal("other\nkeep.txt\n", left.Output);
    }

    [Fact]
    public async Task DeleteServerFolderAsync_OtherNameOrNoServerFiles_RefusedAndKeepsFiles()
    {
        var server = $"{_root}/servers/my-server";
        await _session.RunAsync($"mkdir -p {RemoteShell.Home(server)} && touch {RemoteShell.Home(server + "/notes.txt")}");
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, server);

        await Assert.ThrowsAsync<WorkspaceRootException>(() => files.DeleteServerFolderAsync("other-server", null));
        await Assert.ThrowsAsync<WorkspaceRootException>(() => files.DeleteServerFolderAsync("my-server", null));
        await Assert.ThrowsAsync<ArgumentException>(() => files.DeleteServerFolderAsync("my-server", "x; rm -rf ~"));

        Assert.True(await files.ExistsAsync("notes.txt"));
    }

    [Fact]
    public async Task ImportThenExport_OnVps_SwapsWorldAndDownloadsIt()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "level-name=world\nonline-mode=false\n");
        await files.WriteAllTextAsync("world/level.dat", "old");
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 29, 9, 30, 0, TimeSpan.Zero));
        var backups = new Core.Backups.BackupStore(clock);
        var source = WorldFixture.Create(Path.Combine(_dir.Path, "saves", "Island"), "Island");
        var importer = new Core.Worlds.WorldImporter(backups, new Core.Players.MojangProfiles(new HttpClient()), clock);

        var result = await importer.ImportAsync(files, new Core.Worlds.WorldImportRequest(Core.Worlds.WorldScanner.FromFolder(source), Core.Instances.ServerType.Paper, "1.21.1", null, false));
        var zip = Path.Combine(_dir.Path, "out.zip");
        await new Core.Worlds.WorldExporter(backups, clock).ExportAsync(files, new Core.Worlds.WorldExportRequest(null, Core.Worlds.ExportTarget.Zip, zip, "Island", null));

        Assert.Equal(Core.Backups.BackupReason.Import, result.SafetyBackup!.Reason);
        Assert.Equal(["backups/" + result.SafetyBackup.FileName], (await files.ListDirectoryAsync("backups")).Select(n => n.Path));
        Assert.True(await files.ExistsAsync("world/region/r.0.0.mca"));
        using var archive = ZipFile.OpenRead(zip);
        Assert.Contains(archive.Entries, e => e.FullName == "Island/level.dat");
    }

    [Fact]
    public async Task MirrorPullThenPush_OnVps_CopiesOnlyThePacks()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "level-name=world\n");
        await files.WriteAllTextAsync("world/datapacks/vps.zip", "v");
        await files.WriteAllTextAsync("world/region/r.0.0.mca", "region");
        var local = Path.Combine(_dir.Path, "pc");

        await Core.Packs.PackLibrary.PullAsync(files, local);
        File.Move(Path.Combine(local, "world", "datapacks", "vps.zip"), Path.Combine(local, "world", "datapacks", "renamed.zip"));
        await Core.Packs.PackLibrary.PushAsync(files, local);

        Assert.False(File.Exists(Path.Combine(local, "world", "region", "r.0.0.mca")));
        Assert.Equal(["world/datapacks/renamed.zip"], (await files.ListDirectoryAsync("world/datapacks")).Select(n => n.Path));
        Assert.Equal("region", await files.ReadAllTextAsync("world/region/r.0.0.mca"));
    }

    [Fact]
    public async Task MoveAsync_ThroughLinkOutOfFolder_Refused()
    {
        var outside = $"wanut-test/outside-{Guid.NewGuid():N}";
        await _session.RunAsync($"mkdir -p {RemoteShell.Home(outside)} && ln -s \"$HOME\"/{RemoteShell.Quote(outside)} {RemoteShell.Home(_root + "/out")}");
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("mods/a.jar", "a");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => files.MoveAsync("mods/a.jar", "out/a.jar"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => files.MoveAsync("mods/a.jar", "out/new/deeper/a.jar"));

        Assert.True(await files.ExistsAsync("mods/a.jar"));
        var left = await _session.RunAsync($"ls -A {RemoteShell.Home(outside)}");
        Assert.Equal(string.Empty, left.Output);
    }

    [Fact]
    public async Task HashSha512Async_MatchesLocalHashesInOrder()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("mods/b.jar", "bee");
        await files.WriteAllTextAsync("mods/a b.jar", "a");

        var hashes = await files.HashSha512Async(["mods/b.jar", "mods/a b.jar"]);

        Assert.Equal([Sha512("bee"), Sha512("a")], hashes);
        Assert.Empty(await files.HashSha512Async([]));
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.HashSha512Async(["mods/missing.jar"]));
    }

    [Fact]
    public async Task ModLibrary_OverSsh_ListsAddsAndRemovesOnTheVps()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "x");
        await files.WriteAllTextAsync("mods/by-hand.jar", "hand");
        var platform = Core.Mods.ModPlatform.For(Core.Instances.ServerType.Fabric)!;
        var library = new Core.Mods.ModLibrary(null!, null!);

        var listed = await library.ListInstalledAsync(files, platform);
        await library.RemoveAsync(files, platform, listed.Single());

        Assert.Equal(["by-hand.jar"], listed.Select(m => m.FileName));
        Assert.Empty(await library.ListInstalledAsync(files, platform));
        Assert.Equal("[]", (await files.ReadAllTextAsync(Core.Mods.ModLibrary.RecordsFileName)).Trim());
    }

    [Fact]
    public async Task ServerFolderBackups_OverSsh_CreateRestoreAndCleanUpOnTheVps()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "level-name=it's $(x)\n");
        await files.WriteAllTextAsync("it's $(x)/level.dat", "old");
        await files.WriteAllTextAsync("it's $(x)_nether/DIM-1/r.mca", "old-nether");
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero));
        var backups = new Core.Backups.ServerFolderBackups(new Core.Backups.BackupStore(clock));
        var backup = await backups.CreateAsync(files, Core.Backups.BackupReason.Manual);
        clock.Advance(TimeSpan.FromMinutes(1));
        await files.WriteAllTextAsync("it's $(x)/level.dat", "new");
        await files.DeleteBatchAsync(["it's $(x)_nether"]);
        await files.WriteAllTextAsync("it's $(x)_the_end/DIM1/r.mca", "end only in new");

        var safety = await backups.RestoreAsync(files, backup!);

        Assert.Equal("old", await files.ReadAllTextAsync("it's $(x)/level.dat"));
        Assert.Equal("old-nether", await files.ReadAllTextAsync("it's $(x)_nether/DIM-1/r.mca"));
        Assert.False(await files.ExistsAsync("it's $(x)_the_end"));
        Assert.Equal(Core.Backups.BackupReason.Restore, safety!.Reason);
        Assert.DoesNotContain(await files.ListDirectoryAsync(string.Empty), n => n.Name.StartsWith(".wanut-", StringComparison.Ordinal));

        // Safety copies don't count toward the keep count; a newer manual one pushes the first out.
        clock.Advance(TimeSpan.FromMinutes(1));
        await backups.CreateAsync(files, Core.Backups.BackupReason.Manual);
        var removed = await backups.CleanupAsync(files, new Core.Backups.BackupRules { KeepCount = 1 }, clock.GetUtcNow());
        Assert.Equal([backup!.FilePath], removed.Select(b => b.FilePath));
    }

    [Fact]
    public async Task ServerFolderBackups_OverSsh_DeleteOneBackupOnly()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "level-name=world\n");
        await files.WriteAllTextAsync("world/level.dat", "x");
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var backups = new Core.Backups.ServerFolderBackups(new Core.Backups.BackupStore(clock));
        var first = await backups.CreateAsync(files, Core.Backups.BackupReason.Manual);
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await backups.CreateAsync(files, Core.Backups.BackupReason.Manual);
        await files.WriteAllTextAsync("backups/by-hand.tar.gz", "mine");

        Assert.True(await backups.DeleteAsync(files, first!));
        Assert.False(await backups.DeleteAsync(files, first!));
        Assert.False(await backups.DeleteAsync(files, new Core.Backups.BackupInfo("backups/by-hand.tar.gz", clock.GetUtcNow(), Core.Backups.BackupReason.Manual, 4)));

        Assert.False(await files.ExistsAsync(first!.FilePath));
        Assert.True(await files.ExistsAsync(second!.FilePath));
        Assert.True(await files.ExistsAsync("backups/by-hand.tar.gz"));
        Assert.True(await files.ExistsAsync("world/level.dat"));
    }

    [Fact]
    public async Task ServerFolderBackups_OverSsh_DeleteLinkedBackup_RefusedAndTargetKept()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "level-name=world\n");
        await _session.RunAsync($"mkdir -p /tmp/wanut-outside-{_root.Length} && echo keep > /tmp/wanut-outside-{_root.Length}/f && cd {RemoteShell.Home(_root)} && ln -s /tmp/wanut-outside-{_root.Length} backups");
        var backups = new Core.Backups.ServerFolderBackups(new Core.Backups.BackupStore(new FakeClock(DateTimeOffset.UtcNow)));
        var listed = new Core.Backups.BackupInfo("backups/2026-12-08_09-00-00_manual.tar.gz", DateTimeOffset.UtcNow, Core.Backups.BackupReason.Manual, 1);

        Assert.False(await backups.DeleteAsync(files, listed));

        var check = await _session.RunAsync($"cat /tmp/wanut-outside-{_root.Length}/f; rm -rf /tmp/wanut-outside-{_root.Length}");
        Assert.Contains("keep", check.Output);
    }

    [Fact]
    public async Task ReplaceFoldersFromArchiveAsync_DamagedOrLinkedArchive_LeavesTheWorld()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("server.properties", "x");
        await files.WriteAllTextAsync("world/level.dat", "live");
        await files.WriteAllTextAsync("backups/bad.tar.gz", "not a tar");
        await _session.RunAsync($"cd {RemoteShell.Home(_root)} && mkdir -p t && ln -s /etc t/world && tar -czf backups/link.tar.gz -C t world && rm -rf t");

        await Assert.ThrowsAsync<InvalidDataException>(() => files.ReplaceFoldersFromArchiveAsync("backups/bad.tar.gz", ["world"]));
        await Assert.ThrowsAsync<InvalidDataException>(() => files.ReplaceFoldersFromArchiveAsync("backups/link.tar.gz", ["world"]));
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.ReplaceFoldersFromArchiveAsync("backups/none.tar.gz", ["world"]));
        await Assert.ThrowsAsync<ArgumentException>(() => files.ReplaceFoldersFromArchiveAsync("backups/bad.tar.gz", ["../x"]));

        Assert.Equal("live", await files.ReadAllTextAsync("world/level.dat"));
        Assert.DoesNotContain(await files.ListDirectoryAsync(string.Empty), n => n.Name.StartsWith(".wanut-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplaceFoldersFromArchiveAsync_NoServerFiles_Refused()
    {
        await using var files = await RemoteVpsAdapter.OpenAsync(_session, _root);
        await files.WriteAllTextAsync("world/level.dat", "live");
        var archive = await files.CreateArchiveAsync(["world"], "backups/w.tar.gz");

        var e = await Assert.ThrowsAsync<WorkspaceRootException>(() => files.ReplaceFoldersFromArchiveAsync(archive, ["world"]));

        Assert.Equal(WorkspaceRootProblem.NoServerFiles, e.Problem);
    }

    private static string Sha512(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA512.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task RunAsync_AfterConnectionDrops_ReconnectsOnce()
    {
        // Kills this connection's own sshd process, as a dropped network would.
        try
        {
            await _session.RunAsync("kill -9 $PPID");
        }
        catch (Renci.SshNet.Common.SshException)
        {
            // The command's own channel may go down with the connection.
        }

        var after = await _session.RunAsync("echo back");

        Assert.Equal("back\n", after.Output);
    }

    private static List<string> ReadTarFiles(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var names = new List<string>();
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                names.Add(entry.Name);
            }
        }

        return [.. names.Order(StringComparer.Ordinal)];
    }

    private static string Need(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"{name} isn't set; see this test class's summary.");

    /// <summary>Reports at once, unlike <see cref="Progress{T}"/>, which posts to the thread pool.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
