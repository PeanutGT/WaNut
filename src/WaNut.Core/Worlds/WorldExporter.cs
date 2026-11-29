using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using WaNut.Core.Backups;
using WaNut.Core.Settings;
using WaNut.Core.Storage;
using WaNut.Core.Worlds.Nbt;

namespace WaNut.Core.Worlds;

/// <summary>
/// Turns a stopped server's world, or one of its backups, into a single-player world: a zip, or a folder in a
/// launcher's saves. The server's files are only read. Paper's split Nether and End go back inside the world, the
/// layout single player uses, and the chosen player's inventory can become the single-player host's.
/// </summary>
public sealed class WorldExporter(BackupStore backups, TimeProvider clock)
{
    private const string StagingPrefix = ".wanut-export-";

    public async Task<WorldExportResult> ExportAsync(
        string instanceDir, WorldExportRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var level = GameSettingsStore.LevelName(instanceDir);
        var folders = BackupStore.WorldFolders(instanceDir);
        if (request.Backup is null && !folders.Contains(level, StringComparer.OrdinalIgnoreCase))
        {
            throw new WorldException(WorldProblem.NoWorld);
        }

        // Staged on the destination's drive, so putting it in place is a quick rename.
        var stagingParent = request.Target == ExportTarget.Saves ? request.Destination : instanceDir;
        Directory.CreateDirectory(stagingParent);
        var size = request.Backup?.SizeBytes * 2 ?? folders.Sum(f => WorldFiles.FolderSize(Path.Combine(instanceDir, f)));
        WorldFiles.EnsureFreeSpace(stagingParent, request.Target == ExportTarget.Zip ? size * 2 : size);

        var staging = Path.Combine(stagingParent, StagingPrefix + clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        try
        {
            var copyShare = request.Target == ExportTarget.Zip ? 0.5 : 1.0;
            await StageAsync(instanceDir, request.Backup, folders, staging, Scaled(progress, 0, copyShare), cancellationToken).ConfigureAwait(false);

            return await FinishAsync(staging, level, request, Scaled(progress, copyShare, 1), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            WorldFiles.DeleteQuietly(staging);
        }
    }

    /// <summary>
    /// The same export from a server folder reached through <paramref name="files"/>, in practice the VPS copy while it
    /// is the newest: the world (or the chosen backup there) is packed on the VPS, downloaded once and unpacked here, and
    /// the server folder is only read. The packed copy goes into the backups folder, which never syncs, and is removed.
    /// </summary>
    public async Task<WorldExportResult> ExportAsync(
        IServerFileSystem files, WorldExportRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        string level;
        try
        {
            level = await ServerFolderBackups.LevelNameAsync(files, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupException e)
        {
            throw new WorldException(WorldProblem.UnsafeWorldName, e.Message);
        }

        var stagingParent = request.Target == ExportTarget.Saves ? request.Destination : Path.Combine(Path.GetTempPath(), "WaNut");
        Directory.CreateDirectory(stagingParent);
        var stamp = clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var staging = Path.Combine(stagingParent, StagingPrefix + stamp);
        var download = Path.Combine(Path.GetTempPath(), "WaNut", StagingPrefix + stamp + ServerFolderBackups.Extension);
        var copyShare = request.Target == ExportTarget.Zip ? 0.5 : 1.0;
        try
        {
            string archive;
            string? packed = null;
            if (request.Backup is { } backup)
            {
                archive = backup.FilePath;
            }
            else
            {
                var folders = await ServerFolderBackups.WorldFoldersAsync(files, cancellationToken).ConfigureAwait(false);
                if (!folders.Contains(level, StringComparer.Ordinal))
                {
                    throw new WorldException(WorldProblem.NoWorld);
                }

                packed = $"{BackupStore.FolderName}/{StagingPrefix}{stamp}{ServerFolderBackups.Extension}";
                archive = await files.CreateArchiveAsync(folders, packed, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await files.DownloadFileAsync(archive, download, Scaled(progress, 0, copyShare * 0.8), cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException) when (request.Backup is not null)
            {
                throw new BackupException(BackupProblem.BackupMissing, request.Backup.FileName);
            }
            finally
            {
                if (packed is not null)
                {
                    await DeleteQuietlyAsync(files, packed).ConfigureAwait(false);
                }
            }

            // Unpacked, the world takes about twice its packed size; a zip of it about as much again.
            var packedSize = new FileInfo(download).Length;
            WorldFiles.EnsureFreeSpace(stagingParent, request.Target == ExportTarget.Zip ? packedSize * 4 : packedSize * 2);
            Directory.CreateDirectory(staging);
            try
            {
                await using var file = new FileStream(download, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(gzip, staging, overwriteFiles: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is FormatException or EndOfStreamException or InvalidDataException)
            {
                throw new BackupException(BackupProblem.DamagedBackup, e.Message);
            }

            progress?.Report(copyShare);
            return await FinishAsync(staging, level, request, Scaled(progress, copyShare, 1), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(download);
            WorldFiles.DeleteQuietly(staging);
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
            // Only the packed copy is left in the backups folder, which never syncs and isn't listed as a backup.
        }
    }

    /// <summary>Joins Paper's split dimensions, sets the host, and writes the zip or the saves folder from the staged world.</summary>
    private static async Task<WorldExportResult> FinishAsync(
        string staging, string level, WorldExportRequest request, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var world = Path.Combine(staging, level);
        if (!File.Exists(Path.Combine(world, LevelData.FileName)))
        {
            throw new WorldException(WorldProblem.NoWorld);
        }

        WorldLayout.Join(staging, level);
        var problem = request.Player is { } uuid ? SetHost(world, uuid) : null;

        var name = WorldFiles.SafeName(request.WorldName);
        string path;
        if (request.Target == ExportTarget.Zip)
        {
            path = request.Destination;
            var temp = path + ".wanut-tmp";
            File.Delete(temp);
            var total = Math.Max(1, WorldFiles.FolderSize(world));
            long done = 0;
            var zipProgress = progress;
            try
            {
                await Task.Run(() => WorldFiles.ZipFolder(world, name, temp, b => zipProgress?.Report((double)(done += b) / total), cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
        else
        {
            path = UniqueFolder(request.Destination, name);
            Directory.Move(world, path);
        }

        return new WorldExportResult(path, problem);
    }

    private async Task StageAsync(
        string instanceDir, BackupInfo? backup, IReadOnlyList<string> folders, string staging, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (backup is not null)
        {
            await backups.ExtractAsync(backup, staging, progress, cancellationToken).ConfigureAwait(false);
            return;
        }

        var total = Math.Max(1, folders.Sum(f => WorldFiles.FolderSize(Path.Combine(instanceDir, f))));
        long done = 0;
        await Task.Run(
            () =>
            {
                foreach (var folder in folders)
                {
                    WorldFiles.CopyFolder(Path.Combine(instanceDir, folder), Path.Combine(staging, folder), b => progress?.Report((double)(done += b) / total), cancellationToken);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Single player reads the host from level.dat, so the player's own file is copied in there.</summary>
    private static InventoryProblem? SetHost(string world, Guid uuid)
    {
        var file = WorldLayout.FindPlayerFile(world, uuid);
        if (file is null)
        {
            return InventoryProblem.NoPlayerData;
        }

        try
        {
            LevelData.WritePlayer(Path.Combine(world, LevelData.FileName), NbtFile.Read(file).Root);
            return null;
        }
        catch (InvalidDataException)
        {
            return InventoryProblem.DamagedPlayerData;
        }
    }

    /// <summary>"My Server", then "My Server (2)", so an export never overwrites a world already in saves.</summary>
    private static string UniqueFolder(string savesDir, string name)
    {
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(savesDir, n == 1 ? name : $"{name} ({n})");
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                return path;
            }
        }
    }

    private static IProgress<double>? Scaled(IProgress<double>? progress, double from, double to) =>
        progress is null ? null : new Downloads.SyncProgress<double>(f => progress.Report(from + ((to - from) * f)));
}
