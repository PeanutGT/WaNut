using System.Text.Json;
using WaNut.Core.Backups;
using WaNut.Core.Instances;
using WaNut.Core.Notifications;
using WaNut.Core.Remote;

namespace WaNut.Core.Settings;

/// <summary>WaNut's own settings, stored in config.json.</summary>
public sealed record AppSettings
{
    /// <summary>Shows the advanced-only items, such as custom JVM arguments.</summary>
    public bool AdvancedMode { get; init; }

    /// <summary>The loading strip of a start, stop or backup shows only its title line; the user folded it.</summary>
    public bool FoldSteps { get; init; }

    /// <summary>Backup cleanup rules, shared by every server.</summary>
    public BackupRules Backups { get; init; } = new();

    /// <summary>
    /// The java.exe files WaNut already asked about letting through Windows Firewall, so the question comes once
    /// per Java, not on every start. The Connect tab can still add the rule later.
    /// </summary>
    public IReadOnlyList<string> FirewallAsked { get; init; } = [];

    /// <summary>Looks for a new WaNut release on GitHub each time WaNut starts.</summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>True once the first-run setup window was finished, so it shows only once.</summary>
    public bool SetupDone { get; init; }

    /// <summary>True once the peanut's tour of the main window was finished or skipped.</summary>
    public bool GuideIntroDone { get; init; }

    /// <summary>True once the tour of a server's tabs was finished or skipped; it waits for the first server.</summary>
    public bool GuideTabsDone { get; init; }

    /// <summary>True when the server list was left folded to the narrow strip; restored at the next start.</summary>
    public bool SidebarCollapsed { get; init; }

    /// <summary>The UI language as a culture name ("en" or "zh-TW"); null or unknown means English.</summary>
    public string? Language { get; init; }

    /// <summary>Light, dark or following Windows.</summary>
    public ThemeChoice Theme { get; init; }

    /// <summary>The host's note on invite cards, such as the Radmin VPN network name and password. Null for none.</summary>
    public string? InviteNote { get; init; }

    /// <summary>A folder (such as OneDrive) that gets a copy of every backup, or null for none.</summary>
    public string? BackupCopyDir { get; init; }

    /// <summary>What closing the window does while a server runs.</summary>
    public CloseAction CloseAction { get; init; }

    /// <summary>Discord notifications for server events.</summary>
    public DiscordSettings Discord { get; init; } = new();

    /// <summary>The folder the user picked for servers, or null for the default place in the data folder.</summary>
    public string? InstancesDir { get; init; }

    /// <summary>The user's own Linux hosts (advanced mode). Their secrets are in <see cref="SecretStore"/>, never here.</summary>
    public IReadOnlyList<VpsProfile> Vps { get; init; } = [];
}

public sealed class AppSettingsStore(LauncherPaths paths)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>The saved settings, or the defaults when config.json is missing or damaged.</summary>
    public AppSettings Load()
    {
        if (!File.Exists(paths.ConfigFile))
        {
            return new AppSettings();
        }

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(paths.ConfigFile), JsonOptions) ?? new AppSettings();
            return settings with { Backups = (settings.Backups ?? new BackupRules()).Normalized(), FirewallAsked = settings.FirewallAsked ?? [], Discord = settings.Discord ?? new(), Vps = settings.Vps ?? [] };
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(paths.Root);
        AtomicFile.WriteAllText(paths.ConfigFile, JsonSerializer.Serialize(settings, JsonOptions));
    }
}
