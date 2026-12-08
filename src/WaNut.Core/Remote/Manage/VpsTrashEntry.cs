namespace WaNut.Core.Remote.Manage;

/// <summary>A server folder waiting in ~/wanut/trash; it is deleted <see cref="VpsCleanup.TrashDays"/> days after <see cref="TrashedAtUtc"/>.</summary>
public sealed record VpsTrashEntry(string Name, string OriginalName, DateTime TrashedAtUtc, long Bytes)
{
    public DateTime PurgeAtUtc => TrashedAtUtc.AddDays(VpsCleanup.TrashDays);
}
