namespace WaNut.Core.Packs.Live;

/// <summary>
/// The console commands <see cref="PackPlugin"/> understands. Each is one line typed into the server console, so the
/// address may hold no spaces or control characters, and the SHA-1 must be 40 hex digits: the plugin checks the same.
/// </summary>
public static class LivePackCommand
{
    /// <summary>Sends the pack to everyone online now and to everyone who joins until the server stops.</summary>
    /// <exception cref="ArgumentException">The address isn't http(s), holds a space or control character, or the SHA-1 isn't 40 hex digits.</exception>
    public static string Set(Uri url, string sha1, bool required)
    {
        var address = url.AbsoluteUri;
        if (url.Scheme is not ("http" or "https") || address.Length > 2048 || address.Any(c => c <= ' ' || c == '\x7f'))
        {
            throw new ArgumentException("The pack address must be http(s) with no spaces.", nameof(url));
        }

        if (sha1.Length != 40 || !sha1.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("The SHA-1 must be 40 hex digits.", nameof(sha1));
        }

        return $"wanutpack set {address} {sha1.ToLowerInvariant()} {(required ? "true" : "false")}";
    }

    /// <summary>Takes the pack away (Minecraft 1.20.3 and newer; older games keep it until the player rejoins).</summary>
    public const string Clear = "wanutpack clear";
}
