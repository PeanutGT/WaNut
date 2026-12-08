using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WaNut.App.Services;
using WaNut.Core.Backups;
using WaNut.Core.Notifications;
using WaNut.Core.Remote;
using WaNut.Core.Settings;

namespace WaNut.App.ViewModels;

/// <summary>WaNut's own settings. One instance for the whole app, so every server tab sees a change at once.</summary>
public sealed partial class AppSettingsViewModel : ObservableObject
{
    private readonly AppSettingsStore _store;
    private readonly ThemeService _themeService;
    private readonly DiscordWebhook _webhook;
    private readonly SecretStore _secrets;
    private readonly IDialogService _dialogs;
    private AppSettings _saved;
    private bool _loading;

    public AppSettingsViewModel(AppSettingsStore store, ThemeService theme, DiscordWebhook webhook, SecretStore secrets, IDialogService dialogs)
    {
        _secrets = secrets;
        _dialogs = dialogs;
        _webhook = webhook;
        _store = store;
        _themeService = theme;
        var settings = store.Load();
        _saved = settings;
        _loading = true;
        AdvancedMode = settings.AdvancedMode;
        FoldSteps = settings.FoldSteps;
        BackupKeepCount = settings.Backups.KeepCount;
        BackupMaxAgeDays = settings.Backups.MaxAgeDays;
        BackupScheduleMinutes = settings.Backups.ScheduleMinutes;
        CheckForUpdates = settings.CheckForUpdates;
        Language = UiLanguages.Resolve(settings.Language);
        Theme = settings.Theme;
        SidebarCollapsed = settings.SidebarCollapsed;
        InviteNote = settings.InviteNote ?? string.Empty;
        CloseAction = settings.CloseAction;
        BackupCopyDir = settings.BackupCopyDir ?? string.Empty;
        DiscordWebhookUrl = settings.Discord.WebhookUrl ?? string.Empty;
        DiscordOnline = settings.Discord.Online;
        DiscordStopped = settings.Discord.Stopped;
        DiscordCrashed = settings.Discord.Crashed;
        DiscordPlayerJoined = settings.Discord.PlayerJoined;
        DiscordPlayerLeft = settings.Discord.PlayerLeft;
        DiscordBackupDone = settings.Discord.BackupDone;
        DiscordRestarting = settings.Discord.Restarting;
        DiscordShowPresence = settings.Discord.ShowPresence;
        VpsList = new ObservableCollection<VpsProfile>(settings.Vps);
        _loading = false;
    }

    [ObservableProperty]
    private bool _advancedMode;

    /// <summary>The loading strip in the main window is folded to its title line (<see cref="AppSettings.FoldSteps"/>).</summary>
    [ObservableProperty]
    private bool _foldSteps;

    [ObservableProperty]
    private int _backupKeepCount;

    [ObservableProperty]
    private int _backupMaxAgeDays;

    /// <summary>Minutes between backups while a server runs; 0 is off.</summary>
    [ObservableProperty]
    private int _backupScheduleMinutes;

    public IReadOnlyList<KeyValuePair<int, string>> BackupSchedules { get; } = BackupRules.ScheduleChoices
        .Select(minutes => new KeyValuePair<int, string>(minutes, Resources.Text.Get(minutes == 0 ? "Backups_ScheduleOff" : $"Backups_ScheduleEvery{minutes}")))
        .ToList();

    [ObservableProperty]
    private bool _checkForUpdates;

    [ObservableProperty]
    private string? _errorText;

    /// <summary>A culture name from <see cref="UiLanguages"/>. Applied the next time WaNut starts.</summary>
    [ObservableProperty]
    private string _language = UiLanguages.English;

    /// <summary>Each language under its own name, so someone who can't read the current one can still find theirs.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Languages { get; } =
    [
        new(UiLanguages.English, Resources.Text.Get("Language_English")),
        new(UiLanguages.TraditionalChinese, Resources.Text.Get("Language_ZhTw")),
    ];

    [ObservableProperty]
    private ThemeChoice _theme;

    /// <summary>The server list's folded state, kept so the window opens the way it was left.</summary>
    [ObservableProperty]
    private bool _sidebarCollapsed;

    partial void OnSidebarCollapsedChanged(bool value) => Save();

    /// <summary>Remembered for every server's invite card: hosts usually use one VPN network.</summary>
    [ObservableProperty]
    private string _inviteNote = string.Empty;

    partial void OnInviteNoteChanged(string value) => Save();

    [ObservableProperty]
    private CloseAction _closeAction;

