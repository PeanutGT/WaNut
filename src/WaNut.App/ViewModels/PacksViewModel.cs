using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WaNut.App.Resources;
using WaNut.App.Services;
using WaNut.Core.Downloads;
using WaNut.Core.Hosting;
using WaNut.Core.Mods;
using WaNut.Core.Packs;

namespace WaNut.App.ViewModels;

/// <summary>
/// The Packs tab, for every server type: data packs in the world's datapacks folder, and the resource pack
/// server.properties offers players on join, both found on Modrinth. Changes wait until the server is stopped, except
/// resource pack changes on a Paper server running here, which WaNut's pack plugin sends to players at once.
/// </summary>
public sealed partial class PacksViewModel : ObservableObject
{
    private readonly ServerViewModel _server;
    private readonly PackLibrary _library;
    private readonly IDialogService _dialogs;
    private readonly IClipboardService _clipboard;
    private readonly ResourcePackDraft _draft = new();
    private CancellationTokenSource? _search;
    private bool _searched;
    private bool _loading;

    public PacksViewModel(ServerViewModel server, PackLibrary library, IDialogService dialogs, IClipboardService clipboard, HotplugViewModel hotplug)
    {
        _clipboard = clipboard;
        _server = server;
        _library = library;
        _dialogs = dialogs;
        Hotplug = hotplug;
        Reload();
    }

    /// <summary>The live data pack panel, shown while the server runs on its VPS.</summary>
    public HotplugViewModel Hotplug { get; }

    [ObservableProperty]
    private ObservableCollection<InstalledPackViewModel> _datapacks = [];

    public ObservableCollection<ModResultViewModel> Results { get; } = [];

    /// <summary>The pack players get on join, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResourcePack), nameof(ResourcePackName), nameof(ShowSingleResourcePack))]
    private ServerResourcePack? _resourcePack;

    /// <summary>The resource packs WaNut manages, highest priority first. Two or more are merged into one zip.</summary>
    public ObservableCollection<ResourcePackItemViewModel> ResourcePacks { get; } = [];

    // A pack set by hand or by an older WaNut sits outside the list; once the saved list has packs, server.properties
    // only mirrors it, so an edit that empties the list must not show that pack again.
    private bool OnlyOutsideList => _draft.Baseline.Count == 0;

    public bool HasResourcePack => ResourcePacks.Count > 0 || (ResourcePack is not null && OnlyOutsideList);

    public bool ShowResourcePackList => ResourcePacks.Count > 0;

    /// <summary>A pack set by hand or by an older WaNut, outside the list.</summary>
    public bool ShowSingleResourcePack => ResourcePack is not null && ResourcePacks.Count == 0 && OnlyOutsideList;

    /// <summary>The list was edited and not saved: nothing has reached the server or the VPS yet.</summary>
    public bool HasUnsavedResourcePacks => _draft.IsDirty;

    public string UnsavedResourcePacksText => Text.Get(LiveResourcePacks ? "Packs_UnsavedLive" : OnTheVps ? "Packs_UnsavedVps" : "Packs_Unsaved");

    /// <summary>The pack players get is WaNut's merged zip: two or more packs, or a pack from this PC.</summary>
    /// <summary>Says which listed resource packs have lost their zip, or null when none has.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMissingResourcePacks))]
    private string? _missingResourcePacksText;

    public bool ShowMissingResourcePacks => MissingResourcePacksText is not null;

    public bool ShowMergeHint => ResourcePacks.Count > 1 || ResourcePacks.Any(p => p.Item.IsLocal);

    public string ResourcePackName => ResourcePack?.Title ?? ResourcePack?.Url ?? string.Empty;

    /// <summary>Players who say no are sent away; saved at once.</summary>
    [ObservableProperty]
    private bool _requireResourcePack;

    partial void OnRequireResourcePackChanged(bool value)
    {
        if (_loading || !HasResourcePack || PackLibrary.IsResourcePackRequired(_server.InstanceDir) == value)
        {
            return;
        }

        try
        {
            _library.SetResourcePackRequired(_server.InstanceDir, value);
            if (ResourcePack is not null)
            {
                ResourcePack = ResourcePack with { Required = value };
            }

            _ = PushToVpsAsync();
            _ = SendLiveAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorText = string.Format(Text.Get("Packs_SaveFailed"), e.Message);
        }
    }

