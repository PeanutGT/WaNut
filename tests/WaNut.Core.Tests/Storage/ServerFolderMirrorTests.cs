using WaNut.Core.Packs;
using WaNut.Core.Storage;
using WaNut.Core.Tests.TestSupport;

namespace WaNut.Core.Tests.Storage;

/// <summary>The "VPS" side is a second folder behind the local adapter; RemoteVpsAdapterSshTests runs it over SSH.</summary>
public sealed class ServerFolderMirrorTests : IDisposable
{
    private readonly TempDir _dir = new();

    public ServerFolderMirrorTests()
    {
        Directory.CreateDirectory(Remote);
        Directory.CreateDirectory(Local);
    }

    public void Dispose() => _dir.Dispose();

    private string Remote => Path.Combine(_dir.Path, "vps");

    private string Local => Path.Combine(_dir.Path, "pc");

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Read(string root, string relative) => File.ReadAllText(Path.Combine(root, relative));

    [Fact]
    public async Task PullAsync_CopiesChangedAndNewFilesAndDeletesExtraOnesInsideMirroredFolders()
    {
        Write(Remote, "server.properties", "motd=vps");
        Write(Remote, "resourcepacks/a.zip", "a2");
        Write(Remote, "resourcepacks/new.zip", "n");
        Write(Local, "server.properties", "motd=old");
        Write(Local, "resourcepacks/a.zip", "a1");
        Write(Local, "resourcepacks/gone.zip", "g");
        Write(Local, "world/level.dat", "untouched");
        await using var files = new LocalFileSystemAdapter(Remote);

        await ServerFolderMirror.PullAsync(files, Local, ["server.properties", "resourcepacks"]);

        Assert.Equal("motd=vps", Read(Local, "server.properties"));
        Assert.Equal("a2", Read(Local, "resourcepacks/a.zip"));
        Assert.Equal("n", Read(Local, "resourcepacks/new.zip"));
        Assert.False(File.Exists(Path.Combine(Local, "resourcepacks", "gone.zip")));
        Assert.Equal("untouched", Read(Local, "world/level.dat"));
    }

    [Fact]
    public async Task PushAsync_SendsOnlyWhatDiffersAndDeletesWhatIsGoneHere()
    {
        Write(Remote, "resourcepacks/same.zip", "s");
        Write(Remote, "resourcepacks/gone.zip", "g");
        Write(Remote, "world/region/r.0.0.mca", "region");
        Write(Local, "resourcepacks/same.zip", "s");
        Write(Local, "resourcepacks/new.zip", "n");
        var before = File.GetLastWriteTimeUtc(Path.Combine(Remote, "resourcepacks", "same.zip"));
        await using var files = new LocalFileSystemAdapter(Remote);

        await ServerFolderMirror.PushAsync(files, Local, ["resourcepacks", "installed-packs.json"]);

        Assert.Equal("n", Read(Remote, "resourcepacks/new.zip"));
        Assert.False(File.Exists(Path.Combine(Remote, "resourcepacks", "gone.zip")));
        Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(Remote, "resourcepacks", "same.zip")));
        Assert.Equal("region", Read(Remote, "world/region/r.0.0.mca"));
    }

    [Fact]
    public async Task PackLibrary_PullThenPush_MirrorsTheWorldsDatapacksOnly()
    {
        Write(Remote, "server.properties", "level-name=Island\nresource-pack=\n");
        Write(Remote, "Island/datapacks/vps.zip", "v");
        Write(Remote, "Island/region/r.0.0.mca", "region");
        Write(Local, "server.properties", "level-name=world\n");
        await using var files = new LocalFileSystemAdapter(Remote);

        await PackLibrary.PullAsync(files, Local);
        File.Delete(Path.Combine(Local, "Island", "datapacks", "vps.zip"));
        Write(Local, "Island/datapacks/mine.zip", "m");
        await PackLibrary.PushAsync(files, Local);

        Assert.False(File.Exists(Path.Combine(Local, "Island", "region", "r.0.0.mca")));
        Assert.Equal("m", Read(Remote, "Island/datapacks/mine.zip"));
        Assert.False(File.Exists(Path.Combine(Remote, "Island", "datapacks", "vps.zip")));
        Assert.Equal("region", Read(Remote, "Island/region/r.0.0.mca"));
    }
}
