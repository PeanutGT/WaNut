namespace WaNut.Core.Remote.Manage;

/// <summary>
/// One line of <see cref="VpsCleanup.ScanCommand"/>: what it is ("server", "java", "incoming", "javapart", "packhost",
/// "trash"), its folder or file name, how long since it last changed, its size and whether a process uses it.
/// </summary>
public sealed record VpsScanEntry(string Key, string Name, TimeSpan Age, long Bytes, bool InUse);
