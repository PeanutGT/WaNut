namespace WaNut.Core.Remote.Manage;

/// <summary>One VPS clean-up suggestion. <see cref="Name"/> is the folder or file name inside its ~/wanut folder.</summary>
public sealed record VpsCleanupItem(VpsCleanupKind Kind, string Name, long Bytes, bool CheckedByDefault)
{
    /// <summary>Its path under the home folder, such as "wanut/java/java-17".</summary>
    public string RelativePath => VpsCleanup.RelativePath(Kind, Name);
}
