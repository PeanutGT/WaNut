using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WaNut.App.Resources;
using WaNut.App.Services;
using WaNut.Core.Backups;
using WaNut.Core.Collections;
using WaNut.Core.Downloads;
using WaNut.Core.Hosting;
using WaNut.Core.Mods;
using WaNut.Core.Storage;

namespace WaNut.App.ViewModels;

/// <summary>
/// The Mods tab: the jars in the server's mods (Fabric, Forge, NeoForge) or plugins (Paper) folder, and a Modrinth search limited to
/// the server's loader and Minecraft version. Installing and removing wait until the server is stopped, because
/// Windows locks the jars of a running server and new ones only load on start. While the newest files are on the VPS
/// (<see cref="ServerViewModel.EditsOnVps"/>) every change goes straight there, even while it runs.
/// </summary>
public sealed partial class ModsViewModel : ObservableObject
{
    private readonly ServerViewModel _server;
    private readonly ModLibrary _library;
    private readonly IDialogService _dialogs;
    private readonly BackupStore _backups;
    private CancellationTokenSource? _search;
    private CancellationTokenSource? _updateCheck;
    private bool _searched;
    private bool _updatesChecked;

    /// <summary>Newer releases of installed jars, by file name, from the last update check.</summary>
    private Dictionary<string, ModUpdate> _updates = new(StringComparer.OrdinalIgnoreCase);

    public ModsViewModel(ServerViewModel server, ModLibrary library, IDialogService dialogs, BackupStore backups)
    {
        _server = server;
        _library = library;
        _dialogs = dialogs;
        _backups = backups;
        Reload();
    }

    public IReadOnlyList<KeyValuePair<ModSort, string>> SortOptions { get; } =
    [
        new(ModSort.Relevance, Text.Get("Mods_SortRelevance")),
        new(ModSort.Downloads, Text.Get("Mods_SortDownloads")),
        new(ModSort.Newest, Text.Get("Mods_SortNewest")),
        new(ModSort.Updated, Text.Get("Mods_SortUpdated")),
    ];

    /// <summary>Best match by default; with no search words that means most downloaded, as on modrinth.com.</summary>
    [ObservableProperty]
    private ModSort _sort = ModSort.Relevance;

