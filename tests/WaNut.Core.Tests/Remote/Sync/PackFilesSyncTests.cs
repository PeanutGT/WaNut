using WaNut.Core.Packs;
using WaNut.Core.Remote.Sync;
using WaNut.Core.Storage;
using WaNut.Core.Tests.TestSupport;

namespace WaNut.Core.Tests.Remote.Sync;

/// <summary>Resource packs listed in installed-packs.json travel with the server folder and never get lost on the way.</summary>
public sealed class PackFilesSyncTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private string Pc => Path.Combine(_dir.Path, "pc");

    private string Vps => Path.Combine(_dir.Path, "vps");

    private static string Records(params string[] files) =>
        "{\"ResourcePacks\":[" + string.Join(',', files.Select(f => $"{{\"FileName\":\"{f}\",\"ProjectId\":\"{f}\",\"Title\":\"{f}\",\"Url\":\"https://cdn.modrinth.com/{f}\",\"Sha1\":\"00\"}}")) + "]}";

    private static void Write(string root, string path, string text)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static bool Has(string root, string path) => File.Exists(Path.Combine(root, path));

    private static void Server(string root, params string[] packs)
    {
        Write(root, "server.properties", "level-name=world\n");
        Write(root, PackLibrary.RecordsFileName, Records(packs));
    }

    [Fact]
    public async Task Download_ResourcePacksOnVps_ComeToThisPc()
    {
        Server(Vps, "a.zip", "b.zip");
        Write(Vps, "resourcepacks/a.zip", "a");
        Write(Vps, "resourcepacks/b.zip", "b");
        Write(Vps, PackLibrary.MergedFileName, "merged");

        await FolderSync.RunAsync(new LocalSyncTree(Vps), new LocalSyncTree(Pc), SyncDirection.Download);

        Assert.True(Has(Pc, "resourcepacks/a.zip"));
        Assert.True(Has(Pc, "resourcepacks/b.zip"));
        Assert.True(Has(Pc, PackLibrary.MergedFileName));
    }

    [Fact]
    public async Task Upload_ResourcePacksHere_GoToVps()
    {
        Server(Pc, "a.zip");
        Write(Pc, "resourcepacks/a.zip", "a");

        await FolderSync.RunAsync(new LocalSyncTree(Pc), new LocalSyncTree(Vps), SyncDirection.Upload);

        Assert.True(Has(Vps, "resourcepacks/a.zip"));
    }

    [Fact]
    public async Task Upload_ListedPacksMissingHere_StayOnVps()
    {
        // An older WaNut downloaded the folder without its resource packs: this PC has the list but not the zips.
        Server(Pc, "a.zip", "b.zip");
        Server(Vps, "a.zip", "b.zip");
        Write(Vps, "resourcepacks/a.zip", "a");
        Write(Vps, "resourcepacks/b.zip", "b");
        Write(Vps, PackLibrary.MergedFileName, "merged");
        Write(Vps, "resourcepacks/unlisted.zip", "u");

        await FolderSync.RunAsync(new LocalSyncTree(Pc), new LocalSyncTree(Vps), SyncDirection.Upload);

        Assert.True(Has(Vps, "resourcepacks/a.zip"));
        Assert.True(Has(Vps, "resourcepacks/b.zip"));
        Assert.True(Has(Vps, PackLibrary.MergedFileName));
        Assert.False(Has(Vps, "resourcepacks/unlisted.zip"));
    }

    [Fact]
    public async Task Download_ListedPacksMissingOnVps_StayHere()
    {
        // An older WaNut uploaded the folder without its resource packs: the VPS has the list but not the zips.
        Server(Vps, "a.zip");
        Server(Pc, "a.zip");
        Write(Pc, "resourcepacks/a.zip", "a");

        await FolderSync.RunAsync(new LocalSyncTree(Vps), new LocalSyncTree(Pc), SyncDirection.Download);

        Assert.True(Has(Pc, "resourcepacks/a.zip"));
    }

    [Fact]
    public async Task Download_PackRemovedFromList_IsDeletedHere()
    {
        Server(Vps);
        Server(Pc, "a.zip");
        Write(Pc, "resourcepacks/a.zip", "a");

        await FolderSync.RunAsync(new LocalSyncTree(Vps), new LocalSyncTree(Pc), SyncDirection.Download);

        Assert.False(Has(Pc, "resourcepacks/a.zip"));
    }

    [Fact]
    public async Task PackLibraryPullAsync_ListedPackOnlyHere_IsKeptAndPushedBack()
    {
        Server(Vps, "a.zip");
        Server(Pc, "a.zip");
        Write(Pc, "resourcepacks/a.zip", "a");
        Directory.CreateDirectory(Path.Combine(Vps, "world"));
        await using var files = new LocalFileSystemAdapter(Vps);

        await PackLibrary.PullAsync(files, Pc);
        Assert.True(Has(Pc, "resourcepacks/a.zip"));

        await PackLibrary.PushAsync(files, Pc);
        Assert.True(Has(Vps, "resourcepacks/a.zip"));
    }

    [Fact]
    public async Task PackLibraryPushAsync_ListedPackMissingHere_StaysOnVps()
    {
        Server(Vps, "a.zip");
        Server(Pc, "a.zip");
        Write(Vps, "resourcepacks/a.zip", "a");
        Directory.CreateDirectory(Path.Combine(Pc, "world"));
        await using var files = new LocalFileSystemAdapter(Vps);

        await PackLibrary.PushAsync(files, Pc);

        Assert.True(Has(Vps, "resourcepacks/a.zip"));
    }

    [Fact]
    public void MissingResourcePacks_ListsOnlyPacksWithoutTheirZip()
    {
        Server(Pc, "a.zip", "b.zip");
        Write(Pc, "resourcepacks/a.zip", "a");

        Assert.Equal(["b.zip"], Library().MissingResourcePacks(Pc).Select(p => p.FileName));
    }

    [Fact]
    public void RemoveMissingResourcePacks_LeavesTheRestAndPointsPropertiesAtIt()
    {
        Server(Pc, "a.zip", "b.zip");
        Write(Pc, "resourcepacks/a.zip", "a");
        var library = Library();

        Assert.True(library.RemoveMissingResourcePacks(Pc).Changed);

        Assert.Equal(["a.zip"], library.ListResourcePacks(Pc).Select(p => p.FileName));
        Assert.Contains("resource-pack=https\\://cdn.modrinth.com/a.zip", File.ReadAllText(Path.Combine(Pc, "server.properties")), StringComparison.Ordinal);
        Assert.False(library.RemoveMissingResourcePacks(Pc).Changed);
    }

    private static PackLibrary Library()
    {
        var http = new HttpClient();
        return new PackLibrary(new Core.Mods.ModrinthClient(http), new Core.Downloads.FileDownloader(http));
    }
}
