using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WaNut.App.Resources;
using WaNut.App.Services;
using WaNut.Core.Backups;
using WaNut.Core.Collections;
using WaNut.Core.Hosting;
using WaNut.Core.Steps;
using WaNut.Core.Worlds;

namespace WaNut.App.ViewModels;

/// <summary>
/// The Backups tab: the list of world backups, "Back up now" and restore. Restores and world changes only run while
/// the server is stopped, because a running server keeps writing its world; a running server is backed up with
/// saving paused (<see cref="LiveBackup"/>). While the newest files are on the VPS (<see cref="ServerViewModel.EditsOnVps"/>)
/// the list, new backups and restores are the VPS's own (<see cref="ServerFolderBackups"/>); nothing comes back first.
/// </summary>
public sealed partial class BackupsViewModel : ObservableObject
{
    private readonly ServerViewModel _server;
    private readonly BackupStore _store;
    private readonly IDialogService _dialogs;
    private readonly ServerFolderBackups _vpsBackups;
    private Task? _liveBackup;

    /// <summary>Counts reloads, so an older VPS listing that answers late doesn't replace a newer one.</summary>
    private int _reloads;

    /// <summary>Which copy the list last came from, so only a real switch rereads it.</summary>
    private bool _listedOnVps;

    public BackupsViewModel(ServerViewModel server, BackupStore store, AppSettingsViewModel app, IDialogService dialogs)
    {
        _server = server;
        _store = store;
        _dialogs = dialogs;
        _vpsBackups = new ServerFolderBackups(store);
        App = app;
        Reload();
    }

    /// <summary>For the keep count and age rules, which every server shares.</summary>
    public AppSettingsViewModel App { get; }

