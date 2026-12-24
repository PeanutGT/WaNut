namespace WaNut.Core.Network;

/// <summary>Picks the one address to show first: the one that reaches the most friends.</summary>
public static class ShareAddress
{
    // Friends anywhere first, then a virtual LAN the user set up for playing together, then the home network.
    private static readonly AdapterKind[] Order =
    [
        AdapterKind.Vps,
        AdapterKind.Playit,
        AdapterKind.Internet,
        AdapterKind.RadminVpn,
        AdapterKind.ZeroTier,
        AdapterKind.Tailscale,
        AdapterKind.Hamachi,
        AdapterKind.Lan,
    ];

    /// <summary>The best of <paramref name="addresses"/>, or null when there is none. The first one wins within a kind.</summary>
    public static T? Pick<T>(IEnumerable<T> addresses, Func<T, AdapterKind> kindOf)
        where T : class =>
        addresses.MinBy(a => Array.IndexOf(Order, kindOf(a)));
}
