using WaNut.Core.Properties;
using WaNut.Core.Settings;
using WaNut.Core.Storage;

namespace WaNut.Core.Backups;

/// <summary>
/// World backups kept inside the server folder where it is, in practice on the VPS while its copy is the newest:
/// packed there as .tar.gz in <see cref="BackupStore.FolderName"/> (which never syncs), listed, restored and cleaned up
/// there, and copied to this PC only when asked. Names follow <see cref="BackupStore"/>, so the same keep rules apply.
/// Like <see cref="BackupStore"/>, only back up or restore while the server is stopped, or back up through
/// <see cref="LiveBackup"/>.
/// </summary>
public sealed class ServerFolderBackups(BackupStore names)
{
    public const string Extension = ".tar.gz";

    /// <summary>The backups in the folder, newest first. Archives WaNut did not name are left out, so they are never deleted.</summary>
    public async Task<IReadOnlyList<BackupInfo>> ListAsync(IServerFileSystem files, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ServerFileNode> nodes;
        try
        {
            nodes = await files.ListDirectoryAsync(BackupStore.FolderName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        var backups = new List<BackupInfo>();
        foreach (var node in nodes.Where(n => !n.IsDirectory && n.Name.EndsWith(Extension, StringComparison.Ordinal)))
        {
            if (names.TryParseName(node.Name, out var createdAt, out var reason))
            {
                backups.Add(new BackupInfo(node.Path, createdAt, reason, node.SizeBytes));
            }
        }

        return backups.OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.FileName, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The world folders that exist: the level-name folder and its _nether and _the_end siblings (Paper up to 1.21.x).
    /// </summary>
    /// <exception cref="BackupException">level-name isn't a plain folder name.</exception>
    public static async Task<IReadOnlyList<string>> WorldFoldersAsync(IServerFileSystem files, CancellationToken cancellationToken = default)
    {
        var level = await LevelNameAsync(files, cancellationToken).ConfigureAwait(false);
        var folders = new List<string>();
        foreach (var folder in new[] { level, level + "_nether", level + "_the_end" })
        {
            if (await files.ExistsAsync(folder, cancellationToken).ConfigureAwait(false))
            {
                folders.Add(folder);
            }
        }

        return folders;
    }

    /// <summary>
    /// Packs the world, plus <paramref name="extraFolders"/> that exist (such as mods before a mod update). Returns
    /// null when there is no world yet.
    /// </summary>
    public async Task<BackupInfo?> CreateAsync(
        IServerFileSystem files, BackupReason reason, IReadOnlyList<string>? extraFolders = null, CancellationToken cancellationToken = default)
    {
        var targets = (await WorldFoldersAsync(files, cancellationToken).ConfigureAwait(false)).ToList();
        if (targets.Count == 0)
        {
            return null;
        }

        foreach (var extra in extraFolders ?? [])
        {
            if (!targets.Contains(extra, StringComparer.Ordinal) && await files.ExistsAsync(extra, cancellationToken).ConfigureAwait(false))
            {
                targets.Add(extra);
            }
        }

        var existing = (await ListAllNamesAsync(files, cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var name = names.NewFileName(reason, Extension, existing.Contains);
        var path = await files.CreateArchiveAsync(targets, $"{BackupStore.FolderName}/{name}", cancellationToken).ConfigureAwait(false);
        return (await ListAsync(files, cancellationToken).ConfigureAwait(false)).FirstOrDefault(b => b.FilePath == path)
            ?? throw new IOException($"The new backup '{path}' isn't in the backups folder.");
    }

    /// <summary>
    /// Puts the backup's world back in place of the current one, which is backed up first (as a "restore" backup) so
    /// the restore can itself be undone. Returns that safety backup, or null when there was no world to save.
    /// </summary>
    /// <exception cref="BackupException">The backup is gone or can't be read.</exception>
    public async Task<BackupInfo?> RestoreAsync(IServerFileSystem files, BackupInfo backup, CancellationToken cancellationToken = default)
    {
        if (!await files.ExistsAsync(backup.FilePath, cancellationToken).ConfigureAwait(false))
        {
            throw new BackupException(BackupProblem.BackupMissing, backup.FileName);
        }

        // Every world folder name, also ones the world lacks now (a Nether deleted since comes back).
        var levelName = await LevelNameAsync(files, cancellationToken).ConfigureAwait(false);
        var safety = await CreateAsync(files, BackupReason.Restore, cancellationToken: cancellationToken).ConfigureAwait(false);
        try
        {
            await files.ReplaceFoldersFromArchiveAsync(backup.FilePath, [levelName, levelName + "_nether", levelName + "_the_end"], cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException e)
        {
            throw new BackupException(BackupProblem.DamagedBackup, e.Message);
        }
        catch (FileNotFoundException)
        {
            throw new BackupException(BackupProblem.BackupMissing, backup.FileName);
        }

        return safety;
    }

    /// <summary>
    /// "Start a new world" where the folder is: backs the world up (as a "reset" backup), then deletes its folders, so
    /// the next start generates a new one. Returns that backup, or null when there was no world.
    /// </summary>
    public async Task<BackupInfo?> ResetWorldAsync(IServerFileSystem files, CancellationToken cancellationToken = default)
    {
        var safety = await CreateAsync(files, BackupReason.Reset, cancellationToken: cancellationToken).ConfigureAwait(false);
        var folders = await WorldFoldersAsync(files, cancellationToken).ConfigureAwait(false);
        if (folders.Count > 0)
        {
            await files.DeleteBatchAsync(folders, CancellationToken.None).ConfigureAwait(false);
        }

        return safety;
    }

    /// <summary>
    /// Deletes one backup. The name is matched exactly against a fresh listing of the backups folder, and the path
    /// deleted is the listing's own, so nothing outside backups/ or not named by WaNut can go. Returns false when it
    /// is already gone. Safe while the server runs: a backup is a separate file.
    /// </summary>
    public async Task<bool> DeleteAsync(IServerFileSystem files, BackupInfo backup, CancellationToken cancellationToken = default)
    {
        var listed = (await ListAsync(files, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(b => string.Equals(b.FileName, backup.FileName, StringComparison.Ordinal));
        if (listed is null)
        {
            return false;
        }

        await files.DeleteBatchAsync([listed.FilePath], cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Deletes the backups past <paramref name="rules"/> (<see cref="BackupStore.Expired"/>) and returns them.</summary>
    public async Task<IReadOnlyList<BackupInfo>> CleanupAsync(
        IServerFileSystem files, BackupRules rules, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var expired = BackupStore.Expired(await ListAsync(files, cancellationToken).ConfigureAwait(false), rules, now);
        if (expired.Count > 0)
        {
            await files.DeleteBatchAsync(expired.Select(b => b.FilePath), cancellationToken).ConfigureAwait(false);
        }

        return expired;
    }

    /// <summary>The world folder name from server.properties ("world" by default), as <see cref="GameSettingsStore.LevelName"/> reads it.</summary>
    /// <exception cref="BackupException">It isn't a plain folder name.</exception>
    public static async Task<string> LevelNameAsync(IServerFileSystem files, CancellationToken cancellationToken)
    {
        var properties = await PropertiesFile.LoadAsync(files, GameSettingsStore.PropertiesFileName, cancellationToken).ConfigureAwait(false);
        var level = properties.Get("level-name") is { } name && !string.IsNullOrWhiteSpace(name) ? name : "world";
        return BackupStore.IsPlainName(level) && !level.StartsWith(".wanut-", StringComparison.Ordinal)
            ? level
            : throw new BackupException(BackupProblem.UnsafeWorldName, level);
    }

    private static async Task<IEnumerable<string>> ListAllNamesAsync(IServerFileSystem files, CancellationToken cancellationToken)
    {
        try
        {
            return (await files.ListDirectoryAsync(BackupStore.FolderName, cancellationToken: cancellationToken).ConfigureAwait(false)).Select(n => n.Name);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }
}