    /// <summary>False lists data packs, true resource packs.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDataPacks), nameof(FindHeader), nameof(UseText), nameof(InUseText))]
    private bool _isResourcePacks;

    partial void OnIsResourcePacksChanged(bool value) => _ = SearchAsync();

    public bool IsDataPacks
    {
        get => !IsResourcePacks;
        set => IsResourcePacks = !value;
    }

    public string FindHeader => Text.Get(IsResourcePacks ? "Packs_FindResourcePacks" : "Packs_FindDataPacks");

    public string FilterText => string.Format(Text.Get("Packs_Filter"), _server.Metadata.MinecraftVersion);

    public IReadOnlyList<KeyValuePair<ModSort, string>> SortOptions { get; } =
    [
        new(ModSort.Relevance, Text.Get("Mods_SortRelevance")),
        new(ModSort.Downloads, Text.Get("Mods_SortDownloads")),
        new(ModSort.Newest, Text.Get("Mods_SortNewest")),
        new(ModSort.Updated, Text.Get("Mods_SortUpdated")),
    ];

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
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(CanChange), nameof(CanChangeResourcePacks))]
    [NotifyCanExecuteChangedFor(nameof(UseCommand), nameof(RemoveCommand), nameof(ClearResourcePackCommand),
        nameof(MoveResourcePackUpCommand), nameof(MoveResourcePackDownCommand), nameof(RemoveResourcePackCommand),
        nameof(RemoveMissingResourcePacksCommand), nameof(AddLocalResourcePacksCommand), nameof(SendLiveNowCommand),
        nameof(SaveResourcePacksCommand), nameof(DiscardResourcePacksCommand))]
    private string? _workText;

    [ObservableProperty]
    private double _workFraction;

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    private string? _doneText;

    public bool IsWorking => WorkText is not null;

    /// <summary>
    /// The pack files here can change: with the newest files here, or once the VPS's pack files were copied here
    /// (<see cref="PullFromVpsAsync"/>) while the server is stopped there. The live panel stays usable while it runs.
    /// </summary>
    public bool CanEditFiles => !_server.FilesOnVps || (OnTheVps && _vpsCopyReady);

    /// <summary>The newest files are on the VPS and the server is stopped: packs are edited there (<see cref="ServerViewModel.ConfigOnVps"/>).</summary>
    private bool OnTheVps => _server.ConfigOnVps;

    public bool ShowVpsNote => OnTheVps;

    /// <summary>The pack files here match the VPS's, so a change can be made here and sent back.</summary>
    private bool _vpsCopyReady;

    private bool _shownOnce;

    internal void OnVpsStateChanged()
    {
        // A run, or files coming back or going up, may have changed the VPS's packs: read them again.
        _vpsCopyReady = false;
        OnServerStatusChanged();
    }

    public bool CanChange => _server.Status == ServerStatus.Stopped && !_server.IsPreparing && !IsWorking && CanEditFiles;

    public bool ShowStopToChange => _server.IsRunning;

    /// <summary>
    /// A Paper server running here with WaNut's pack plugin: resource pack changes are sent to players at once
    /// (<see cref="ServerViewModel.SendResourcePackLiveAsync"/>). Data packs still wait for a stop.
    /// </summary>
    public bool LiveResourcePacks => _server.LivePacks && _server.Status == ServerStatus.Online && !_server.FilesOnVps;

    public bool CanChangeResourcePacks => CanChange || (LiveResourcePacks && !IsWorking && CanEditFiles);

    public bool ShowSendLive => LiveResourcePacks && HasResourcePack;

    /// <summary>On a running VPS server the live panel below changes packs without a stop, so the banner says what still needs one.</summary>
    public string StopToChangeText => Text.Get(
        LiveResourcePacks ? "Packs_StopToChangeLive"
        : Hotplug.IsAvailable ? "Packs_StopToChangeVps"
        : Core.Packs.Live.PackPlugin.Supports(_server.Metadata.Type) && !_server.FilesOnVps ? "Packs_StopToChangeNextStart"
        : "Packs_StopToChangeRestart");

    public bool CanLoadMore => Results.Count < TotalHits;

    public bool ShowNoResults => _searched && !IsSearching && Results.Count == 0;

    public string DatapacksHeader => string.Format(Text.Get("Packs_InstalledDataPacks"), Datapacks.Count);

    public void Reload()
    {
        var packs = new List<InstalledPackViewModel>();
        try
        {
            packs.AddRange(_library.ListDatapacks(_server.InstanceDir).Select(p => new InstalledPackViewModel(p)));
            _loading = true;
            ResourcePack = _library.GetResourcePack(_server.InstanceDir);
            _draft.Load(_library.ListResourcePacks(_server.InstanceDir));
            ShowDraft();

            // Before the VPS's copy has come down, the files here may be old, so only a ready copy is checked. A pack
            // taken out in the draft is no longer worth a warning.
            var missing = OnTheVps && !_vpsCopyReady
                ? []
                : _library.MissingResourcePacks(_server.InstanceDir).Where(m => _draft.Items.Any(i => i.Key == m.FileName)).ToList();
            MissingResourcePacksText = missing.Count == 0
                ? null
                : string.Format(Text.Get("Packs_ResourcePacksMissing"), missing.Count, string.Join(", ", missing.Select(p => p.Title)));

            RequireResourcePack = HasResourcePack && PackLibrary.IsResourcePackRequired(_server.InstanceDir);
            var custom = _library.GetCustomPackUrl(_server.InstanceDir);
            UseOwnUrl = custom is not null || (UseOwnUrl && ShowMergeHint);
            OwnUrlText = custom?.AbsoluteUri ?? string.Empty;
            OnPropertyChanged(string.Empty);
            SendLiveNowCommand.NotifyCanExecuteChanged();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ErrorText = string.Format(Text.Get("Packs_ListFailed"), e.Message);
        }
        finally
        {
            _loading = false;
        }

        Datapacks = new ObservableCollection<InstalledPackViewModel>(packs);
        MarkInstalled();
        OnPropertyChanged(nameof(DatapacksHeader));
    }

    /// <summary>Puts the draft's packs in the list on screen, each knowing its place.</summary>
    private void ShowDraft()
    {
        var items = _draft.Items;
        ResourcePacks.Clear();
        for (var i = 0; i < items.Count; i++)
        {
            ResourcePacks.Add(new ResourcePackItemViewModel(items[i], i, items.Count));
        }
    }

    /// <summary>After an edit of the draft: the list, the buttons and the "In use" marks follow it.</summary>
    private void OnDraftChanged()
    {
        ShowDraft();
        var missing = _library.MissingResourcePacks(_server.InstanceDir).Where(m => _draft.Items.Any(i => i.Key == m.FileName)).ToList();
        MissingResourcePacksText = missing.Count == 0 || (OnTheVps && !_vpsCopyReady)
            ? null
            : string.Format(Text.Get("Packs_ResourcePacksMissing"), missing.Count, string.Join(", ", missing.Select(p => p.Title)));
        OnPropertyChanged(string.Empty);
        SaveResourcePacksCommand.NotifyCanExecuteChanged();
        DiscardResourcePacksCommand.NotifyCanExecuteChanged();
        MarkInstalled();
    }

    /// <summary>
    /// Asks before leaving with an unsaved list. True when there is nothing to lose or the user chose to drop the edit.
    /// </summary>
    public bool ConfirmLeave()
    {
        if (!HasUnsavedResourcePacks)
        {
            return true;
        }

        if (!_dialogs.Confirm(Text.Get("Packs_UnsavedLeaveAsk")))
        {
            return false;
        }

        _draft.Discard();
        OnDraftChanged();
        return true;
    }

    internal void OnTypeOrVersionChanged()
    {
        // The packs on disk are about to change under the draft, so it cannot be saved against them.
        _draft.Clear();
        _search?.Cancel();
        Results.Clear();
        TotalHits = 0;
        _searched = false;
        ErrorText = null;
        DoneText = null;
        Reload();
        OnPropertyChanged(string.Empty);
    }

    public void OnShown()
    {
        Hotplug.OnShown();
        _shownOnce = true;
        if (IsWorking)
        {
            return;
        }

        // No cache: the VPS's packs are read again each time the tab opens, since the Files tab may have changed them.
        _vpsCopyReady = false;
        OnPropertyChanged(nameof(CanEditFiles));
        if (OnTheVps)
        {
            _ = PullFromVpsAsync();
        }

        Reload();
        if (!_searched && !IsSearching)
        {
            _ = SearchAsync();
        }
    }

    internal void OnServerStatusChanged()
    {
        // A run on the VPS rewrites its server.properties, so its packs are read again once it stopped.
        if (_server.FilesOnVps && _server.Status != ServerStatus.Stopped)
        {
            _vpsCopyReady = false;
        }
        else if (_shownOnce && OnTheVps && !_vpsCopyReady)
        {
            _ = PullFromVpsAsync();
        }

        OnPropertyChanged(nameof(CanEditFiles));
        OnPropertyChanged(nameof(ShowVpsNote));
        NotifyChangeState();
    }

    private void NotifyChangeState()
    {
        OnPropertyChanged(nameof(CanChange));
        OnPropertyChanged(nameof(CanEditFiles));
        OnPropertyChanged(nameof(CanDrop));
        AddLocalResourcePacksCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowStopToChange));
        Hotplug.OnServerStatusChanged();
        OnPropertyChanged(nameof(StopToChangeText));
        UseCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        SaveResourcePacksCommand.NotifyCanExecuteChanged();
        DiscardResourcePacksCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(UnsavedResourcePacksText));
        ClearResourcePackCommand.NotifyCanExecuteChanged();
        MoveResourcePackUpCommand.NotifyCanExecuteChanged();
        MoveResourcePackDownCommand.NotifyCanExecuteChanged();
        RemoveResourcePackCommand.NotifyCanExecuteChanged();
        RemoveMissingResourcePacksCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(LiveResourcePacks));
        OnPropertyChanged(nameof(CanChangeResourcePacks));
        OnPropertyChanged(nameof(ShowSendLive));
        SendLiveNowCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task SearchAsync() => LoadAsync(append: false);

    [RelayCommand(CanExecute = nameof(CanLoadMoreNow))]
    private Task LoadMoreAsync() => LoadAsync(append: true);

    private bool CanLoadMoreNow() => CanLoadMore && !IsSearching;

    private PackKind Kind => IsResourcePacks ? PackKind.ResourcePack : PackKind.DataPack;

    private async Task LoadAsync(bool append)
    {
        _search?.Cancel();
        var search = _search = new CancellationTokenSource();
        ErrorText = null;
        IsSearching = true;
        try
        {
            var sort = Sort == ModSort.Relevance && Query.Trim().Length == 0 ? (ModSort?)null : Sort;
            var page = await _library.Modrinth.SearchPacksAsync(Kind, _server.Metadata.MinecraftVersion, Query, append ? Results.Count : 0, sort, search.Token);
            if (!append)
            {
                Results.Clear();
            }

            foreach (var hit in page.Hits.Where(h => Results.All(r => r.Hit.ProjectId != h.ProjectId)))
            {
                Results.Add(new ModResultViewModel(hit, false, showServerSide: false));
            }

            MarkInstalled();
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

    /// <summary>Results already on the server show "Installed" (data packs) or "In use" (the resource pack).</summary>
    private void MarkInstalled()
    {
        var installed = Datapacks.Select(p => p.Pack.ProjectId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var result in Results)
        {
            result.IsInstalled = IsResourcePacks
                ? (OnlyOutsideList && ResourcePack?.Title == result.Title) || ResourcePacks.Any(p => p.Item.ProjectId == result.Hit.ProjectId)
                : installed.Contains(result.Hit.ProjectId);
        }

        UseCommand.NotifyCanExecuteChanged();
    }

    public string UseText => Text.Get(IsResourcePacks ? "Packs_UseResourcePack" : "Mods_Install");

    public string InUseText => Text.Get(IsResourcePacks ? "Packs_InUse" : "Mods_Installed");

    partial void OnIsResourcePacksChanging(bool value)
    {
        Results.Clear();
        TotalHits = 0;
    }

    partial void OnIsResourcePacksChanged(bool oldValue, bool newValue) => UseCommand.NotifyCanExecuteChanged();

    /// <summary>Installs a data pack, or makes a resource pack the one players get.</summary>
    [RelayCommand(CanExecute = nameof(CanUse))]
    private async Task UseAsync(ModResultViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (IsResourcePacks)
        {
            // Only the draft changes; nothing is downloaded or sent until Save.
            ErrorText = null;
            DoneText = null;
            if (_draft.Add(ResourcePackDraftItem.FromModrinth(item.Hit.ProjectId, item.Title)))
            {
                OnDraftChanged();
            }

            return;
        }

        await RunAsync(string.Format(Text.Get("Mods_Installing"), item.Title), async progress =>
        {
            try
            {
                return await _library.InstallDatapackAsync(_server.InstanceDir, _server.Metadata.MinecraftVersion, item.Hit.ProjectId, item.Title, progress)
                    ? string.Format(Text.Get("Packs_DataPackInstalled"), item.Title)
                    : string.Format(Text.Get("Mods_AlreadyInstalled"), item.Title);
            }
            catch (NoCompatibleVersionException)
            {
                throw new PacksProblem(string.Format(Text.Get("Packs_NoVersion"), item.Title, _server.Metadata.MinecraftVersion));
            }
            catch (DownloadVerificationException)
            {
                throw new PacksProblem(string.Format(Text.Get("Mods_VerifyFailed"), item.Title));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw new PacksProblem(string.Format(Text.Get("Mods_InstallFailed"), item.Title, e.Message));
            }
        });
    }

    /// <summary>Resource pack zips from this PC: picked in a dialog (no paths) or dropped on the tab.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeResourcePacks))]
    private Task AddLocalResourcePacksAsync() => AddLocalResourcePacksAsync(_dialogs.PickResourcePackZips());

    public bool CanDrop => CanChangeResourcePacks;

    public Task AddLocalResourcePacksAsync(IReadOnlyList<string> paths)
    {
        var zips = paths.Where(p => p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        if (zips.Count == 0 || !CanChangeResourcePacks)
        {
            return Task.CompletedTask;
        }

        // Only the draft changes: each zip is checked now, copied into the server at Save.
        ErrorText = null;
        DoneText = null;
        var changed = false;
        foreach (var zip in zips)
        {
            try
            {
                changed |= _draft.Add(PackLibrary.PrepareLocalResourcePack(zip));
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                ErrorText = string.Format(Text.Get("Packs_LocalAddFailed"), e.Message);
            }
        }

        if (changed)
        {
            OnDraftChanged();
        }
        else if (ErrorText is null)
        {
            DoneText = Text.Get("Packs_LocalAlreadyAdded");
        }

        return Task.CompletedTask;
    }

    private bool CanUse(ModResultViewModel? item) => item is { IsInstalled: false } && (IsResourcePacks ? CanChangeResourcePacks : CanChange);

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync(InstalledPackViewModel? item)
    {
        if (item is null || !_dialogs.Confirm(string.Format(Text.Get("Packs_RemoveConfirm"), item.Name, _server.Name)))
        {
            return;
        }

        await RunAsync(Text.Get("Mods_Removing"), _ =>
        {
            try
            {
                _library.RemoveDatapack(_server.InstanceDir, item.Pack);
                return Task.FromResult<string?>(string.Format(Text.Get("Mods_Removed"), item.Name));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new PacksProblem(string.Format(Text.Get("Mods_RemoveFailed"), item.Name, e.Message));
            }
        });
    }

    private bool CanRemove(InstalledPackViewModel? item) => item is not null && CanChange;

    /// <summary>The message after a resource pack list change: the list's new state plus a warning when packs overlap.</summary>
    private string DescribeChange(string message, ResourcePackChange change)
    {
        var count = _library.ListResourcePacks(_server.InstanceDir).Count;
        if (count > 1)
        {
            message = string.Format(Text.Get("Packs_ResourcePackMerged"), message, count);
        }

        return change.Overlaps.Count == 0
            ? message
            : $"{message} {string.Format(Text.Get("Packs_ResourcePackOverlap"), change.Overlaps.Count, change.Overlaps[0].Path, change.Overlaps[0].Winner)}";
    }

    [RelayCommand(CanExecute = nameof(CanChangeResourcePacks))]
    private void MoveResourcePackUp(ResourcePackItemViewModel? item) => MoveResourcePack(item, -1);

    [RelayCommand(CanExecute = nameof(CanChangeResourcePacks))]
    private void MoveResourcePackDown(ResourcePackItemViewModel? item) => MoveResourcePack(item, 1);

    private void MoveResourcePack(ResourcePackItemViewModel? item, int step)
    {
        if (item is not null && _draft.Move(item.Item.Key, step))
        {
            ErrorText = null;
            DoneText = null;
            OnDraftChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanChangeResourcePacks))]
    private void RemoveResourcePack(ResourcePackItemViewModel? item)
    {
        if (item is not null && _draft.Remove(item.Item.Key))
        {
            ErrorText = null;
            DoneText = null;
            OnDraftChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanChangeResourcePacks))]
    private void RemoveMissingResourcePacks()
    {
        var missing = _library.MissingResourcePacks(_server.InstanceDir).Select(m => m.FileName).ToList();
        if (_draft.RemoveMissing(missing) > 0)
        {
            ErrorText = null;
            DoneText = null;
            OnDraftChanged();
        }
    }

    /// <summary>With a list: takes every pack out of the draft. A single pack set outside the list is cleared at once.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeResourcePacks))]
    private async Task ClearResourcePackAsync()
    {
        if (ResourcePacks.Count > 0)
        {
            ErrorText = null;
            DoneText = null;
            if (_draft.RemoveAll())
            {
                OnDraftChanged();
            }

            return;
        }

        var name = ResourcePackName;
        await RunAsync(Text.Get("Packs_Setting"), _ =>
        {
            try
            {
                _library.ClearResourcePack(_server.InstanceDir);
                return Task.FromResult<string?>(string.Format(Text.Get("Packs_ResourcePackCleared"), name));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new PacksProblem(string.Format(Text.Get("Packs_SaveFailed"), e.Message));
            }
        }, live: true);
    }

    /// <summary>
    /// Writes the edited list once: downloads and copies the added packs, merges, then sends the result to the VPS once
    /// and to players once.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSaveResourcePacks))]
    private async Task SaveResourcePacksAsync()
    {
        var items = _draft.Items.ToList();
        await RunAsync(Text.Get("Packs_Setting"), async progress =>
        {
            try
            {
                var change = await _library.ApplyResourcePackDraftAsync(_server.InstanceDir, _server.Metadata.MinecraftVersion, items, progress);
                // Saved: the draft starts again from what is on the server (Reload).
                _draft.Clear();
                return DescribeChange(Text.Get("Packs_ResourcePacksSaved"), change);
            }
            catch (NoCompatibleVersionException e)
            {
                throw new PacksProblem(string.Format(Text.Get("Packs_NoVersion"), e.Message, _server.Metadata.MinecraftVersion));
            }
            catch (DownloadVerificationException e)
            {
                throw new PacksProblem(string.Format(Text.Get("Packs_SaveFailed"), e.Message));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw new PacksProblem(string.Format(Text.Get("Packs_SaveFailed"), e.Message));
            }
        }, live: true);
    }

    private bool CanSaveResourcePacks() => HasUnsavedResourcePacks && CanChangeResourcePacks;

    [RelayCommand(CanExecute = nameof(CanDiscardResourcePacks))]
    private void DiscardResourcePacks()
    {
        _draft.Discard();
        ErrorText = null;
        DoneText = null;
        OnDraftChanged();
    }

    private bool CanDiscardResourcePacks() => HasUnsavedResourcePacks && !IsWorking;

    /// <summary>The merged pack can be hosted at the user's own public link instead of being shared from this PC or the VPS.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOwnUrl))]
    private bool _useOwnUrl;

    [ObservableProperty]
    private string _ownUrlText = string.Empty;

    [ObservableProperty]
    private string? _ownUrlStatus;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckOwnUrlCommand))]
    private bool _isCheckingUrl;

    public bool ShowOwnUrl => ShowMergeHint && UseOwnUrl;

    partial void OnUseOwnUrlChanged(bool value)
    {
        if (_loading || value)
        {
            return;
        }

        try
        {
            _library.SetCustomPackUrl(_server.InstanceDir, null);
            OwnUrlText = string.Empty;
            OwnUrlStatus = null;
            _ = PushToVpsAsync();
            _ = SendLiveAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorText = string.Format(Text.Get("Packs_SaveFailed"), e.Message);
        }
    }

    [RelayCommand]
    private void SaveOwnUrl()
    {
        ErrorText = null;
        if (ResourcePackLink.Parse(OwnUrlText) is not { } url)
        {
            OwnUrlStatus = Text.Get("Packs_OwnUrlInvalid");
            return;
        }

        try
        {
            _library.SetCustomPackUrl(_server.InstanceDir, url);
            // Shows what was saved, so a Dropbox link visibly becomes dl=1.
            OwnUrlText = url.AbsoluteUri;
            OwnUrlStatus = Text.Get("Packs_OwnUrlSaved");
            CheckOwnUrlCommand.NotifyCanExecuteChanged();
            _ = PushToVpsAsync();
            _ = SendLiveAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorText = string.Format(Text.Get("Packs_SaveFailed"), e.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckOwnUrl))]
    private async Task CheckOwnUrlAsync()
    {
        IsCheckingUrl = true;
        OwnUrlStatus = Text.Get("Packs_OwnUrlChecking");
        try
        {
            var check = await _library.CheckCustomPackUrlAsync(_server.InstanceDir);
            OwnUrlStatus = check.Status switch
            {
                ResourcePackLinkStatus.Match => Text.Get("Server_PackLinkOk"),
                ResourcePackLinkStatus.Different => Text.Get("Server_PackLinkDifferent"),
                ResourcePackLinkStatus.WebPage => Text.Get("Server_PackLinkWebPage"),
                _ => string.Format(Text.Get("Server_PackLinkUnreachable"), check.Detail),
            };
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            OwnUrlStatus = e.Message;
        }
        finally
        {
            IsCheckingUrl = false;
        }
    }

    private bool CanCheckOwnUrl() => !IsCheckingUrl && _library.GetCustomPackUrl(_server.InstanceDir) is not null;

    [RelayCommand]
    private void ShowMergedPack()
    {
        try
        {
            var path = PackLibrary.MergedPackPath(_server.InstanceDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ErrorText = string.Format(Text.Get("Mods_OpenFailed"), e.Message);
        }
    }

    [RelayCommand]
    private void CopyMergedPackPath()
    {
        if (_clipboard.TrySetText(PackLibrary.MergedPackPath(_server.InstanceDir)))
        {
            OwnUrlStatus = Text.Get("Packs_OwnUrlPathCopied");
        }
    }

    /// <summary>The copy here of a VPS server's datapacks folder doesn't go back by itself, so the folder only opens for a server here.</summary>
    private bool CanOpenFolder() => !_server.FilesOnVps;

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private void OpenFolder()
    {
        try
        {
            var dir = PackLibrary.DatapacksDir(_server.InstanceDir);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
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

    /// <summary>Copies the VPS's pack files here, so the tab shows and changes what the VPS really has.</summary>
    private async Task PullFromVpsAsync()
    {
        if (!OnTheVps || _vpsCopyReady || IsWorking)
        {
            return;
        }

        await RunAsync(Text.Get("Packs_VpsReading"), async _ =>
        {
            try
            {
                await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
                await PackLibrary.PullAsync(files, _server.InstanceDir);
            }
            catch (InvalidDataException e)
            {
                throw new PacksProblem(string.Format(Text.Get("Packs_ListFailed"), e.Message));
            }

            _vpsCopyReady = OnTheVps;
            NotifyChangeState();
            return null;
        }, sendsBack: false);
    }

    /// <summary>Sends a change made here to the VPS. When that fails, the tab reads the VPS again next time it opens.</summary>
    private async Task PushToVpsAsync()
    {
        if (!OnTheVps || !_vpsCopyReady)
        {
            return;
        }

        try
        {
            await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
            await PackLibrary.PushAsync(files, _server.InstanceDir);
        }
        catch (Exception e) when (ServerController.IsVpsProblem(e) || e is InvalidDataException)
        {
            MarkVpsCopyStale();
            DoneText = null;
            ErrorText = string.Format(Text.Get("Packs_VpsFailed"), ServerController.VpsMessage(e));
        }
    }

    private void MarkVpsCopyStale()
    {
        if (_server.FilesOnVps)
        {
            _vpsCopyReady = false;
            NotifyChangeState();
        }
    }

    /// <param name="sendsBack">Whether a change made by <paramref name="work"/> goes to the VPS afterwards (<see cref="PushToVpsAsync"/>).</param>
    /// <param name="live">Whether <paramref name="work"/> changes the resource pack, which a live server then sends to players.</param>
    private async Task RunAsync(string workText, Func<IProgress<double>, Task<string?>> work, bool sendsBack = true, bool live = false)
    {
        ErrorText = null;
        DoneText = null;
        WorkFraction = 0;
        WorkText = workText;
        _server.OnModWorkChanged();
        try
        {
            DoneText = await work(new Progress<double>(f => WorkFraction = f));
            if (sendsBack)
            {
                await PushToVpsAsync();
            }

            if (live && LiveResourcePacks)
            {
                WorkText = Text.Get("Packs_LiveSending");
                DoneText = Join(DoneText, LiveText(await _server.SendResourcePackLiveAsync()));
            }
        }
        catch (PacksProblem e)
        {
            // A change that stopped half-way may have left the copy here different from the VPS's.
            MarkVpsCopyStale();
            ErrorText = e.Message;
        }
        catch (Exception e) when (ServerController.IsVpsProblem(e))
        {
            MarkVpsCopyStale();
            ErrorText = string.Format(Text.Get("Packs_VpsFailed"), ServerController.VpsMessage(e));
        }
        finally
        {
            WorkText = null;
            _server.OnModWorkChanged();
            Reload();
        }
    }

    /// <summary>Sends the current resource pack to players again, e.g. after the user uploaded the merged zip to their own link.</summary>
    [RelayCommand(CanExecute = nameof(CanSendLiveNow))]
    private Task SendLiveNowAsync() => RunAsync(Text.Get("Packs_LiveSending"), _ => Task.FromResult<string?>(null), sendsBack: false, live: true);

    private bool CanSendLiveNow() => ShowSendLive && !IsWorking;

    /// <summary>After a change made outside <see cref="RunAsync"/> (the Required box, the own link).</summary>
    private async Task SendLiveAsync()
    {
        if (LiveResourcePacks && !IsWorking)
        {
            await RunAsync(Text.Get("Packs_LiveSending"), _ => Task.FromResult<string?>(null), sendsBack: false, live: true);
        }
    }

    private static string? LiveText(LivePackOutcome outcome) => outcome switch
    {
        LivePackOutcome.Sent => Text.Get("Packs_LiveSent"),
        LivePackOutcome.Cleared => Text.Get("Packs_LiveCleared"),
        LivePackOutcome.NeedsUpload => Text.Get("Packs_LiveNeedsUpload"),
        LivePackOutcome.Failed => Text.Get("Packs_LiveFailed"),
        _ => null,
    };

    private static string? Join(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first} {second}";

    /// <summary>A failure already worded for the user.</summary>
    private sealed class PacksProblem(string message) : Exception(message);
}

/// <summary>One resource pack in the priority list; <paramref name="index"/> 0 is the top.</summary>
public sealed class ResourcePackItemViewModel(ResourcePackDraftItem item, int index, int count)
{
    public ResourcePackDraftItem Item { get; } = item;

    public int Index { get; } = index;

    public string Name => (Item.IsLocal ? $"{Item.Title} ({Text.Get("Packs_LocalTag")})" : Item.Title)
        + (Item.Existing is null ? $" ({Text.Get("Packs_NewTag")})" : string.Empty);

    public string PositionText => (Index + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);

    public bool CanMoveUp => Index > 0;

    public bool CanMoveDown => Index < count - 1;

    public string AccessibleName => string.Format(Text.Get("Packs_ResourcePackRow"), PositionText, Name);

    public string RemoveLabel => string.Format(Text.Get("Mods_RemoveLabel"), Name);

    public override string ToString() => AccessibleName;
}

/// <summary>One zip or folder in the world's datapacks folder.</summary>
public sealed class InstalledPackViewModel(InstalledPack pack)
{
    public InstalledPack Pack { get; } = pack;

    public string Name => Pack.DisplayName;

    public string DetailText => Pack.Title is null ? Text.Get("Mods_ByHand") : Pack.FileName;

    public string AccessibleName => $"{Name}, {DetailText}";

    public string RemoveLabel => string.Format(Text.Get("Mods_RemoveLabel"), Name);

    public override string ToString() => AccessibleName;
}
