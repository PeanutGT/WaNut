using WaNut.Core.Instances;

namespace WaNut.Core.Packs.Live;

/// <summary>
/// WaNut's small Paper plugin (source in src/WaNut.PackPlugin), which sends a new resource pack to players while the
/// server runs. Vanilla, Fabric, Forge and NeoForge have no way to do that, so they read the pack in server.properties
/// only when they start.
/// </summary>
public static class PackPlugin
{
    public const string FileName = "WaNutPacks.jar";

    private const string ResourceName = "WaNut.Core.Packs.Live.WaNutPacks.jar";

    /// <summary>Whether a resource pack change can reach players without a restart on this server type.</summary>
    public static bool Supports(ServerType type) => type == ServerType.Paper;

    /// <summary>Where the plugin goes in a server folder.</summary>
    public static string PathIn(string instanceDir) => Path.Combine(instanceDir, "plugins", FileName);

    /// <summary>The plugin jar as built into WaNut.</summary>
    public static byte[] Jar()
    {
        using var stream = typeof(PackPlugin).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"{ResourceName} is missing from WaNut.Core.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>
    /// Puts the plugin in the server's plugins folder, or replaces an older copy, before the server starts. Paper loads
    /// plugins only at start, so a copy written while it runs counts from the next start.
    /// </summary>
    /// <returns>True when the file is there and matches this WaNut's plugin.</returns>
    public static bool EnsureInstalled(string instanceDir)
    {
        var path = PathIn(instanceDir);
        var jar = Jar();
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(jar))
        {
            return true;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllBytes(path, jar);
        return true;
    }
}
