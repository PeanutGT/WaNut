using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using WaNut.App.Resources;
using WaNut.Core.Notifications;
using WaNut.Core.Settings;

namespace WaNut.App.ViewModels;

/// <summary>
/// The Overview tab, the first thing a server shows: the address for friends, who is online, the last backup, how
/// busy the PC is and what happened lately. It only gathers what the other tabs already know.
/// </summary>
public sealed partial class OverviewViewModel : ObservableObject
{
    private const int MaxActivity = 20;
    private const int MaxNames = 4;

    private int _maxPlayers = new GameSettings().MaxPlayers;

    public OverviewViewModel(ServerViewModel server)
    {
        Server = server;
        server.Backups.Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(LastBackupText));
    }

    public ServerViewModel Server { get; }

    /// <summary>Newest first; kept only while WaNut is open.</summary>
    public ObservableCollection<ActivityItem> Activity { get; } = [];

    public bool HasActivity => Activity.Count > 0;

    public bool HasNoActivity => !HasActivity;

    /// <summary>"2 / 10".</summary>
    public string PlayerCountText => string.Format(CultureInfo.CurrentCulture, "{0} / {1}", Server.Players.Count, _maxPlayers);

    /// <summary>"2 / 10 players" in the header.</summary>
    public string HeaderPlayersText => string.Format(Text.Get("Overview_HeaderPlayers"), Server.Players.Count, _maxPlayers);

    public IReadOnlyList<string> PlayerNames => [.. Server.Players.Take(MaxNames)];

    public bool HasNoPlayers => Server.Players.Count == 0;

    /// <summary>"and 3 more" under the first names, or null when all fit.</summary>
    public string? MorePlayersText => Server.Players.Count > MaxNames
        ? string.Format(Text.Get("Overview_MorePlayers"), Server.Players.Count - MaxNames)
        : null;

    /// <summary>"Today 22:05", "Yesterday 22:05" or the date; the list is newest first.</summary>
    public string LastBackupText
    {
        get
        {
            if (Server.Backups.Items.FirstOrDefault() is not { } latest)
            {
                return Text.Get("Overview_NoBackup");
            }

            var time = latest.Info.CreatedAt.ToLocalTime();
            var key = (DateTime.Today - time.Date).Days switch
            {
                0 => "Overview_Today",
                1 => "Overview_Yesterday",
                _ => null,
            };
            return key is null
                ? latest.DateText
                : string.Format(Text.Get(key), time.ToString("HH:mm", CultureInfo.InvariantCulture));
        }
    }

    /// <summary>The server was selected or the tab opened: addresses, the player limit and "today" may have changed.</summary>
    public void OnShown()
    {
        Server.Connect.RefreshShareAddress();
        Server.Backups.ClearMessages();
        ReloadMaxPlayers();
        OnPropertyChanged(nameof(LastBackupText));
    }

    internal void OnServerStatusChanged() => ReloadMaxPlayers();

    internal void OnPlayersChanged()
    {
        OnPropertyChanged(nameof(PlayerCountText));
        OnPropertyChanged(nameof(HeaderPlayersText));
        OnPropertyChanged(nameof(PlayerNames));
        OnPropertyChanged(nameof(HasNoPlayers));
        OnPropertyChanged(nameof(MorePlayersText));
    }

    internal void AddActivity(DiscordEvent kind, string? player)
    {
        Activity.Insert(0, new ActivityItem(string.Format(Text.Get($"Overview_Event_{kind}"), player), DateTime.Now));
        if (Activity.Count > MaxActivity)
        {
            Activity.RemoveAt(MaxActivity);
        }

        OnPropertyChanged(nameof(HasActivity));
        OnPropertyChanged(nameof(HasNoActivity));
    }

    private void ReloadMaxPlayers()
    {
        try
        {
            _maxPlayers = GameSettingsStore.Load(Server.InstanceDir, Server.Metadata).MaxPlayers;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Keep the last known limit; the Game settings tab reports a file it can't read.
        }

        OnPlayersChanged();
    }
}
