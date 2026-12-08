using WaNut.Core.Remote.Manage;

namespace WaNut.Core.Tests.Remote.Manage;

public sealed class VpsCleanupTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private static VpsScanEntry Entry(string key, string name, double ageHours = 48, long bytes = 1024, bool inUse = false) =>
        new(key, name, TimeSpan.FromHours(ageHours), bytes, inUse);

    [Fact]
    public void ParseScan_Lines_ReadsAgeSizeUseAndName()
    {
        var scan = VpsCleanup.ParseScan("server=7200 2048 1 abc\r\njava=60 10 0 java-21\nbogus\ntrash=5 1 0 bad name\n");

        Assert.Equal(
            [new VpsScanEntry("server", "abc", TimeSpan.FromHours(2), 2048 * 1024, true), new VpsScanEntry("java", "java-21", TimeSpan.FromMinutes(1), 10 * 1024, false)],
            scan);
    }

    [Theory]
    [InlineData("abc123", true)]
    [InlineData("java-21.tar.gz.wanut-part", true)]
    [InlineData("abc.trash-1765000000", true)]
    [InlineData("..", false)]
    [InlineData(".wanut-run", false)]
    [InlineData("a/b", false)]
    [InlineData("a b", false)]
    [InlineData("a'b", false)]
    [InlineData("a$b", false)]
    [InlineData("", false)]
    public void IsSafeName_OnlyNamesWaNutMakes(string name, bool safe)
    {
        Assert.Equal(safe, VpsCleanup.IsSafeName(name));
    }

    [Fact]
    public void Plan_OrphanFolder_OfferedUncheckedUnlessInUse()
    {
        var scan = new[] { Entry("server", "mine"), Entry("server", "orphan"), Entry("server", "live", inUse: true) };

        var plan = VpsCleanup.Plan(scan, [new VpsKnownServer("mine", 21, false)], Now);

        var item = Assert.Single(plan);
        Assert.Equal(new VpsCleanupItem(VpsCleanupKind.OrphanServer, "orphan", 1024, false), item);
    }

    [Fact]
    public void Plan_Java_OnlyMajorsNoServerNeeds_TickedWithoutOrphans()
    {
        var scan = new[] { Entry("server", "mine"), Entry("java", "java-21"), Entry("java", "java-17"), Entry("java", "java-8", inUse: true), Entry("java", "odd") };

        var plan = VpsCleanup.Plan(scan, [new VpsKnownServer("mine", 21, false)], Now);

        Assert.Equal([new VpsCleanupItem(VpsCleanupKind.UnusedJava, "java-17", 1024, true)], plan);
    }

    [Fact]
    public void Plan_JavaWithOrphanAround_NotTicked()
    {
        var scan = new[] { Entry("server", "orphan"), Entry("java", "java-17") };

        var plan = VpsCleanup.Plan(scan, [], Now);

        Assert.False(plan.Single(i => i.Kind == VpsCleanupKind.UnusedJava).CheckedByDefault);
    }

    [Fact]
    public void Plan_Leftovers_OnlyOldAndIdle()
    {
        var scan = new[]
        {
            Entry("server", "a"), Entry("server", "b"), Entry("server", "c", inUse: true),
            Entry("incoming", "a"), Entry("incoming", "b", ageHours: 0.5), Entry("incoming", "busy"),
            Entry("javapart", "java-21.tar.gz.wanut-part"), Entry("javapart", "java-25.tar.gz.wanut-part", ageHours: 0.1),
            Entry("packhost", "a"), Entry("packhost", "c"), Entry("packhost", "gone"), Entry("packhost", "x", inUse: true),
        };
        var known = new[] { new VpsKnownServer("a", 21, false), new VpsKnownServer("b", 21, false), new VpsKnownServer("c", 21, false), new VpsKnownServer("busy", 21, true) };

        var plan = VpsCleanup.Plan(scan, known, Now);

        Assert.Equal(
            [
                new VpsCleanupItem(VpsCleanupKind.StaleUpload, "a", 1024, true),
                new VpsCleanupItem(VpsCleanupKind.JavaDownloadPart, "java-21.tar.gz.wanut-part", 1024, true),
                new VpsCleanupItem(VpsCleanupKind.PackHost, "a", 1024, true),
                new VpsCleanupItem(VpsCleanupKind.PackHost, "gone", 1024, true),
            ],
            plan);
    }

    [Fact]
    public void Plan_Trash_OnlyPastSevenDays()
    {
        var old = VpsCleanup.TrashName("old", new DateTimeOffset(Now.AddDays(-8)).ToUnixTimeSeconds());
        var fresh = VpsCleanup.TrashName("fresh", new DateTimeOffset(Now.AddDays(-1)).ToUnixTimeSeconds());
        var scan = new[] { Entry("trash", old), Entry("trash", fresh), Entry("trash", "unmarked", ageHours: 24 * 9) };

        var plan = VpsCleanup.Plan(scan, [], Now);

        Assert.Equal([old, "unmarked"], plan.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.All(plan, i => Assert.Equal(VpsCleanupKind.ExpiredTrash, i.Kind));
    }

    [Fact]
    public void Trash_MarkedName_ReadsOriginalAndTime()
    {
        var name = VpsCleanup.TrashName("abc", new DateTimeOffset(Now).ToUnixTimeSeconds());

        var entry = Assert.Single(VpsCleanup.Trash([Entry("trash", name)], Now));

        Assert.Equal("abc", entry.OriginalName);
        Assert.Equal(Now, entry.TrashedAtUtc);
        Assert.Equal(Now.AddDays(7), entry.PurgeAtUtc);
    }

    [Fact]
    public void ItemCommand_UnsafeName_Throws()
    {
        Assert.Throws<ArgumentException>(() => VpsCleanup.ItemCommand(new VpsCleanupItem(VpsCleanupKind.UnusedJava, "../..", 0, false)));
        Assert.Throws<ArgumentException>(() => VpsCleanup.RestoreCommand(new VpsTrashEntry("a.trash-1", "..", Now, 0)));
    }
}