    partial void OnSortChanged(ModSort value)
    {
        if (_searched)
        {
            _ = SearchAsync();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateStatusText))]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateStatusText))]
    private string? _updateCheckError;

    public int UpdateCount => _updates.Count;

    public bool HasUpdates => _updates.Count > 0;

    /// <summary>The line above the installed list: checking, how many updates, up to date, or why the check failed.</summary>
    public string? UpdateStatusText =>
        IsCheckingUpdates ? Text.Get("Mods_CheckingUpdates")
        : UpdateCheckError is { } error ? string.Format(Text.Get("Mods_UpdateCheckFailed"), error)
        : !_updatesChecked || Installed.Count == 0 ? null
        : _updates.Count > 0 ? string.Format(Text.Get("Mods_UpdatesAvailable"), _updates.Count)
        : Text.Get("Mods_UpToDate");

    private ModUpdate? UpdateFor(InstalledMod mod) => _updates.GetValueOrDefault(mod.FileName) is { } u && u.Mod == mod ? u : null;

    /// <summary>Kept in place on reload, so only mods that came or went animate (docs/design.md, section 6).</summary>
    public ObservableCollection<InstalledModViewModel> Installed { get; } = [];

    public ObservableCollection<ModResultViewModel> Results { get; } = [];

    /// <summary>Null for Vanilla, which loads neither mods nor plugins.</summary>
    public ModPlatform? Platform => ModPlatform.For(_server.Metadata.Type);

    public bool IsSupported => Platform is not null;

    private bool IsPlugins => Platform?.Kind == ModKind.Plugin;

    public string Header => Text.Get(IsPlugins ? "Server_TabPlugins" : "Server_TabMods");

    public string InstalledHeader => string.Format(Text.Get(IsPlugins ? "Mods_InstalledPlugins" : "Mods_InstalledMods"), Installed.Count);

    public string EmptyText => Text.Get(IsPlugins ? "Mods_EmptyPlugins" : "Mods_EmptyMods");

    public string FindHeader => Text.Get(IsPlugins ? "Mods_FindPlugins" : "Mods_FindMods");

    public string FilterText => string.Format(Text.Get(IsPlugins ? "Mods_FilterPlugins" : "Mods_FilterMods"), _server.Metadata.MinecraftVersion, Text.Get($"CreateServer_Type{_server.Metadata.Type}"));

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoResults))]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMore))]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    private int _totalHits;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(CanChange), nameof(CanDrop))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(RemoveCommand), nameof(UpdateCommand), nameof(UpdateAllCommand), nameof(InstallSelectedCommand))]
    private string? _workText;

    [ObservableProperty]
    private double _workFraction;

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    private string? _doneText;

    public bool IsWorking => WorkText is not null;

    public bool CanChange => (_server.Status == ServerStatus.Stopped || OnTheVps) && !_server.IsPreparing && !IsWorking;

    public bool ShowStopToChange => IsSupported && _server.IsRunning && !OnTheVps;

    /// <summary>Changes go straight to the VPS copy (<see cref="ServerViewModel.EditsOnVps"/>).</summary>
    private bool OnTheVps => _server.EditsOnVps;

    /// <summary>Above the list while it shows the VPS copy: where changes go, and when a running server picks them up.</summary>
    public string? VpsNoteText => !IsSupported || !OnTheVps ? null : Text.Get(_server.IsRunning ? "Mods_OnVpsRunning" : "Mods_OnVps");

    public bool ShowVpsNote => VpsNoteText is not null;

    /// <summary>Counts reloads, so an older VPS listing that answers late doesn't replace a newer one.</summary>
    private int _reloads;

    public bool CanLoadMore => Results.Count < TotalHits;

    public bool ShowNoResults => _searched && !IsSearching && Results.Count == 0;

    /// <summary>Rereads the folder; after a type change the old results are for the wrong loader, so they go too.</summary>
    public void Reload()
    {
        var reload = ++_reloads;
        _listedOnVps = OnTheVps;
        if (OnTheVps && Platform is { } vpsPlatform)
        {
            _ = ReloadFromVpsAsync(vpsPlatform, reload);
            return;
        }

        var installed = new List<InstalledMod>();
        if (Platform is { } platform)
        {
            try
            {
                installed.AddRange(_library.ListInstalled(_server.InstanceDir, platform));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ErrorText = string.Format(Text.Get("Mods_ListFailed"), platform.FolderName, e.Message);
            }
        }

        Show(installed);
    }

    /// <summary>Lists the VPS copy's folder; nothing comes back to this PC.</summary>
    private async Task ReloadFromVpsAsync(ModPlatform platform, int reload)
    {
        IReadOnlyList<InstalledMod> installed;
        try
        {
            await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
            installed = await _library.ListInstalledAsync(files, platform);
        }
        catch (Exception e) when (ServerController.IsVpsProblem(e))
        {
            if (reload == _reloads)
            {
                ErrorText = string.Format(Text.Get("Mods_ListFailed"), platform.FolderName, Reason(e));
            }

            return;
        }

        if (reload == _reloads && OnTheVps)
        {
            Show(installed);
        }
    }

    private void Show(IReadOnlyList<InstalledMod> installed)
    {
        ListSync.Sync(Installed, installed, m => m.FileName, i => i.Mod.FileName, m => new InstalledModViewModel(m, UpdateFor(m)),
            StringComparer.OrdinalIgnoreCase, isCurrent: (i, m) => i.Mod == m && i.Update == UpdateFor(m));
        var installedIds = InstalledProjectIds();
        foreach (var result in Results)
        {
            result.IsInstalled = installedIds.Contains(result.Hit.ProjectId);
        }

        OnResultSelectionChanged();

        OnPropertyChanged(nameof(InstalledHeader));
        OnPropertyChanged(nameof(UpdateStatusText));
        UpdateCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The server changed type or version: everything on the tab depends on it.</summary>
    internal void OnTypeOrVersionChanged()
    {
        _search?.Cancel();
        _updateCheck?.Cancel();
        Results.Clear();
        TotalHits = 0;
        _searched = false;
        _updatesChecked = false;
        _updates = new(StringComparer.OrdinalIgnoreCase);
        UpdateCheckError = null;
        IsCheckingUpdates = false;
        ErrorText = null;
        DoneText = null;
        Reload();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>The tab was opened: rescan the folder (files may have changed in Explorer) and show popular projects the first time.</summary>
    public void OnShown()
    {
        if (IsWorking)
        {
            return;
        }

        Reload();
        if (IsSupported && !_searched && !IsSearching)
        {
            _ = SearchAsync();
        }

        if (IsSupported && !_updatesChecked && !IsCheckingUpdates)
        {
            _ = CheckUpdatesAsync();
        }
    }

    /// <summary>Asks Modrinth for newer releases of every installed jar; quiet unless it finds some or fails.</summary>
    private async Task CheckUpdatesAsync()
    {
        if (Platform is not { } platform || Installed.Count == 0)
        {
            _updates = new(StringComparer.OrdinalIgnoreCase);
            _updatesChecked = true;
            Reload();
            return;
        }

        _updateCheck?.Cancel();
        var check = _updateCheck = new CancellationTokenSource();
        UpdateCheckError = null;
        IsCheckingUpdates = true;
        try
        {
            var updates = await WithFilesAsync(
                files => _library.CheckUpdatesAsync(files, platform, _server.Metadata.MinecraftVersion, check.Token),
                () => _library.CheckUpdatesAsync(_server.InstanceDir, platform, _server.Metadata.MinecraftVersion, check.Token));
            _updates = updates.ToDictionary(u => u.Mod.FileName, StringComparer.OrdinalIgnoreCase);
            _updatesChecked = true;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or FormatException || ServerController.IsVpsProblem(e))
        {
            UpdateCheckError = Reason(e);
        }
        finally
        {
            if (_updateCheck == check)
            {
                IsCheckingUpdates = false;
            }
        }

        if (_updateCheck == check && !IsWorking)
        {
            Reload();
        }
    }

    /// <summary>The newest files went to the VPS or came back: the list shows the other copy now.</summary>
    internal void OnVpsStateChanged()
    {
        OnPropertyChanged(nameof(VpsNoteText));
        OnPropertyChanged(nameof(ShowVpsNote));
        OnServerStatusChanged();
        OpenFolderCommand.NotifyCanExecuteChanged();
        if (OnTheVps != _listedOnVps && !IsWorking)
        {
            _listedOnVps = OnTheVps;
            _updatesChecked = false;
            Reload();
        }
    }

    /// <summary>Which copy the list last came from, so only a real switch rereads it.</summary>
    private bool _listedOnVps;

    internal void OnServerStatusChanged()
    {
        OnPropertyChanged(nameof(VpsNoteText));
        OnPropertyChanged(nameof(ShowVpsNote));
        OnPropertyChanged(nameof(CanChange));
        OnPropertyChanged(nameof(CanDrop));
        OnPropertyChanged(nameof(ShowStopToChange));
        InstallSelectedCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        UpdateCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task SearchAsync() => LoadAsync(append: false);

    [RelayCommand(CanExecute = nameof(CanLoadMoreNow))]
    private Task LoadMoreAsync() => LoadAsync(append: true);

    private bool CanLoadMoreNow() => CanLoadMore && !IsSearching;

    private async Task LoadAsync(bool append)
    {
        if (Platform is not { } platform)
        {
            return;
        }

        _search?.Cancel();
        var search = _search = new CancellationTokenSource();
        ErrorText = null;
        IsSearching = true;
        try
        {
            var page = await _library.Modrinth.SearchAsync(platform, _server.Metadata.MinecraftVersion, Query, append ? Results.Count : 0, SearchSort, search.Token);
            if (!append)
            {
                Results.Clear();
                OnResultSelectionChanged();
            }

            var installedIds = InstalledProjectIds();
            foreach (var hit in page.Hits.Where(h => Results.All(r => r.Hit.ProjectId != h.ProjectId)))
            {
                var result = new ModResultViewModel(hit, installedIds.Contains(hit.ProjectId), showServerSide: !IsPlugins);
                result.SelectionChanged += OnResultSelectionChanged;
                Results.Add(result);
            }

            // A page with nothing new means Modrinth has no more, whatever its total said.
            TotalHits = page.Hits.Count == 0 ? Results.Count : page.TotalHits;
            _searched = true;
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            ErrorText = string.Format(Text.Get("Mods_SearchFailed"), e.Message);
        }
        finally
        {
            if (_search == search)
            {
                IsSearching = false;
                OnPropertyChanged(nameof(ShowNoResults));
                OnPropertyChanged(nameof(CanLoadMore));
                LoadMoreCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>Null lets Modrinth's own default apply: most downloaded when nothing is typed.</summary>
    private ModSort? SearchSort => Sort == ModSort.Relevance && Query.Trim().Length == 0 ? null : Sort;

    [RelayCommand(CanExecute = nameof(CanUpdate))]
    private Task UpdateAsync(InstalledModViewModel? item) =>
        item?.Update is { } update ? RunUpdatesAsync([update]) : Task.CompletedTask;

    private bool CanUpdate(InstalledModViewModel? item) => item is { HasUpdate: true } && CanChange;

    [RelayCommand(CanExecute = nameof(CanUpdateAll))]
    private Task UpdateAllAsync() => RunUpdatesAsync(Installed.Where(m => m.Update is not null).Select(m => m.Update!).ToList());

    private bool CanUpdateAll() => Installed.Any(m => m.HasUpdate) && CanChange;

    /// <summary>Backs up the world first (a new mod version can change blocks for good), then swaps the jars.</summary>
    private async Task RunUpdatesAsync(IReadOnlyList<ModUpdate> updates)
    {
        if (updates.Count == 0 || Platform is not { } platform)
        {
            return;
        }

        var names = string.Join(", ", updates.Select(u => u.Title));
        await RunAsync(Text.Get("Mods_BackingUp"), async progress =>
        {
            BackupInfo? backup;
            try
            {
                // On the VPS the old jars are packed with the world, since they don't come back to this PC.
                backup = await WithFilesAsync(
                    files => new ServerFolderBackups(_backups).CreateAsync(files, BackupReason.ModUpdate, [platform.FolderName]),
                    () => _backups.CreateAsync(_server.InstanceDir, BackupReason.ModUpdate, new Progress<double>(f => progress.Report(f * 0.3))));
            }
            catch (BackupException e)
            {
                throw new ModsProblem(string.Format(Text.Get("Mods_UpdateBackupFailed"), Text.Get($"Backups_Problem_{e.Problem}")));
            }
            catch (Exception e) when (e is InvalidDataException || ServerController.IsVpsProblem(e))
            {
                throw new ModsProblem(string.Format(Text.Get("Mods_UpdateBackupFailed"), Reason(e)));
            }

            WorkText = string.Format(Text.Get("Mods_Updating"), names);
            try
            {
                var fileProgress = new Progress<double>(f => progress.Report(0.3 + (f * 0.7)));
                var done = await WithFilesAsync(
                    files => _library.UpdateAsync(files, platform, updates, fileProgress),
                    () => _library.UpdateAsync(_server.InstanceDir, platform, updates, fileProgress));
                return string.Format(Text.Get(backup is null ? "Mods_UpdateDoneNoWorld" : "Mods_UpdateDone"), string.Join(", ", done));
            }
            catch (DownloadVerificationException)
            {
                throw new ModsProblem(string.Format(Text.Get("Mods_VerifyFailed"), names));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException || ServerController.IsVpsProblem(e))
            {
                throw new ModsProblem(string.Format(Text.Get("Mods_UpdateFailed"), names, Reason(e)));
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync(ModResultViewModel? item)
    {
        if (item is null || Platform is not { } platform)
        {
            return;
        }

        await RunAsync(string.Format(Text.Get("Mods_Installing"), item.Title), progress => InstallOneAsync(platform, item, null, progress));
    }

    /// <summary>Opens the details window; a version picked there is installed here, with its dependencies.</summary>
    [RelayCommand]
    private async Task DetailsAsync(ModResultViewModel? item)
    {
        if (item is null || Platform is not { } platform)
        {
            return;
        }

        var details = new ModDetailsViewModel(_library.Modrinth, item, platform, _server.Metadata.MinecraftVersion, CanChange);
        if (_dialogs.ShowModDetails(details) is { } version && CanInstall(item))
        {
            await RunAsync(string.Format(Text.Get("Mods_Installing"), item.Title), progress => InstallOneAsync(platform, item, version, progress));
        }
    }

    public int SelectedCount => Results.Count(r => r.IsSelected && !r.IsInstalled);

    public bool HasSelection => SelectedCount > 0;

    public string InstallSelectedText => string.Format(Text.Get("Mods_InstallSelected"), SelectedCount);

    private void OnResultSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(InstallSelectedText));
        InstallSelectedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanInstallSelected))]
    private async Task InstallSelectedAsync()
    {
        if (Platform is not { } platform)
        {
            return;
        }

        var items = Results.Where(r => r.IsSelected && !r.IsInstalled).ToList();
        await RunAsync(string.Format(Text.Get("Mods_Installing"), string.Join(", ", items.Select(i => i.Title))), async progress =>
        {
            var messages = new List<string>();
            var problems = new List<string>();
            for (var i = 0; i < items.Count; i++)
            {
                var step = i;
                WorkText = string.Format(Text.Get("Mods_InstallingMany"), i + 1, items.Count, items[i].Title);
                try
                {
                    messages.Add(await InstallOneAsync(platform, items[i], null, new Progress<double>(f => progress.Report((step + f) / items.Count))));
                    items[i].IsSelected = false;
                }
                catch (ModsProblem e)
                {
                    // One mod without a version for this server must not stop the others.
                    problems.Add(e.Message);
                }

                // Later items may have come in as dependencies of earlier ones.
                Reload();
            }

            if (problems.Count > 0)
            {
                ErrorText = string.Join(Environment.NewLine, problems);
            }

            return string.Join(Environment.NewLine, messages);
        });
    }

    private bool CanInstallSelected() => HasSelection && CanChange;

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var result in Results)
        {
            result.IsSelected = false;
        }
    }

    /// <summary>Jars dropped on the tab: copied in as they are and named from Modrinth when it knows them.</summary>
    public bool CanDrop => IsSupported && CanChange;

    public async Task AddJarsAsync(IReadOnlyList<string> paths)
    {
        if (Platform is not { } platform || !CanDrop || paths.Count == 0)
        {
            return;
        }

        await RunAsync(Text.Get("Mods_Adding"), async _ =>
        {
            JarAddResult result;
            try
            {
                result = await WithFilesAsync(
                    files => _library.AddJarsAsync(files, platform, paths),
                    () => _library.AddJarsAsync(_server.InstanceDir, platform, paths));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or FormatException || ServerController.IsVpsProblem(e))
            {
                throw new ModsProblem(string.Format(Text.Get("Mods_AddFailed"), Reason(e)));
            }

            var lines = new List<string>
            {
                result.Added.Count > 0 ? string.Format(Text.Get("Mods_AddDone"), string.Join(", ", result.Added)) : Text.Get("Mods_AddNothing"),
            };
            if (result.Skipped.Count > 0)
            {
                lines.Add(string.Format(Text.Get("Mods_AddSkipped"), string.Join(", ", result.Skipped)));
            }

            if (result.NotJars.Count > 0)
            {
                lines.Add(string.Format(Text.Get("Mods_AddNotJars"), string.Join(", ", result.NotJars)));
            }

            if (result.ClientOnly.Count > 0)
            {
                ErrorText = string.Format(Text.Get("Mods_AddClientOnly"), string.Join(", ", result.ClientOnly));
            }

            return string.Join(Environment.NewLine, lines);
        });
    }

    /// <summary>Installs one project (a chosen version, or the best one) and words the result; failures come back as <see cref="ModsProblem"/>.</summary>
    private async Task<string> InstallOneAsync(ModPlatform platform, ModResultViewModel item, ModVersion? version, IProgress<double> progress)
    {
        try
        {
            ModInstallResult result;
            try
            {
                result = await WithFilesAsync(
                    files => _library.InstallAsync(files, platform, _server.Metadata.MinecraftVersion, item.Hit.ProjectId, item.Title, progress: progress, chosenVersion: version),
                    () => _library.InstallAsync(_server.InstanceDir, platform, _server.Metadata.MinecraftVersion, item.Hit.ProjectId, item.Title, progress: progress, chosenVersion: version));
            }
            catch (IncompatibleModsException e)
            {
                if (!_dialogs.Confirm(string.Format(Text.Get("Mods_IncompatibleConfirm"), item.Title, string.Join(", ", e.Installed))))
                {
                    return string.Format(Text.Get("Mods_IncompatibleSkipped"), item.Title);
                }

                result = await WithFilesAsync(
                    files => _library.InstallAsync(files, platform, _server.Metadata.MinecraftVersion, item.Hit.ProjectId, item.Title, allowIncompatible: true, progress, chosenVersion: version),
                    () => _library.InstallAsync(_server.InstanceDir, platform, _server.Metadata.MinecraftVersion, item.Hit.ProjectId, item.Title, allowIncompatible: true, progress, chosenVersion: version));
            }

            var message = InstallMessage(item.Title, result);
            return result.Installed.Count > 0 && item.Hit.ClientSide == "required"
                ? message + Environment.NewLine + string.Format(Text.Get("Mods_ClientAlsoNeeded"), item.Title)
                : message;
        }
        catch (NoCompatibleVersionException)
        {
            throw new ModsProblem(string.Format(Text.Get("Mods_NoVersion"), item.Title, _server.Metadata.Type, _server.Metadata.MinecraftVersion));
        }
        catch (DownloadVerificationException)
        {
            throw new ModsProblem(string.Format(Text.Get("Mods_VerifyFailed"), item.Title));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or FormatException || ServerController.IsVpsProblem(e))
        {
            throw new ModsProblem(string.Format(Text.Get("Mods_InstallFailed"), item.Title, Reason(e)));
        }
    }

    private bool CanInstall(ModResultViewModel? item) => item is { IsInstalled: false } && CanChange;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync(InstalledModViewModel? item)
    {
        if (item is null || Platform is not { } platform
            || !_dialogs.Confirm(string.Format(Text.Get("Mods_RemoveConfirm"), item.Name, _server.Name)))
        {
            return;
        }

        await RunAsync(Text.Get("Mods_Removing"), async _ =>
        {
            try
            {
                await WithFilesAsync(
                    async files =>
                    {
                        await _library.RemoveAsync(files, platform, item.Mod);
                        return true;
                    },
                    () =>
                    {
                        _library.Remove(_server.InstanceDir, platform, item.Mod);
                        return Task.FromResult(true);
                    });
                return string.Format(Text.Get("Mods_Removed"), item.Name);
            }
            catch (Exception e) when (ServerController.IsVpsProblem(e))
            {
                throw new ModsProblem(string.Format(Text.Get("Mods_RemoveFailed"), item.Name, Reason(e)));
            }
        });
    }

    private bool CanRemove(InstalledModViewModel? item) => item is not null && CanChange;

    /// <summary>The folder on this PC is an older copy while the newest files are on the VPS (the Files tab shows those).</summary>
    private bool CanOpenFolder() => !OnTheVps;

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private void OpenFolder()
    {
        if (Platform is not { } platform)
        {
            return;
        }

        var dir = platform.FolderIn(_server.InstanceDir);
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ErrorText = string.Format(Text.Get("Mods_OpenFailed"), e.Message);
        }
    }

    [RelayCommand]
    private void OpenPage(ModResultViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.Hit.PageUrl.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ErrorText = string.Format(Text.Get("Mods_OpenFailed"), e.Message);
        }
    }

    private static string InstallMessage(string title, ModInstallResult result)
    {
        if (result.Installed.Count == 0)
        {
            return string.Format(Text.Get("Mods_AlreadyInstalled"), title);
        }

        var done = result.Installed.Count == 1
            ? string.Format(Text.Get("Mods_InstallDone"), title)
            : string.Format(Text.Get("Mods_InstallDoneWithDependencies"), title, string.Join(", ", result.Installed.Skip(1)));
        return result.MissingDependencies.Count == 0
            ? done
            : done + Environment.NewLine + string.Format(Text.Get("Mods_MissingDependencies"), title, string.Join(", ", result.MissingDependencies));
    }

    /// <summary>
    /// Runs <paramref name="onVps"/> against the VPS copy while it is the newest (one connection, closed afterwards),
    /// otherwise <paramref name="here"/> on this PC's folder.
    /// </summary>
    private async Task<T> WithFilesAsync<T>(Func<IServerFileSystem, Task<T>> onVps, Func<Task<T>> here)
    {
        if (!OnTheVps)
        {
            return await here();
        }

        await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
        return await onVps(files);
    }

    private HashSet<string> InstalledProjectIds() =>
        Installed.Where(m => m.Mod.ProjectId is not null).Select(m => m.Mod.ProjectId!).ToHashSet(StringComparer.Ordinal);

    private async Task RunAsync(string workText, Func<IProgress<double>, Task<string>> work)
    {
        ErrorText = null;
        DoneText = null;
        WorkFraction = 0;
        WorkText = workText;
        _server.OnModWorkChanged();
        try
        {
            DoneText = await work(new Progress<double>(f => WorkFraction = f));
        }
        catch (ModsProblem e)
        {
            ErrorText = e.Message;
        }
        finally
        {
            WorkText = null;
            _server.OnModWorkChanged();
            Reload();
            _ = CheckUpdatesAsync();
        }
    }

    /// <summary>
    /// File work started from another tab (installing spark on the Performance tab). It blocks Start and changes here
    /// like an install on this tab, then rereads the folder; failures go back to the caller to word.
    /// </summary>
    internal async Task RunFromOtherTabAsync(string workText, Func<IProgress<double>, Task> work)
    {
        ErrorText = null;
        DoneText = null;
        WorkFraction = 0;
        WorkText = workText;
        _server.OnModWorkChanged();
        try
        {
            await work(new Progress<double>(f => WorkFraction = f));
        }
        finally
        {
            WorkText = null;
            _server.OnModWorkChanged();
            Reload();
        }
    }

    /// <summary>Why something failed, worded for a VPS problem (sign-in, host key) where it is one.</summary>
    private static string Reason(Exception e) => ServerController.IsVpsProblem(e) ? ServerController.VpsMessage(e) : e.Message;

    /// <summary>A failure already worded for the user.</summary>
    private sealed class ModsProblem(string message) : Exception(message);
}
