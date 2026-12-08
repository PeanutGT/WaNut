namespace WaNut.Core.Remote.Manage;

/// <summary>
/// What a clean-up did. Skipped entries were gone, had changed into a link, or were in use when their turn came, so
/// they were left alone.
/// </summary>
public sealed record VpsCleanupResult(int Done, int Skipped, long FreedBytes);
