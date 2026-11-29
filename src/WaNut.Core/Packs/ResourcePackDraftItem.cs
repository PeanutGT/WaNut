namespace WaNut.Core.Packs;

/// <summary>
/// One line of the resource pack list while it is being edited: a pack already on the server, or one added in the draft
/// whose download or copy waits for Save.
/// </summary>
/// <param name="Key">The zip's file name for a pack on the server, else a name that is unique within the draft.</param>
/// <param name="Existing">The pack as the server lists it, or null for a pack added in the draft.</param>
/// <param name="LocalZipPath">The zip on this PC to copy at Save, or null for a Modrinth pack.</param>
public sealed record ResourcePackDraftItem(
    string Key, string ProjectId, string Title, bool IsLocal, ResourcePackEntry? Existing = null, string? LocalZipPath = null)
{
    public static ResourcePackDraftItem FromEntry(ResourcePackEntry entry) =>
        new(entry.FileName, entry.ProjectId, entry.Title, PackLibrary.IsLocalPack(entry), entry);

    public static ResourcePackDraftItem FromModrinth(string projectId, string title) =>
        new("modrinth:" + projectId, projectId, title, false);
}
