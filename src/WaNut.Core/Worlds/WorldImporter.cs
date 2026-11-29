using System.Globalization;
using WaNut.Core.Backups;
using WaNut.Core.Players;
using WaNut.Core.Properties;
using WaNut.Core.Settings;
using WaNut.Core.Storage;
using WaNut.Core.Worlds.Nbt;

namespace WaNut.Core.Worlds;

/// <summary>
/// Copies a single-player world (a folder or a zip) into a stopped server. The source is only read, never changed.
/// The copy is staged next to the server's world first; only when it is complete is the old world backed up (as an
/// "import" backup) and swapped out, so a failure at any point leaves the server as it was.
/// </summary>
public sealed class WorldImporter(BackupStore backups, MojangProfiles profiles, TimeProvider clock)
{
    private const string StagingPrefix = ".wanut-import-";

    public async Task<WorldImportResult> ImportAsync(
        string instanceDir, WorldImportRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var level = GameSettingsStore.LevelName(instanceDir);
        if (!BackupStore.IsPlainName(level))
        {
            throw new WorldException(WorldProblem.UnsafeWorldName, level);
        }

        var size = await SourceSizeAsync(request.Source, cancellationToken).ConfigureAwait(false);
        WorldFiles.EnsureFreeSpace(instanceDir, size);

        // The name lookup needs the network, so it happens before the long copy rather than after it.
        var onlineMode = PropertiesFile.Load(Path.Combine(instanceDir, GameSettingsStore.PropertiesFileName)).Get("online-mode");
        var (owner, problem) = request.BringInventory ? await FindOwnerAsync(onlineMode, request.OwnerName, cancellationToken).ConfigureAwait(false) : (null, null);

        var staging = Path.Combine(instanceDir, StagingPrefix + Stamp());
        try
        {
            var staged = await StageAsync(request, staging, level, size, owner, problem, progress, cancellationToken).ConfigureAwait(false);
            var safety = await backups.ReplaceWorldAsync(instanceDir, staging, staged.Folders, BackupReason.Import, cancellationToken).ConfigureAwait(false);
            return new WorldImportResult(staged.Moved, staged.Problem, staged.HasPack, safety);
        }
        finally
        {
            WorldFiles.DeleteQuietly(staging);
        }
    }

