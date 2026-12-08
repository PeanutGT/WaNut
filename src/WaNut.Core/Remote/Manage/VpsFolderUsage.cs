namespace WaNut.Core.Remote.Manage;

/// <summary>One folder on the VPS and the space it takes, such as a server folder or ~/wanut/java.</summary>
public sealed record VpsFolderUsage(string Name, long Bytes);
