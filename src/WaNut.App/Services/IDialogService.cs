using WaNut.App.ViewModels;
using WaNut.Core.Backups;
using WaNut.Core.Instances;
using WaNut.Core.Remote;
using WaNut.Core.Settings;
using WaNut.Core.Worlds;

namespace WaNut.App.Services;

public interface IDialogService
{
    /// <summary>Shows the Create Server wizard. Returns the new server, or null if the user cancelled.</summary>
    InstanceMetadata? ShowCreateServer();

    /// <summary>Shows the "Change type or version" window. Returns the changed server, or null if nothing changed.</summary>
    /// <param name="vpsFiles">Opens the server's folder on its VPS when the change happens there (its newest files are there), else null.</param>
    InstanceMetadata? ShowChangeServer(InstanceMetadata server, string instanceDir, Func<CancellationToken, Task<WaNut.Core.Storage.IServerFileSystem>>? vpsFiles = null);

    /// <summary>Shows the App settings window.</summary>
    void ShowAppSettings();

    /// <summary>Shows the "Replace with another world" window. Returns the notes to show, or null if nothing changed.</summary>
    string? ShowImportWorld(ServerViewModel server);

    /// <summary>Shows the "Export world" window for the current world or a backup. Returns null if nothing was exported.</summary>
    WorldExportResult? ShowExportWorld(ServerViewModel server, BackupInfo? backup);

    /// <summary>Shows the "Delete server" window. Returns true when the server was deleted; <paramref name="keptZip"/> is the world zip kept, if any.</summary>
    bool ShowDeleteServer(ServerViewModel server, out string? keptZip);

    /// <summary>Shows the "Duplicate server" window. Returns the new server, or null if nothing was copied.</summary>
    InstanceMetadata? ShowDuplicateServer(ServerViewModel server);

    /// <summary>Asks before resetting the world. Returns the seed for the new world (empty for random), or null to cancel.</summary>
    WorldGeneration? AskResetWorld(string serverName);

    /// <summary>Asks before banning a player. Returns the reason they see (empty for none), or null to cancel.</summary>
    string? AskBan(string playerName);

    /// <summary>
    /// Asks before restoring a backup and, when it holds more than one, which <paramref name="parts"/> of the world to
    /// bring back. Returns the parts to restore (every part for the whole world), or null to cancel.
    /// </summary>
    IReadOnlyCollection<WorldPart>? AskRestore(string serverName, string backupDate, IReadOnlyList<WorldPart> parts);

    /// <summary>Shows a Modrinth project's details window. Returns the version the user chose to install, or null.</summary>
    WaNut.Core.Mods.ModVersion? ShowModDetails(ModDetailsViewModel details);

    /// <summary>Asks a yes/no question. Returns true for yes.</summary>
    bool Confirm(string message);

    /// <summary>Shows a message with a Close button.</summary>
    void Inform(string message);

    /// <summary>Asks for a world folder. Returns null if the user cancelled.</summary>
    string? PickFolder(string? title = null);

    /// <summary>Asks for a picture (PNG, JPEG, BMP or GIF). Returns null if the user cancelled.</summary>
    string? PickImage();

    /// <summary>Asks for a .zip file to read. Returns null if the user cancelled.</summary>
    string? PickZipToOpen();

    /// <summary>One or more data pack zips to hot-plug; empty when cancelled.</summary>
    IReadOnlyList<string> PickDatapackZips();

    /// <summary>One or more resource pack zips to add; empty when cancelled.</summary>
    IReadOnlyList<string> PickResourcePackZips();

    /// <summary>Asks for a Modrinth .mrpack file. Returns null if the user cancelled.</summary>
    string? PickModpack();

    /// <summary>Shows the window to add (<paramref name="existing"/> null) or edit a VPS. Returns the saved profile, or null if cancelled.</summary>
    VpsProfile? ShowVps(VpsProfile? existing);

    /// <summary>Asks for an SSH private key file. Returns null if the user cancelled.</summary>
    string? PickKeyFile();

    /// <summary>Asks where to save a .zip file. Returns null if the user cancelled.</summary>
    string? PickZipToSave(string fileName);

    /// <summary>Asks where to save a backup .tar.gz copied from a VPS. Returns null if the user cancelled.</summary>
    string? PickBackupToSave(string fileName);
}