    /// <summary>
    /// The same import into a server folder reached through <paramref name="files"/>, in practice the VPS copy while it
    /// is the newest: the world is staged and packed on this PC, uploaded into the backups folder (which never syncs),
    /// and only then is the current world backed up there and swapped for it in one step on the VPS
    /// (<see cref="IServerFileSystem.ReplaceFoldersFromArchiveAsync"/>). A failure before the swap changes nothing there.
    /// </summary>
    public async Task<WorldImportResult> ImportAsync(
        IServerFileSystem files, WorldImportRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var properties = await PropertiesFile.LoadAsync(files, GameSettingsStore.PropertiesFileName, cancellationToken).ConfigureAwait(false);
        var level = properties.Get("level-name") is { } name && !string.IsNullOrWhiteSpace(name) ? name : "world";
        if (!BackupStore.IsPlainName(level) || level.StartsWith(".wanut-", StringComparison.Ordinal))
        {
            throw new WorldException(WorldProblem.UnsafeWorldName, level);
        }

        var size = await SourceSizeAsync(request.Source, cancellationToken).ConfigureAwait(false);
        var temp = Path.Combine(Path.GetTempPath(), "WaNut", StagingPrefix + Stamp());
        Directory.CreateDirectory(temp);
        try
        {
            // The staged world plus its packed copy.
            WorldFiles.EnsureFreeSpace(temp, size * 2);
            var (owner, problem) = request.BringInventory
                ? await FindOwnerAsync(properties.Get("online-mode"), request.OwnerName, cancellationToken).ConfigureAwait(false)
                : (null, null);

            var staging = Path.Combine(temp, "world");
            var staged = await StageAsync(request, staging, level, size, owner, problem, Scaled(progress, 0, 0.45), cancellationToken).ConfigureAwait(false);

            const string Packed = "world.tar.gz";
            await new LocalFileSystemAdapter(staging).CreateArchiveAsync(staged.Folders, Packed, cancellationToken).ConfigureAwait(false);
            progress?.Report(0.5);

            var remote = $"{BackupStore.FolderName}/{StagingPrefix}{Stamp()}{ServerFolderBackups.Extension}";
            try
            {
                await files.UploadFileAsync(Path.Combine(staging, Packed), remote, Scaled(progress, 0.5, 0.95), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var serverBackups = new ServerFolderBackups(backups);
                var safety = await serverBackups.CreateAsync(files, BackupReason.Import, cancellationToken: cancellationToken).ConfigureAwait(false);

                // Every folder of the old world goes, also one the new world lacks (an old Nether of Paper's layout).
                var current = await ServerFolderBackups.WorldFoldersAsync(files, CancellationToken.None).ConfigureAwait(false);
                await files.ReplaceFoldersFromArchiveAsync(remote, [.. current.Union(staged.Folders, StringComparer.Ordinal)], CancellationToken.None).ConfigureAwait(false);
                progress?.Report(1);
                return new WorldImportResult(staged.Moved, staged.Problem, staged.HasPack, safety);
            }
            finally
            {
                await DeleteQuietlyAsync(files, remote).ConfigureAwait(false);
            }
        }
        finally
        {
            WorldFiles.DeleteQuietly(temp);
        }
    }

    private static async Task DeleteQuietlyAsync(IServerFileSystem files, string path)
    {
        try
        {
            await files.DeleteBatchAsync([path], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or Renci.SshNet.Common.SshException)
        {
            // Only the uploaded copy is left in the backups folder, which never syncs and isn't listed as a backup.
        }
    }

    private static Task<long> SourceSizeAsync(WorldSource source, CancellationToken cancellationToken) =>
        Task.Run(() => source.IsZip ? WorldFiles.ZipSize(source.Path, source.ZipRoot!) : WorldFiles.FolderSize(source.Path), cancellationToken);

    /// <summary>
    /// Copies the world into <paramref name="staging"/>/<paramref name="level"/>, gives the host their inventory and
    /// splits the dimensions for Paper. Returns the top-level folders staged.
    /// </summary>
    private static async Task<(bool Moved, InventoryProblem? Problem, bool HasPack, List<string> Folders)> StageAsync(
        WorldImportRequest request, string staging, string level, long size, Guid? owner, InventoryProblem? problem,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var source = request.Source;
        var world = Path.Combine(staging, level);
        long done = 0;
        var total = Math.Max(1, size);
        void Copied(long bytes) => progress?.Report((double)(done += bytes) / total);
        await Task.Run(
            () =>
            {
                if (source.IsZip)
                {
                    WorldFiles.ExtractFolder(source.Path, source.ZipRoot!, world, Copied, cancellationToken);
                }
                else
                {
                    WorldFiles.CopyFolder(source.Path, world, Copied, cancellationToken);
                }
            },
            cancellationToken).ConfigureAwait(false);

        if (!File.Exists(Path.Combine(world, LevelData.FileName)))
        {
            throw new WorldException(WorldProblem.NotAWorld, source.Path);
        }

        var moved = false;
        if (owner is { } uuid)
        {
            problem = MoveHostInventory(world, uuid, request.MinecraftVersion);
            moved = problem is null;
        }

        if (WorldLayout.SplitsDimensions(request.Type, request.MinecraftVersion))
        {
            WorldLayout.Split(staging, level);
        }

        var hasPack = File.Exists(Path.Combine(world, "resources.zip"));
        var folders = Directory.EnumerateDirectories(staging).Select(Path.GetFileName).OfType<string>().ToList();
        return (moved, problem, hasPack, folders);
    }

    private string Stamp() => clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    private static IProgress<double>? Scaled(IProgress<double>? progress, double from, double to) =>
        progress is null ? null : new Downloads.SyncProgress<double>(f => progress.Report(from + ((to - from) * f)));

    /// <summary>
    /// The host's UUID on this server: their Mojang account's with online-mode on, otherwise the one the server
    /// derives from the name. Returns the reason instead when it can't be found.
    /// </summary>
    private async Task<(Guid? Uuid, InventoryProblem? Problem)> FindOwnerAsync(string? onlineMode, string? ownerName, CancellationToken cancellationToken)
    {
        var name = ownerName?.Trim();
        if (string.IsNullOrEmpty(name) || !PlayerLists.IsValidName(name))
        {
            return (null, InventoryProblem.NameNotFound);
        }

        if (string.Equals(onlineMode?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
        {
            return (PlayerIds.OfflineUuid(name), null);
        }

        try
        {
            var uuid = await profiles.FindUuidAsync(name, cancellationToken).ConfigureAwait(false);
            return uuid is null ? (null, InventoryProblem.NameNotFound) : (uuid, null);
        }
        catch (HttpRequestException)
        {
            return (null, InventoryProblem.LookupFailed);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient's own timeout.
            return (null, InventoryProblem.LookupFailed);
        }
    }

    /// <summary>
    /// A dedicated server ignores level.dat's Player and reads each player's own file, so the host's data is
    /// written there. Any older file of the same player in the world is replaced: single-player play keeps it in level.dat.
    /// </summary>
    private static InventoryProblem? MoveHostInventory(string world, Guid uuid, string minecraftVersion)
    {
        NbtCompound? player;
        try
        {
            player = LevelData.ReadPlayer(Path.Combine(world, LevelData.FileName));
        }
        catch (InvalidDataException)
        {
            return InventoryProblem.DamagedPlayerData;
        }

        if (player is null)
        {
            return InventoryProblem.NoPlayerInWorld;
        }

        var dir = WorldLayout.PlayerDataDir(world, minecraftVersion);
        Directory.CreateDirectory(dir);
        NbtFile.Write(Path.Combine(dir, uuid.ToString("D") + ".dat"), string.Empty, player);
        return null;
    }
}
