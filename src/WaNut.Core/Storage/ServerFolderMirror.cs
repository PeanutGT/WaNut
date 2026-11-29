namespace WaNut.Core.Storage;

/// <summary>
/// Keeps a few files and folders of a server folder on this PC the same as in another copy reached through
/// <see cref="IServerFileSystem"/> (in practice the VPS copy while it is the newest), so code that works on local
/// files can change just those and send them back. Files are compared by SHA-512, which the VPS works out itself, so
/// only files that really differ are copied. Paths are relative to the server folder and use '/'.
/// </summary>
public static class ServerFolderMirror
{
    /// <summary>
    /// Makes the <paramref name="paths"/> in <paramref name="localDir"/> match <paramref name="files"/>: changed and new
    /// files are copied here, and files inside a mirrored folder that the other copy lacks are deleted here, except
    /// the <paramref name="keep"/> paths.
    /// </summary>
    public static async Task PullAsync(
        IServerFileSystem files, string localDir, IReadOnlyList<string> paths, IReadOnlyCollection<string>? keep = null, CancellationToken cancellationToken = default)
    {
        var local = new LocalFileSystemAdapter(localDir);
        var (remoteHashes, localHashes) = await CompareAsync(files, local, paths, cancellationToken).ConfigureAwait(false);
        foreach (var (path, hash) in remoteHashes)
        {
            if (!localHashes.TryGetValue(path, out var mine) || mine != hash)
            {
                await files.DownloadFileAsync(path, Full(localDir, path), cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        var extra = localHashes.Keys.Where(p => !remoteHashes.ContainsKey(p) && !Keeps(keep, p)).ToList();
        if (extra.Count > 0)
        {
            await local.DeleteBatchAsync(extra, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The other way round: changed and new files here go to <paramref name="files"/>, and files gone here are deleted
    /// there, except the <paramref name="keep"/> paths.
    /// </summary>
    public static async Task PushAsync(
        IServerFileSystem files, string localDir, IReadOnlyList<string> paths, IReadOnlyCollection<string>? keep = null, CancellationToken cancellationToken = default)
    {
        var local = new LocalFileSystemAdapter(localDir);
        var (remoteHashes, localHashes) = await CompareAsync(files, local, paths, cancellationToken).ConfigureAwait(false);
        foreach (var (path, hash) in localHashes)
        {
            if (!remoteHashes.TryGetValue(path, out var theirs) || theirs != hash)
            {
                await files.UploadFileAsync(Full(localDir, path), path, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        var extra = remoteHashes.Keys.Where(p => !localHashes.ContainsKey(p) && !Keeps(keep, p)).ToList();
        if (extra.Count > 0)
        {
            await files.DeleteBatchAsync(extra, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<(Dictionary<string, string> Remote, Dictionary<string, string> Local)> CompareAsync(
        IServerFileSystem files, IServerFileSystem local, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var normalized = paths.Select(ServerPath.Normalize).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return (await HashesAsync(files, normalized, cancellationToken).ConfigureAwait(false), await HashesAsync(local, normalized, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Every file at or below <paramref name="paths"/>, with its SHA-512. Links are left out.</summary>
    private static async Task<Dictionary<string, string>> HashesAsync(IServerFileSystem files, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var found = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                found.AddRange((await files.ListDirectoryAsync(path, recursive: true, cancellationToken).ConfigureAwait(false))
                    .Where(n => !n.IsDirectory)
                    .Select(n => ServerPath.Normalize(n.Path)));
            }
            catch (DirectoryNotFoundException)
            {
                if (await files.ExistsAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    found.Add(path);
                }
            }
        }

        var unique = found.Distinct(StringComparer.Ordinal).ToList();
        var hashes = await files.HashSha512Async(unique, cancellationToken).ConfigureAwait(false);
        return unique.Zip(hashes).ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
    }

    private static bool Keeps(IReadOnlyCollection<string>? keep, string path) =>
        keep is not null && keep.Any(k => ServerPath.Normalize(k) == path);

    private static string Full(string localDir, string relative) =>
        Path.Combine(localDir, ServerPath.Normalize(relative).Replace('/', Path.DirectorySeparatorChar));
}
