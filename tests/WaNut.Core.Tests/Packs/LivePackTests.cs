using System.IO.Compression;
using WaNut.Core.Instances;
using WaNut.Core.Packs.Live;
using WaNut.Core.Tests.TestSupport;

namespace WaNut.Core.Tests.Packs;

public sealed class LivePackTests
{
    private const string Sha1 = "0123456789ABCDEF0123456789abcdef01234567";

    [Fact]
    public void Set_BuildsOneConsoleLine_WithLowerCaseHash()
    {
        var line = LivePackCommand.Set(new Uri("http://192.168.1.5:50123/resourcepack.zip"), Sha1, required: true);

        Assert.Equal("wanutpack set http://192.168.1.5:50123/resourcepack.zip 0123456789abcdef0123456789abcdef01234567 true", line);
    }

    [Fact]
    public void Set_EscapesSpacesInTheAddress()
    {
        var line = LivePackCommand.Set(new Uri("https://example.com/my pack.zip"), Sha1, required: false);

        Assert.Equal("wanutpack set https://example.com/my%20pack.zip 0123456789abcdef0123456789abcdef01234567 false", line);
    }

    [Theory]
    [InlineData("ftp://example.com/pack.zip", Sha1)]
    [InlineData("file:///C:/pack.zip", Sha1)]
    [InlineData("https://example.com/pack.zip", "abc")]
    [InlineData("https://example.com/pack.zip", "zz23456789abcdef0123456789abcdef01234567")]
    public void Set_RefusesWhatThePluginWouldRefuse(string url, string sha1) =>
        Assert.Throws<ArgumentException>(() => LivePackCommand.Set(new Uri(url), sha1, required: false));

    [Theory]
    [InlineData(ServerType.Paper, true)]
    [InlineData(ServerType.Vanilla, false)]
    [InlineData(ServerType.Fabric, false)]
    [InlineData(ServerType.Forge, false)]
    [InlineData(ServerType.NeoForge, false)]
    public void Supports_OnlyPaper(ServerType type, bool expected) => Assert.Equal(expected, PackPlugin.Supports(type));

    [Fact]
    public void Jar_IsAPaperPluginWithTheCommand()
    {
        using var zip = new ZipArchive(new MemoryStream(PackPlugin.Jar()));
        var yml = zip.GetEntry("plugin.yml");
        Assert.NotNull(yml);
        using var reader = new StreamReader(yml.Open());
        var text = reader.ReadToEnd();
        Assert.Contains("main: io.github.peanutgt.wanut.packs.WaNutPacksPlugin", text);
        Assert.Contains("wanutpack:", text);
        Assert.NotNull(zip.GetEntry("io/github/peanutgt/wanut/packs/WaNutPacksPlugin.class"));
    }

    [Fact]
    public void EnsureInstalled_WritesThePlugin_AndReplacesAnOldCopy()
    {
        using var dir = new TempDir();
        Assert.True(PackPlugin.EnsureInstalled(dir.Path));
        var path = PackPlugin.PathIn(dir.Path);
        Assert.Equal(PackPlugin.Jar(), File.ReadAllBytes(path));

        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.True(PackPlugin.EnsureInstalled(dir.Path));

        Assert.Equal(PackPlugin.Jar(), File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".tmp"));
    }
}
