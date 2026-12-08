namespace WaNut.Core.Remote.Manage;

/// <summary>What a VPS-level clean-up suggestion is. Everything lives in ~/wanut; nothing outside it is ever touched.</summary>
public enum VpsCleanupKind
{
    /// <summary>A server folder no server in this WaNut points at. Moved to ~/wanut/trash, not deleted.</summary>
    OrphanServer,

    /// <summary>A Java in ~/wanut/java that no server here needs. WaNut downloads it again when a server needs it.</summary>
    UnusedJava,

    /// <summary>The stage folder of an upload that was cut short (.wanut-incoming in a server folder).</summary>
    StaleUpload,

    /// <summary>A Java download that was cut short (*.wanut-part in ~/wanut/java).</summary>
    JavaDownloadPart,

    /// <summary>The resource pack web folder of a server that isn't running (~/wanut/packhost).</summary>
    PackHost,

    /// <summary>Something in ~/wanut/trash for longer than <see cref="VpsCleanup.TrashDays"/> days.</summary>
    ExpiredTrash,
}
