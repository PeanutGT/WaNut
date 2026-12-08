using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Renci.SshNet.Common;
using WaNut.App.Resources;
using WaNut.App.Services;
using WaNut.Core.Remote;
using WaNut.Core.Remote.Files;
using WaNut.Core.Remote.Manage;
using WaNut.Core.Workspace;

namespace WaNut.App.ViewModels;

/// <summary>
/// One VPS in the main window's sidebar and its page: whether it answers, its load, memory and disk, what WaNut keeps
/// in ~/wanut and which server folders are on it. Read when the page opens and on Refresh, never in the background.
/// </summary>
public sealed partial class VpsHostViewModel(VpsProfile profile, VpsConnector connector, Func<IReadOnlyList<ServerViewModel>> servers, IDialogService dialogs) : ObservableObject
{
    /// <summary>The ~/wanut folders with a name of their own; anything else shows its folder name.</summary>
    private static readonly string[] KnownFolders = ["servers", "java", "bridge", "trash"];

    private CancellationTokenSource? _refresh;

    public VpsProfile Profile { get; private set; } = profile;

    public string Id => Profile.Id;

    public string Name => string.IsNullOrWhiteSpace(Profile.Name) ? Profile.Host : Profile.Name;

    public string Address => Profile.Port == VpsProfile.DefaultPort ? Profile.Host : $"{Profile.Host}:{Profile.Port}";

    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyCanExecuteChangedFor(nameof(RunCleanupCommand), nameof(RestoreCommand), nameof(EmptyTrashCommand), nameof(RestartBridgeCommand))]
    private bool _isLoading;

    /// <summary>What the last clean-up, restore or automatic trash purge did; null when nothing happened.</summary>
    [ObservableProperty]
    private string? _cleanupStatus;

    public ObservableCollection<VpsCleanupItemViewModel> CleanupItems { get; } = [];

    public ObservableCollection<VpsTrashRowViewModel> TrashItems { get; } = [];

    public bool HasCleanupItems => CleanupItems.Count > 0;

    public bool HasTrash => TrashItems.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(HasError))]
    private string? _errorText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus), nameof(StatusText), nameof(LatencyText), nameof(UptimeText), nameof(LoadText),
        nameof(IsBusy), nameof(MemoryText), nameof(MemoryFraction), nameof(DiskText), nameof(DiskFraction), nameof(IsDiskLow), nameof(DiskFreeText), nameof(LowDiskText),
        nameof(WaNutText), nameof(JavaText), nameof(BridgeText), nameof(HasOrphans))]
    private VpsStatus? _status;

    public bool HasStatus => Status is not null;

    public bool HasError => ErrorText is not null;

    /// <summary>The sidebar's second line: checking, can't reach, or how full the disk is.</summary>
    public string? StatusText =>
        IsLoading ? Text.Get("VpsHost_Checking")
        : ErrorText is not null ? Text.Get("VpsHost_Unreachable")
        : Status is { } s ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_SidebarStatus"), ByteSize.Format(s.DiskFreeBytes))
        : null;

    public string LatencyText => Status?.Latency is { } latency
        ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_Latency"), (int)latency.TotalMilliseconds)
        : Text.Get("VpsHost_Unknown");

    public string UptimeText => Status is { } s
        ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_UptimeValue"), (int)s.Uptime.TotalDays, s.Uptime.Hours)
        : Text.Get("VpsHost_Unknown");

    public string LoadText => Status is { Cpus: > 0 } s
        ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_LoadValue"), s.Load / s.Cpus)
        : Text.Get("VpsHost_Unknown");

    /// <summary>More work queued than there are CPU cores.</summary>
    public bool IsBusy => Status is { Cpus: > 0 } s && s.Load > s.Cpus;

    public string MemoryText => Status is { } s
        ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_UsedOf"), ByteSize.Format(s.MemoryUsedBytes), ByteSize.Format(s.MemoryTotalBytes))
        : Text.Get("VpsHost_Unknown");

    public double MemoryFraction => Status is { MemoryTotalBytes: > 0 } s ? (double)s.MemoryUsedBytes / s.MemoryTotalBytes : 0;

    public string DiskText => Status is { } s
        ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_DiskValue"), ByteSize.Format(s.DiskFreeBytes), ByteSize.Format(s.DiskTotalBytes))
        : Text.Get("VpsHost_Unknown");

    public double DiskFraction => Status is { DiskTotalBytes: > 0 } s ? (double)s.DiskUsedBytes / s.DiskTotalBytes : 0;

    /// <summary>Less than 10 % or 2 GB left, the same bar the low-disk banner will use.</summary>
    /// <summary>Less than 10 % or 2 GB left, from the full status or the quick disk check at start.</summary>
    public bool IsDiskLow => (Status ?? DiskCheck)?.IsDiskLow == true;

    public string DiskFreeText => (Status ?? DiskCheck) is { } s ? ByteSize.Format(s.DiskFreeBytes) : Text.Get("VpsHost_Unknown");

    public string LowDiskText => string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_LowDiskBanner"), Name, DiskFreeText);

    /// <summary>Only the disk line, read once when WaNut starts so a nearly full VPS shows up without opening its page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskLow), nameof(DiskFreeText), nameof(LowDiskText))]
    private VpsStatus? _diskCheck;

    /// <summary>The Discord bridge services on this VPS, each with a Restart button.</summary>
    public ObservableCollection<VpsBridgeRowViewModel> BridgeRows { get; } = [];

    /// <summary>
    /// Reads the free disk space once, quietly: a failure leaves the page as it was, since nobody asked for this.
    /// Skipped when the full status is already there.
    /// </summary>
    public async Task CheckDiskAsync()
    {
        if (Status is not null || IsLoading)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await using var session = new VpsSession(connector, Profile);
            var result = await session.RunAsync(VpsStatusProbe.DiskCommand, cancellationToken: timeout.Token);
            DiskCheck = VpsStatusProbe.Parse(result.Output);
        }
        catch (Exception e) when (e is SshException or IOException or InvalidOperationException or OperationCanceledException
            or System.Net.Sockets.SocketException or VpsUnreachableException or VpsLoginException or HostKeyException)
        {
            // The page says what is wrong once it is opened.
        }
    }

    public string WaNutText => Status is { } s ? ByteSize.Format(s.WaNutBytes) : Text.Get("VpsHost_Unknown");

    public string JavaText => Status is { Java.Count: > 0 } s
        ? string.Join(Text.Get("Main_NameSeparator"), s.Java.Select(j => $"{j.Name} ({ByteSize.Format(j.Bytes)})"))
        : Text.Get("VpsHost_NoJava");

    public string BridgeText => Status switch
    {
        null => Text.Get("VpsHost_Unknown"),
        { BridgeUnits.Count: > 0 } s => string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_BridgeServices"),
            s.BridgeUnits.Count(b => b.IsActive), s.BridgeUnits.Count),
        { BridgeProcessRunning: true } => Text.Get("VpsHost_BridgeProcess"),
        _ => Text.Get("VpsHost_NoBridge"),
    };

    public bool HasOrphans => ServerRows.Any(r => r.IsOrphan);

    public ObservableCollection<VpsServerRowViewModel> ServerRows { get; } = [];

    public ObservableCollection<VpsFolderRowViewModel> FolderRows { get; } = [];

    /// <summary>Takes a changed profile from App settings; the next refresh uses it.</summary>
    public void Update(VpsProfile changed)
    {
        Profile = changed;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Address));
        OnPropertyChanged(nameof(Initial));
    }

    /// <summary>Reads the status once, unless it was read already or is being read.</summary>
    public void EnsureLoaded()
    {
        if (Status is null && !IsLoading)
        {
            _ = RefreshAsync();
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(null);

    private bool CanRunCleanup() => !IsLoading && CleanupItems.Any(i => i.IsChecked);

    [RelayCommand(CanExecute = nameof(CanRunCleanup))]
    private async Task RunCleanupAsync()
    {
        var selected = CleanupItems.Where(i => i.IsChecked).Select(i => i.Item).ToList();
        var deleted = selected.Where(i => i.Kind != VpsCleanupKind.OrphanServer).Sum(i => i.Bytes);
        var trashed = selected.Count(i => i.Kind == VpsCleanupKind.OrphanServer);
        var ask = string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_CleanupConfirm"), selected.Count, Name, ByteSize.Format(deleted))
            + (trashed > 0 ? " " + string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_CleanupConfirmTrash"), trashed, VpsCleanup.TrashDays) : string.Empty);
        if (selected.Count == 0 || !dialogs.Confirm(ask))
        {
            return;
        }

        await RunAsync(async (session, token) =>
        {
            var result = await VpsCleanup.ExecuteAsync(session, selected, token);
            return Describe(result);
        });
    }

    private bool CanChangeTrash() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanChangeTrash))]
    private Task RestartBridgeAsync(VpsBridgeRowViewModel? row) => row is null ? Task.CompletedTask : RunAsync(async (session, token) =>
    {
        var result = await session.RunAsync(VpsBridgeControl.RestartCommand(row.Unit.Name), cancellationToken: token);
        return string.Format(CultureInfo.CurrentCulture, Text.Get(result.ExitStatus == 0 ? "VpsHost_BridgeRestarted" : "VpsHost_BridgeRestartFailed"), row.Title);
    });

    /// <summary>Selects the server and opens its Files tab.</summary>
    [RelayCommand]
    private static void OpenFiles(VpsServerRowViewModel? row) => row?.Server?.RequestTab(ServerTab.Files);

    [RelayCommand(CanExecute = nameof(CanChangeTrash))]
    private Task RestoreAsync(VpsTrashRowViewModel? row) => row is null ? Task.CompletedTask : RunAsync(async (session, token) =>
        await VpsCleanup.RestoreAsync(session, row.Entry, token)
            ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_Restored"), row.Entry.OriginalName)
            : string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_RestoreRefused"), row.Entry.OriginalName));

    [RelayCommand(CanExecute = nameof(CanChangeTrash))]
    private async Task EmptyTrashAsync()
    {
        var items = TrashItems.Select(t => new VpsCleanupItem(VpsCleanupKind.ExpiredTrash, t.Entry.Name, t.Entry.Bytes, true)).ToList();
        if (items.Count == 0 || !dialogs.Confirm(string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_EmptyTrashConfirm"), items.Count, ByteSize.Format(items.Sum(i => i.Bytes)))))
        {
            return;
        }

        await RunAsync(async (session, token) => Describe(await VpsCleanup.ExecuteAsync(session, items, token)));
    }

    /// <summary>
    /// Opens one connection, runs <paramref name="action"/> when given, then reads everything again: status, clean-up
    /// suggestions and trash. Trash past its days is emptied on the way (decision 4A).
    /// </summary>
    private async Task RunAsync(Func<VpsSession, CancellationToken, Task<string?>>? action)
    {
        _refresh?.Cancel();
        using var refresh = _refresh = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        IsLoading = true;
        ErrorText = null;
        string? done = null;
        try
        {
            await using var session = new VpsSession(connector, Profile);
            if (action is not null)
            {
                done = await action(session, refresh.Token);
            }

            var status = await VpsStatusProbe.ReadAsync(session, refresh.Token);
            var known = KnownServers();
            var scan = await VpsCleanup.ScanAsync(session, refresh.Token);
            var expired = VpsCleanup.Plan(scan, known, DateTime.UtcNow).Where(i => i.Kind == VpsCleanupKind.ExpiredTrash).ToList();
            if (expired.Count > 0)
            {
                var purged = await VpsCleanup.ExecuteAsync(session, expired, refresh.Token);
                done ??= string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_TrashPurged"), purged.Done, ByteSize.Format(purged.FreedBytes));
                scan = await VpsCleanup.ScanAsync(session, refresh.Token);
            }

            Show(status);
            ShowCleanup(scan, known);
            CleanupStatus = done;
        }
        catch (OperationCanceledException) when (_refresh != refresh)
        {
            // A newer refresh took over.
        }
        catch (HostKeyException e)
        {
            ErrorText = string.Format(Text.Get(e.Changed ? "Vps_HostKeyChangedRefused" : "Vps_HostKeyNotTrusted"), e.Fingerprint);
        }
        catch (VpsLoginException e)
        {
            ErrorText = Text.Get($"Vps_Login{e.Failure}");
        }
        catch (VpsUnreachableException e)
        {
            ErrorText = string.Format(Text.Get("Vps_Unreachable"), e.InnerException?.Message);
        }
        catch (OperationCanceledException)
        {
            ErrorText = Text.Get("VpsHost_TimedOut");
        }
        catch (Exception e) when (e is SshException or IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            ErrorText = string.Format(Text.Get("Vps_TestFailed"), e.Message);
        }
        finally
        {
            if (_refresh == refresh)
            {
                _refresh = null;
                IsLoading = false;
            }
        }
    }

    private List<VpsKnownServer> KnownServers() =>
        [.. servers().Where(s => s.Metadata.VpsId == Id).Select(s => new VpsKnownServer(s.Id, s.Metadata.JavaMajor, s.IsPreparing))];

    private void ShowCleanup(IReadOnlyList<VpsScanEntry> scan, IReadOnlyList<VpsKnownServer> known)
    {
        var names = servers().ToDictionary(s => s.Id, s => s.Name);
        CleanupItems.Clear();
        foreach (var item in VpsCleanup.Plan(scan, known, DateTime.UtcNow).Where(i => i.Kind != VpsCleanupKind.ExpiredTrash))
        {
            CleanupItems.Add(new VpsCleanupItemViewModel(item, names.GetValueOrDefault(item.Name), RunCleanupCommand.NotifyCanExecuteChanged));
        }

        TrashItems.Clear();
        foreach (var entry in VpsCleanup.Trash(scan, DateTime.UtcNow))
        {
            TrashItems.Add(new VpsTrashRowViewModel(entry));
        }

        OnPropertyChanged(nameof(HasCleanupItems));
        OnPropertyChanged(nameof(HasTrash));
        RunCleanupCommand.NotifyCanExecuteChanged();
    }

    private static string Describe(VpsCleanupResult result)
    {
        var text = string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_CleanupDone"), result.Done, ByteSize.Format(result.FreedBytes));
        return result.Skipped > 0 ? text + " " + string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_CleanupSkipped"), result.Skipped) : text;
    }

    /// <summary>Called when a server starts or stops, so its row shows the right state without asking the VPS again.</summary>
    public void RefreshServerStates()
    {
        if (Status is { } status)
        {
            FillServers(status);
        }
    }

    private void Show(VpsStatus status)
    {
        FillServers(status);
        var rows = status.Folders
            .Select(f => (Name: FolderName(f.Name), f.Bytes))
            .Prepend((Name: FolderName("servers"), Bytes: status.Servers.Sum(s => s.Bytes)))
            .Where(r => r.Bytes > 0)
            .OrderByDescending(r => r.Bytes)
            .ToList();
        var names = servers().ToDictionary(s => s.Id, s => s.Name);
        BridgeRows.Clear();
        foreach (var unit in status.BridgeUnits.Where(u => VpsBridgeControl.IsBridgeUnit(u.Name)))
        {
            BridgeRows.Add(new VpsBridgeRowViewModel(unit, VpsBridgeControl.ServerIdOf(unit.Name) is { } id ? names.GetValueOrDefault(id) : null));
        }

        var total = Math.Max(status.WaNutBytes, 1);
        FolderRows.Clear();
        foreach (var row in rows)
        {
            FolderRows.Add(new VpsFolderRowViewModel(row.Name, row.Bytes, (double)row.Bytes / total));
        }

        Status = status;
    }

    private void FillServers(VpsStatus status)
    {
        var mine = servers().Where(s => s.Metadata.VpsId == Id).ToList();
        var names = mine.ToDictionary(s => s.Id, s => s.Name);
        ServerRows.Clear();
        foreach (var entry in VpsStatusProbe.ServerEntries(status, names))
        {
            ServerRows.Add(new VpsServerRowViewModel(entry, mine.FirstOrDefault(s => s.Id == entry.Id)));
        }

        OnPropertyChanged(nameof(HasOrphans));
    }

    private static string FolderName(string folder) =>
        KnownFolders.Contains(folder) ? Text.Get($"VpsHost_Folder_{folder}") : folder;
}