    public ObservableCollection<BackupItemViewModel> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(CanChange), nameof(WorkText))]
    [NotifyCanExecuteChangedFor(nameof(BackUpNowCommand), nameof(RestoreCommand), nameof(ReplaceWorldCommand), nameof(ResetWorldCommand), nameof(ExportWorldCommand), nameof(ExportBackupCommand), nameof(DeleteCommand))]
    private BackupReason? _working;

    [ObservableProperty]
    private double _workFraction;

    [ObservableProperty]
    private string? _errorText;

    [ObservableProperty]
    private string? _doneText;

    public bool IsWorking => Working is not null;

    /// <summary>Backing up and restoring wait until the server is stopped and nothing else is running.</summary>
    public bool CanChange => _server.Status == ServerStatus.Stopped && !_server.IsPreparing && !IsWorking;

    public bool ShowStopToChange => _server.IsRunning;

    /// <summary>Backups are the VPS's own (<see cref="ServerViewModel.EditsOnVps"/>).</summary>
    private bool OnTheVps => _server.EditsOnVps;

    /// <summary>Above the list while it shows the VPS's backups.</summary>
    public bool ShowVpsNote => OnTheVps;

    /// <summary>
    /// "Back up now" works while stopped, and while online by pausing saving: here, or on the VPS while its copy is
    /// the newest (a VPS run whose files come back can't be backed up here: this copy is older).
    /// </summary>
    public bool CanBackUpNow => !IsWorking && !_server.IsPreparing
        && (_server.Status == ServerStatus.Stopped
            || (_server.Status == ServerStatus.Online && _server.Process is { } process && (OnTheVps || process is not Core.Remote.Run.RemoteServer)));

    /// <summary>
    /// Replacing, exporting and resetting the world: while stopped, here or straight on the VPS (the world is staged on
    /// this PC and swapped in there, or packed there and downloaded once).
    /// </summary>
    public bool CanChangeHere => CanChange;

    public string WorkText => Working switch
    {
        BackupReason.Restore => Text.Get("Backups_Restoring"),
        BackupReason.Reset => Text.Get("Reset_Working"),
        _ => Text.Get("Backups_Working"),
    };

    public string TotalSizeText => string.Format(Text.Get("Backups_Total"), Items.Count, BackupItemViewModel.FormatSize(Items.Sum(i => i.Info.SizeBytes)));

    public void Reload()
    {
        var reload = ++_reloads;
        _listedOnVps = OnTheVps;
        if (OnTheVps)
        {
            _ = ReloadFromVpsAsync(reload);
            return;
        }

        try
        {
            // Only backups that came or went change, so the list animates just those rows.
            ListSync.Sync(Items, _store.List(_server.InstanceDir), b => b.FilePath, i => i.Info.FilePath, b => new BackupItemViewModel(b),
                StringComparer.OrdinalIgnoreCase, isCurrent: (i, b) => i.Info == b);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorText = string.Format(Text.Get("Backups_ListFailed"), e.Message);
        }

        OnPropertyChanged(nameof(TotalSizeText));
    }

    private async Task ReloadFromVpsAsync(int reload)
    {
        IReadOnlyList<BackupInfo> backups;
        try
        {
            await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
            backups = await _vpsBackups.ListAsync(files);
        }
        catch (Exception e) when (ServerController.IsVpsProblem(e))
        {
            if (reload == _reloads)
            {
                ErrorText = string.Format(Text.Get("Backups_ListFailed"), ServerController.VpsMessage(e));
            }

            return;
        }

        if (reload == _reloads && OnTheVps)
        {
            ListSync.Sync(Items, backups, b => b.FilePath, i => i.Info.FilePath, b => new BackupItemViewModel(b),
                StringComparer.Ordinal, isCurrent: (i, b) => i.Info == b);
            OnPropertyChanged(nameof(TotalSizeText));
        }
    }

    /// <summary>The newest files went to the VPS or came back: the list shows the other copy's backups now.</summary>
    internal void OnVpsStateChanged()
    {
        OnPropertyChanged(nameof(ShowVpsNote));
        OnServerStatusChanged();
        if (OnTheVps != _listedOnVps && !IsWorking)
        {
            Reload();
        }
    }

    /// <summary>The tab was opened: rescan, since backups may have been added or removed in Explorer, and drop old messages.</summary>
    public void OnShown()
    {
        if (IsWorking)
        {
            return;
        }

        ClearMessages();
        Reload();
    }

    /// <summary>Drops the last result, unless work is still going on.</summary>
    internal void ClearMessages()
    {
        if (!IsWorking)
        {
            ErrorText = null;
            DoneText = null;
        }
    }

    internal void OnServerStatusChanged()
    {
        OnPropertyChanged(nameof(CanChange));
        OnPropertyChanged(nameof(ShowStopToChange));
        OnPropertyChanged(nameof(CanBackUpNow));
        OnPropertyChanged(nameof(CanChangeHere));
        BackUpNowCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
        ReplaceWorldCommand.NotifyCanExecuteChanged();
        ResetWorldCommand.NotifyCanExecuteChanged();
        ExportWorldCommand.NotifyCanExecuteChanged();
        ExportBackupCommand.NotifyCanExecuteChanged();
    }

    /// <summary>"Replace with another world": imports a single-player world over this one, backing it up first.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeHere))]
    private void ReplaceWorld()
    {
        ErrorText = null;
        DoneText = null;
        if (_dialogs.ShowImportWorld(_server) is not { } notes)
        {
            return;
        }

        Reload();
        _server.Mods.Reload();
        DoneText = Text.Get("World_Replaced") + (notes.Length > 0 ? Environment.NewLine + notes : string.Empty);
    }

    /// <summary>"Start a new world": backs the world up, deletes it and sets the seed and world type for the new one. Settings stay.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeHere))]
    private async Task ResetWorldAsync()
    {
        ErrorText = null;
        DoneText = null;
        if (_dialogs.AskResetWorld(_server.Name) is not { } world)
        {
            return;
        }

        await RunAsync(BackupReason.Reset, async progress =>
        {
            if (OnTheVps)
            {
                await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
                await _vpsBackups.ResetWorldAsync(files);
                await Core.Settings.GameSettingsStore.SetWorldGenerationAsync(files, world, _server.Metadata.MinecraftVersion);
                _server.OnVpsFileEdited(Core.Settings.GameSettingsStore.PropertiesFileName);
                return Text.Get("Reset_Done");
            }

            await _store.ResetWorldAsync(_server.InstanceDir, progress);
            Core.Settings.GameSettingsStore.SetWorldGeneration(_server.InstanceDir, world, _server.Metadata.MinecraftVersion);
            return Text.Get("Reset_Done");
        });
    }

    [RelayCommand(CanExecute = nameof(CanChangeHere))]
    private void ExportWorld() => Export(null);

    [RelayCommand(CanExecute = nameof(CanExportBackup))]
    private Task ExportBackupAsync(BackupItemViewModel? item)
    {
        if (item is null)
        {
            return Task.CompletedTask;
        }

        if (!OnTheVps)
        {
            Export(item.Info);
            return Task.CompletedTask;
        }

        return DownloadFromVpsAsync(item.Info);
    }

    /// <summary>On the VPS a backup can be downloaded while the server runs too: it only reads the archive.</summary>
    private bool CanExportBackup(BackupItemViewModel? item) => item is not null && (CanChange || (OnTheVps && !IsWorking && !_server.IsPreparing));

    /// <summary>Copies a VPS backup to a place on this PC the user picks, as it is (.tar.gz).</summary>
    private async Task DownloadFromVpsAsync(BackupInfo backup)
    {
        ErrorText = null;
        DoneText = null;
        if (_dialogs.PickBackupToSave(backup.FileName) is not { } target)
        {
            return;
        }

        await RunAsync(BackupReason.Manual, async progress =>
        {
            await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
            await files.DownloadFileAsync(backup.FilePath, target, progress);
            return string.Format(Text.Get("Backups_SavedFromVps"), target);
        }, showsSteps: false);
    }

    private void Export(BackupInfo? backup)
    {
        ErrorText = null;
        DoneText = null;
        var result = _dialogs.ShowExportWorld(_server, backup);
        if (result is null)
        {
            return;
        }

        var done = string.Format(Text.Get("Export_Done"), result.Path);
        DoneText = result.InventoryProblem is { } problem ? done + Environment.NewLine + Text.Get($"World_Inventory_{problem}") : done;
    }

    [RelayCommand(CanExecute = nameof(CanBackUpNow))]
    private async Task BackUpNowAsync()
    {
        if (_server.Status == ServerStatus.Online)
        {
            await BackUpWhileRunningAsync(BackupReason.Manual);
            return;
        }

        await RunAsync(BackupReason.Manual, async progress =>
        {
            if (OnTheVps)
            {
                await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
                return await BackUpOnVpsAsync(files, () => _vpsBackups.CreateAsync(files, BackupReason.Manual));
            }

            var backup = await _store.CreateAsync(_server.InstanceDir, BackupReason.Manual, progress);
            if (backup is null)
            {
                return Text.Get("Backups_NoWorldYet");
            }

            _store.Cleanup(_server.InstanceDir, App.BackupRules);
            return Text.Get("Backups_Done");
        });
    }

    /// <summary>Backs up the running server with saving paused, for "Back up now" and the backup schedule.</summary>
    internal Task BackUpWhileRunningAsync(BackupReason reason)
    {
        if (_server.Process is not { } process || IsWorking)
        {
            return Task.CompletedTask;
        }

        _liveBackup = RunAsync(reason, async progress =>
        {
            if (OnTheVps)
            {
                await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
                return await BackUpOnVpsAsync(files, () => LiveBackup.CreateAsync(process, token => _vpsBackups.CreateAsync(files, reason, cancellationToken: token)));
            }

            var backup = await LiveBackup.CreateAsync(_store, _server.InstanceDir, process, reason, progress);
            if (backup is null)
            {
                return Text.Get("Backups_NoWorldYet");
            }

            _store.Cleanup(_server.InstanceDir, App.BackupRules);
            return Text.Get("Backups_Done");
        });
        return _liveBackup;
    }

    /// <summary>Makes a backup on the VPS, then applies the keep rules there; an old one that won't delete is tried next time.</summary>
    private async Task<string> BackUpOnVpsAsync(Core.Storage.IServerFileSystem files, Func<Task<BackupInfo?>> create)
    {
        if (await create() is null)
        {
            return Text.Get("Backups_NoWorldYet");
        }

        try
        {
            await _vpsBackups.CleanupAsync(files, App.BackupRules, DateTimeOffset.Now);
        }
        catch (Exception e) when (ServerController.IsVpsProblem(e))
        {
            ErrorText = string.Format(Text.Get("Backups_CleanupFailed"), ServerController.VpsMessage(e));
        }

        return Text.Get("Backups_Done");
    }

    /// <summary>Completes once a backup of the running server is done, so a stop never saves while files are copied.</summary>
    internal Task WaitForLiveBackupAsync() => _liveBackup ?? Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreAsync(BackupItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (OnTheVps)
        {
            await RestoreOnVpsAsync(item);
            return;
        }

        IReadOnlyList<WorldPart> parts;
        try
        {
            parts = BackupStore.Parts(_server.InstanceDir, item.Info);
        }
        catch (Exception e) when (e is BackupException or IOException or UnauthorizedAccessException)
        {
            // The restore itself reports the problem; the window just offers the whole world.
            parts = [];
        }

        if (_dialogs.AskRestore(_server.Name, item.DateText, parts) is not { } chosen)
        {
            return;
        }

        var split = WorldLayout.SplitsDimensions(_server.Metadata.Type, _server.Metadata.MinecraftVersion);
        await RunAsync(BackupReason.Restore, async progress =>
        {
            var moved = BackupStore.MovesDimensions(_server.InstanceDir, item.Info, split, chosen);
            await _store.RestoreAsync(_server.InstanceDir, item.Info, chosen, progress, split);
            var done = string.Format(Text.Get("Backups_Restored"), item.DateText);
            return moved ? done + " " + Text.Get("Backups_RestoredMovedDimensions") : done;
        });
    }

    private bool CanRestore(BackupItemViewModel? item) => item is not null && CanChange;

    /// <summary>On the VPS the whole world comes back; picking only some dimensions works on this PC's copy for now.</summary>
    private async Task RestoreOnVpsAsync(BackupItemViewModel item)
    {
        if (_dialogs.AskRestore(_server.Name, item.DateText, []) is null)
        {
            return;
        }

        await RunAsync(BackupReason.Restore, async _ =>
        {
            await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
            await _vpsBackups.RestoreAsync(files, item.Info);
            return string.Format(Text.Get("Backups_Restored"), item.DateText);
        });
    }

    /// <summary>Deletes one backup after asking. Works while the server runs, because a backup is a separate file.</summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync(BackupItemViewModel? item)
    {
        if (item is null || !_dialogs.Confirm(string.Format(Text.Get("Backups_ConfirmDelete"), item.DateText, item.ReasonText, item.SizeText)))
        {
            return;
        }

        ErrorText = null;
        DoneText = null;
        try
        {
            if (OnTheVps)
            {
                await using var files = await _server.OpenVpsFilesAsync(CancellationToken.None);
                await _vpsBackups.DeleteAsync(files, item.Info);
            }
            else
            {
                _store.Delete(_server.InstanceDir, item.Info);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException || ServerController.IsVpsProblem(e))
        {
            ErrorText = string.Format(Text.Get("Backups_DeleteFailed"), OnTheVps ? ServerController.VpsMessage(e) : e.Message);
            Reload();
            return;
        }

        DoneText = string.Format(Text.Get("Backups_Deleted"), item.DateText);
        Reload();
    }

    private bool CanDelete(BackupItemViewModel? item) => item is not null && Working is null;

    /// <summary>Picks the folder every backup is also copied to, starting from OneDrive when there is one.</summary>
    [RelayCommand]
    private void ChooseCopyFolder()
    {
        if (_dialogs.PickFolder(Text.Get("BackupCopy_PickTitle")) is { } dir)
        {
            App.BackupCopyDir = dir;
            OnPropertyChanged(nameof(CanUseOneDrive));
        }
    }

    [RelayCommand]
    private void UseOneDrive()
    {
        if (BackupCopyService.SuggestedFolder() is { } dir)
        {
            App.BackupCopyDir = dir;
            OnPropertyChanged(nameof(CanUseOneDrive));
        }
    }

    [RelayCommand]
    private void StopCopying()
    {
        App.BackupCopyDir = string.Empty;
        OnPropertyChanged(nameof(CanUseOneDrive));
    }

    /// <summary>The "Use OneDrive" button only shows when OneDrive is set up and not already chosen.</summary>
    public bool CanUseOneDrive => BackupCopyService.SuggestedFolder() is { } dir && !string.Equals(dir, App.BackupCopyDir, StringComparison.OrdinalIgnoreCase);

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    private void OpenFolder()
    {
        var dir = BackupStore.BackupsDir(_server.InstanceDir);
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ErrorText = string.Format(Text.Get("Backups_OpenFolderFailed"), e.Message);
        }
    }

    /// <summary>The backups folder on this PC holds none of the VPS's backups.</summary>
    private bool CanOpenFolder() => !OnTheVps;

    private async Task RunAsync(BackupReason reason, Func<IProgress<double>, Task<string>> work, bool showsSteps = true)
    {
        ErrorText = null;
        DoneText = null;
        WorkFraction = 0;
        Working = reason;
        _server.OnBackupWorkChanged();

        // A backup shows its steps in the loading strip; restoring and resetting the world do not.
        showsSteps = showsSteps && reason is BackupReason.Manual or BackupReason.Scheduled;
        if (showsSteps)
        {
            _server.Steps.Begin(StepLists.ForBackup(_server.IsRunning));
        }

        try
        {
            DoneText = await work(new Progress<double>(f =>
            {
                WorkFraction = f;
                _server.Steps.MoveTo(StepLists.Backup, "Pack");
            }));
            _server.Steps.Finish(StepLists.Backup);
            if (showsSteps && DoneText == Text.Get("Backups_Done"))
            {
                _server.NotifyBackupDone();
            }
        }
        catch (BackupException e)
        {
            ErrorText = Text.Get($"Backups_Problem_{e.Problem}");
        }
        catch (Exception e) when (ServerController.IsVpsProblem(e))
        {
            ErrorText = string.Format(Text.Get(reason == BackupReason.Restore ? "Backups_RestoreFailed" : "Backups_Failed"), ServerController.VpsMessage(e));
        }
        finally
        {
            if (showsSteps && !_server.Steps.IsFinished)
            {
                _server.Steps.Hide(StepLists.Backup);
            }

            Working = null;
            _server.OnBackupWorkChanged();
            Reload();
        }
    }
}