    public IReadOnlyList<KeyValuePair<CloseAction, string>> CloseActions { get; } =
    [
        new(Core.Settings.CloseAction.Ask, Resources.Text.Get("Close_ActionAsk")),
        new(Core.Settings.CloseAction.Tray, Resources.Text.Get("Close_ActionTray")),
        new(Core.Settings.CloseAction.Stop, Resources.Text.Get("Close_ActionStop")),
    ];

    partial void OnCloseActionChanged(CloseAction value) => Save();

    /// <summary>Where every backup is also copied; empty for nowhere.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackupCopyDir))]
    private string _backupCopyDir = string.Empty;

    public bool HasBackupCopyDir => BackupCopyDir.Trim().Length > 0;

    partial void OnBackupCopyDirChanged(string value) => Save();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiscordUrlInvalid))]
    [NotifyCanExecuteChangedFor(nameof(SendDiscordTestCommand))]
    private string _discordWebhookUrl = string.Empty;

    [ObservableProperty]
    private bool _discordOnline;

    [ObservableProperty]
    private bool _discordStopped;

    [ObservableProperty]
    private bool _discordCrashed;

    [ObservableProperty]
    private bool _discordPlayerJoined;

    [ObservableProperty]
    private bool _discordPlayerLeft;

    [ObservableProperty]
    private bool _discordBackupDone;

    [ObservableProperty]
    private bool _discordRestarting;

    [ObservableProperty]
    private bool _discordShowPresence;

    [ObservableProperty]
    private string? _discordTestText;

    public bool DiscordUrlInvalid => DiscordWebhookUrl.Trim().Length > 0 && !DiscordWebhook.IsValidUrl(DiscordWebhookUrl);

    public DiscordSettings Discord => new()
    {
        WebhookUrl = DiscordWebhookUrl.Trim().Length == 0 ? null : DiscordWebhookUrl.Trim(),
        Online = DiscordOnline,
        Stopped = DiscordStopped,
        Crashed = DiscordCrashed,
        PlayerJoined = DiscordPlayerJoined,
        PlayerLeft = DiscordPlayerLeft,
        BackupDone = DiscordBackupDone,
        Restarting = DiscordRestarting,
        ShowPresence = DiscordShowPresence,
    };

    partial void OnDiscordWebhookUrlChanged(string value) => Save();

    partial void OnDiscordOnlineChanged(bool value) => Save();

    partial void OnDiscordStoppedChanged(bool value) => Save();

    partial void OnDiscordCrashedChanged(bool value) => Save();

    partial void OnDiscordPlayerJoinedChanged(bool value) => Save();

    partial void OnDiscordPlayerLeftChanged(bool value) => Save();

    partial void OnDiscordBackupDoneChanged(bool value) => Save();

    partial void OnDiscordRestartingChanged(bool value) => Save();

    partial void OnDiscordShowPresenceChanged(bool value) => Save();

    [RelayCommand(CanExecute = nameof(CanSendDiscordTest))]
    private async Task SendDiscordTestAsync()
    {
        DiscordTestText = Resources.Text.Get("Discord_Sending");
        try
        {
            await _webhook.SendAsync(DiscordWebhookUrl, Resources.Text.Get("Discord_TestMessage"));
            DiscordTestText = Resources.Text.Get("Discord_TestSent");
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or ArgumentException)
        {
            DiscordTestText = string.Format(Resources.Text.Get("Discord_TestFailed"), e.Message);
        }
    }

    private bool CanSendDiscordTest() => DiscordWebhook.IsValidUrl(DiscordWebhookUrl);

    public IReadOnlyList<KeyValuePair<ThemeChoice, string>> Themes { get; } =
    [
        new(ThemeChoice.System, Resources.Text.Get("AppSettings_ThemeSystem")),
        new(ThemeChoice.Light, Resources.Text.Get("AppSettings_ThemeLight")),
        new(ThemeChoice.Dark, Resources.Text.Get("AppSettings_ThemeDark")),
    ];

    /// <summary>The user's own Linux hosts. Shown only in advanced mode.</summary>
    public ObservableCollection<VpsProfile> VpsList { get; }

    [RelayCommand]
    private void AddVps()
    {
        if (_dialogs.ShowVps(null) is { } added)
        {
            VpsList.Add(added);
            Save();
        }
    }

    [RelayCommand]
    private void EditVps(VpsProfile profile)
    {
        var index = VpsList.IndexOf(profile);
        if (index >= 0 && _dialogs.ShowVps(profile) is { } changed)
        {
            VpsList[index] = changed;
            Save();
        }
    }

    /// <summary>Keeps the RAM a VPS reported at a start, so the Server tab's slider fits it. Saves only on a change.</summary>
    public void RememberVpsMemory(string id, long memoryMb)
    {
        if (memoryMb > 0)
        {
            UpdateVps(id, v => v with { MemoryMb = memoryMb });
        }
    }

    /// <summary>Changes one saved VPS, such as what a start learned about it. Saves only when something changed.</summary>
    public void UpdateVps(string id, Func<VpsProfile, VpsProfile> change)
    {
        var index = VpsList.ToList().FindIndex(v => v.Id == id);
        if (index >= 0 && change(VpsList[index]) is var changed && changed != VpsList[index])
        {
            VpsList[index] = changed;
            Save();
        }
    }

    [RelayCommand]
    private void RemoveVps(VpsProfile profile)
    {
        if (!_dialogs.Confirm(string.Format(Resources.Text.Get("Vps_RemoveQuestion"), profile.Name)))
        {
            return;
        }

        VpsList.Remove(profile);
        Save();
        try
        {
            _secrets.DeleteAll(profile.Id);
        }
        catch (IOException e)
        {
            ErrorText = string.Format(Resources.Text.Get("Settings_SaveFailed"), e.Message);
        }
    }

    public BackupRules BackupRules => new() { KeepCount = BackupKeepCount, MaxAgeDays = BackupMaxAgeDays, ScheduleMinutes = BackupScheduleMinutes };

    public bool WasFirewallAsked(string javaExe) => _saved.FirewallAsked.Contains(javaExe, StringComparer.OrdinalIgnoreCase);

    public void MarkFirewallAsked(string javaExe)
    {
        if (!WasFirewallAsked(javaExe))
        {
            _saved = _saved with { FirewallAsked = [.. _saved.FirewallAsked, javaExe] };
            Save();
        }
    }

    public bool GuideIntroDone => _saved.GuideIntroDone;

    public bool GuideTabsDone => _saved.GuideTabsDone;

    /// <summary>Raised by "Show the guide again"; the main window runs the whole tour from the start.</summary>
    public event EventHandler? GuideRequested;

    public void RequestGuide() => GuideRequested?.Invoke(this, EventArgs.Empty);

    public void SaveGuideProgress(bool introDone, bool tabsDone)
    {
        _saved = _saved with { GuideIntroDone = introDone, GuideTabsDone = tabsDone };
        Save();
    }

    partial void OnAdvancedModeChanged(bool value) => Save();

    partial void OnFoldStepsChanged(bool value) => Save();

    partial void OnCheckForUpdatesChanged(bool value) => Save();

    partial void OnBackupScheduleMinutesChanged(int value) => Save();

    partial void OnLanguageChanged(string value) => Save();

    partial void OnThemeChanged(ThemeChoice value)
    {
        if (!_loading)
        {
            _themeService.Choice = value;
        }

        Save();
    }

    partial void OnBackupKeepCountChanged(int oldValue, int newValue)
    {
        if (!_loading && !BackupRules.IsValidKeepCount(newValue))
        {
            // An out-of-range number snaps back instead of being saved.
            _loading = true;
            BackupKeepCount = oldValue;
            _loading = false;
            return;
        }

        Save();
    }

    partial void OnBackupMaxAgeDaysChanged(int oldValue, int newValue)
    {
        if (!_loading && !BackupRules.IsValidMaxAgeDays(newValue))
        {
            _loading = true;
            BackupMaxAgeDays = oldValue;
            _loading = false;
            return;
        }

        Save();
    }

    private void Save()
    {
        if (_loading)
        {
            return;
        }

        try
        {
            _saved = _saved with
            {
                AdvancedMode = AdvancedMode,
                FoldSteps = FoldSteps,
                Backups = BackupRules,
                CheckForUpdates = CheckForUpdates,
                Language = Language,
                Theme = Theme,
                SidebarCollapsed = SidebarCollapsed,
                InviteNote = InviteNote.Trim().Length == 0 ? null : InviteNote.Trim(),
                Discord = Discord,
                CloseAction = CloseAction,
                BackupCopyDir = HasBackupCopyDir ? BackupCopyDir.Trim() : null,
                Vps = [.. VpsList],
            };
            _store.Save(_saved);
            ErrorText = null;
        }
        catch (IOException e)
        {
            ErrorText = string.Format(Resources.Text.Get("Settings_SaveFailed"), e.Message);
        }
    }
}
