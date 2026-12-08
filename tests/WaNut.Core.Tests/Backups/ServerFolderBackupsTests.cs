using WaNut.Core.Backups;
using WaNut.Core.Storage;
using WaNut.Core.Tests.TestSupport;

namespace WaNut.Core.Tests.Backups;

/// <summary>Through the local adapter; the VPS side runs the same steps in RemoteVpsAdapterSshTests.</summary>
public sealed class ServerFolderBackupsTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 11, 29, 9, 30, 0, TimeSpan.Zero));
    private readonly ServerFolderBackups _backups;
    private readonly LocalFileSystemAdapter _files;

    public ServerFolderBackupsTests()
    {
        _backups = new ServerFolderBackups(new BackupStore(_clock));
        _files = new LocalFileSystemAdapter(_dir.Path);
    }

    public void Dispose() => _dir.Dispose();

    private async Task WorldAsync(string level, string content)
    {
        await _files.WriteAllTextAsync("server.properties", "level-name=" + level + "\n");
        await _files.WriteAllTextAsync(level + "/level.dat", content);
        await _files.WriteAllTextAsync(level + "_nether/DIM-1/r.mca", content + "-nether");
    }

    [Fact]
    public async Task ResetWorldAsync_BacksUpThenDeletesEveryWorldFolder()
    {
        await WorldAsync("world", "old");
        await _files.WriteAllTextAsync("mods/a.jar", "a");

        var safety = await _backups.ResetWorldAsync(_files);

        Assert.Equal(BackupReason.Reset, safety!.Reason);
        Assert.False(await _files.ExistsAsync("world"));
        Assert.False(await _files.ExistsAsync("world_nether"));
        Assert.True(await _files.ExistsAsync("mods/a.jar"));
        Assert.True(await _files.ExistsAsync(safety.FilePath));
    }

    [Fact]
    public async Task ResetWorldAsync_NoWorld_ReturnsNull()
    {
        await _files.WriteAllTextAsync("server.properties", "level-name=world\n");

        Assert.Null(await _backups.ResetWorldAsync(_files));
    }

    [Fact]
    public async Task CreateAsync_PacksWorldAndExtrasAndLists()
    {
        await WorldAsync("world", "one");
        await _files.WriteAllTextAsync("mods/a.jar", "a");

        var first = await _backups.CreateAsync(_files, BackupReason.ModUpdate, ["mods"]);
        var second = await _backups.CreateAsync(_files, BackupReason.Manual);

        Assert.Equal("backups/2026-11-29_09-30-00_modupdate.tar.gz", first!.FilePath);
        Assert.Equal("backups/2026-11-29_09-30-00_manual.tar.gz", second!.FilePath);
        Assert.Equal(BackupReason.ModUpdate, first.Reason);
        Assert.True(first.SizeBytes > 0);
        Assert.Equal(2, (await _backups.ListAsync(_files)).Count);
    }

    [Fact]
    public async Task DeleteAsync_ListedBackup_RemovesOnlyThatOne()
    {
        await WorldAsync("world", "one");
        var first = await _backups.CreateAsync(_files, BackupReason.ModUpdate);
        var second = await _backups.CreateAsync(_files, BackupReason.Manual);

        Assert.True(await _backups.DeleteAsync(_files, first!));

        Assert.False(await _files.ExistsAsync(first!.FilePath));
        Assert.True(await _files.ExistsAsync(second!.FilePath));
        Assert.True(await _files.ExistsAsync("world/level.dat"));
    }

    [Fact]
    public async Task DeleteAsync_AlreadyGone_ReturnsFalse()
    {
        await WorldAsync("world", "one");
        var backup = await _backups.CreateAsync(_files, BackupReason.Manual);
        await _files.DeleteBatchAsync([backup!.FilePath]);

        Assert.False(await _backups.DeleteAsync(_files, backup));
    }

    [Fact]
    public async Task DeleteAsync_PathNotInBackupsFolder_DeletesNothing()
    {
        await _files.WriteAllTextAsync("server.properties", "level-name=world\n");
        await _files.WriteAllTextAsync("backups/by-hand.tar.gz", "mine");
        await _files.WriteAllTextAsync("2026-11-29_09-30-00_manual.tar.gz", "outside");
        var forged = new BackupInfo("2026-11-29_09-30-00_manual.tar.gz", _clock.GetUtcNow(), BackupReason.Manual, 7);
        var unnamed = new BackupInfo("backups/by-hand.tar.gz", _clock.GetUtcNow(), BackupReason.Manual, 4);

        Assert.False(await _backups.DeleteAsync(_files, forged));
        Assert.False(await _backups.DeleteAsync(_files, unnamed));

        Assert.True(await _files.ExistsAsync("2026-11-29_09-30-00_manual.tar.gz"));
        Assert.True(await _files.ExistsAsync("backups/by-hand.tar.gz"));
    }

    [Fact]
    public async Task CreateAsync_NoWorld_ReturnsNull()
    {
        await _files.WriteAllTextAsync("server.properties", "level-name=world\n");

        Assert.Null(await _backups.CreateAsync(_files, BackupReason.Manual));
        Assert.Empty(await _backups.ListAsync(_files));
    }

    [Fact]
    public async Task CreateAsync_UnsafeLevelName_Refused()
    {
        await _files.WriteAllTextAsync("server.properties", "level-name=../x\n");

        var e = await Assert.ThrowsAsync<BackupException>(() => _backups.CreateAsync(_files, BackupReason.Manual));

        Assert.Equal(BackupProblem.UnsafeWorldName, e.Problem);
    }

    [Fact]
    public async Task RestoreAsync_PutsWorldBackAndKeepsASafetyBackup()
    {
        await WorldAsync("world", "old");
        var backup = await _backups.CreateAsync(_files, BackupReason.Manual);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await WorldAsync("world", "new");
        await _files.WriteAllTextAsync("world/extra.dat", "only in new");

        var safety = await _backups.RestoreAsync(_files, backup!);

        Assert.Equal("old", await _files.ReadAllTextAsync("world/level.dat"));
        Assert.Equal("old-nether", await _files.ReadAllTextAsync("world_nether/DIM-1/r.mca"));
        Assert.False(await _files.ExistsAsync("world/extra.dat"));
        Assert.Equal(BackupReason.Restore, safety!.Reason);
        Assert.DoesNotContain(await _files.ListDirectoryAsync(string.Empty), n => n.Name.StartsWith(".wanut-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestoreAsync_DamagedArchive_LeavesWorld()
    {
        await WorldAsync("world", "live");
        await _files.WriteAllTextAsync("backups/2026-11-01_10-00-00_manual.tar.gz", "not a tar");
        var backup = (await _backups.ListAsync(_files)).Single();

        var e = await Assert.ThrowsAsync<BackupException>(() => _backups.RestoreAsync(_files, backup));

        Assert.Equal(BackupProblem.DamagedBackup, e.Problem);
        Assert.Equal("live", await _files.ReadAllTextAsync("world/level.dat"));
        Assert.DoesNotContain(await _files.ListDirectoryAsync(string.Empty), n => n.Name.StartsWith(".wanut-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CleanupAsync_DeletesPastTheKeepCount()
    {
        await WorldAsync("world", "w");
        for (var i = 0; i < 4; i++)
        {
            await _backups.CreateAsync(_files, BackupReason.Manual);
            _clock.Advance(TimeSpan.FromHours(1));
        }

        var removed = await _backups.CleanupAsync(_files, new BackupRules { KeepCount = 2, MaxAgeDays = 30 }, _clock.GetUtcNow());

        Assert.Equal(2, removed.Count);
        Assert.Equal(["backups/2026-11-29_12-30-00_manual.tar.gz", "backups/2026-11-29_11-30-00_manual.tar.gz"], (await _backups.ListAsync(_files)).Select(b => b.FilePath));
    }
}
