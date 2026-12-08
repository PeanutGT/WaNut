using WaNut.Core.Remote.Manage;
using WaNut.Core.Tests.Hotplug;

namespace WaNut.Core.Tests.Remote.Manage;

/// <summary>Runs the real probe on this machine's sh against a made-up home folder. Needs a POSIX sh.</summary>
[Trait("Category", "Ssh")]
public sealed class VpsStatusProbeShTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "wanut-probe-" + Guid.NewGuid().ToString("N"));

    public VpsStatusProbeShTests()
    {
        Directory.CreateDirectory(Path.Combine(_home, "wanut", "servers", "abc", "world"));
        Directory.CreateDirectory(Path.Combine(_home, "wanut", "java", "java-21"));
        File.WriteAllBytes(Path.Combine(_home, "wanut", "servers", "abc", "world", "r.0.0.mca"), new byte[64 * 1024]);
        Directory.CreateSymbolicLink(Path.Combine(_home, "wanut", "servers", "linked"), Path.GetTempPath());
    }

    [Fact]
    public async Task Command_OnRealSh_ListsFoldersAndSkipsLinks()
    {
        var result = await new LocalShRunner().RunAsync($"HOME={_home} {VpsStatusProbe.Command}");

        var status = VpsStatusProbe.Parse(result.Output);

        Assert.True(status.Cpus > 0);
        Assert.True(status.MemoryTotalBytes > 0);
        Assert.True(status.DiskTotalBytes > 0);
        var server = Assert.Single(status.Servers);
        Assert.Equal("abc", server.Name);
        Assert.True(server.Bytes >= 64 * 1024);
        Assert.Equal(["java"], status.Folders.Select(f => f.Name));
        Assert.Equal(["java-21"], status.Java.Select(j => j.Name));
    }

    public void Dispose() => Directory.Delete(_home, true);
}
