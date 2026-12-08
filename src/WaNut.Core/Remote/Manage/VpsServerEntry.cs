namespace WaNut.Core.Remote.Manage;

/// <summary>
/// A server folder on the VPS. <see cref="ServerName"/> is null for an orphan: a folder no server in this WaNut points
/// at, such as one made from another PC or left by a failed delete.
/// </summary>
public sealed record VpsServerEntry(string Id, long Bytes, string? ServerName)
{
    public bool IsOrphan => ServerName is null;
}
