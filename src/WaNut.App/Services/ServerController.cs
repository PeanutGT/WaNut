using System.ComponentModel;
using System.IO;
using System.Net.Http;
using Renci.SshNet.Common;
using WaNut.App.Resources;
using WaNut.App.ViewModels;
using WaNut.Core.Backups;
using WaNut.Core.Crashes;
using WaNut.Core.Downloads;
using WaNut.Core.Hosting;
using WaNut.Core.Hotplug;
using WaNut.Core.Network;
using WaNut.Core.Packs;
using WaNut.Core.Packs.Live;
using WaNut.Core.Remote;
using WaNut.Core.Remote.Files;
using WaNut.Core.Remote.Reach;
using WaNut.Core.Remote.Run;
using WaNut.Core.Remote.Sync;
using WaNut.Core.Settings;
using WaNut.Core.Steps;
using WaNut.Core.Storage;

namespace WaNut.App.Services;

/// <summary>
/// Starts and stops servers for the screens. Several servers may run at once (decision 5), but only one gets ready
/// at a time: the others wait in line. A forced close always asks first.
/// </summary>
public sealed class ServerController(
    ServerHost host, ServerLaunchPlanner planner, IDialogService dialogs, BackupStore backups, AppSettingsViewModel app, FirewallService firewall,
    PortForwardService portForwards,
    TunnelService tunnels,
    DesktopNotifier notifier,
    VpsLaunchPlanner vpsPlanner,
    VpsConnector vpsConnector,
    VpsSettingsSync vpsSettings,
    VpsPackHost vpsPackHost,
    PackLibrary packs)
{
    /// <summary>How long a server gets to save and exit before the user is asked about forcing it.</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(60);

    // One server prepares at a time, so two never download the same Java or ask for the firewall at once.
    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private readonly Dictionary<ServerViewModel, CancellationTokenSource> _queue = [];
    private readonly List<ServerViewModel> _started = [];

    // The download site for a server's merged resource pack, open while that server runs.
    private readonly Dictionary<ServerViewModel, ResourcePackHost> _packHosts = [];

    // Servers whose folder is coming back from the VPS after a run.
    private readonly Dictionary<ServerViewModel, Task> _syncingBack = [];

    /// <summary>The servers whose process is running, in the order they were started.</summary>
    public IReadOnlyList<ServerViewModel> RunningServers => [.. _started.Where(s => s.Process is { IsRunning: true })];

    public bool HasRunningServer => _started.Any(s => s.Process is { IsRunning: true });

    /// <summary>A server's folder is on its way back from a VPS.</summary>
    public bool IsSyncingBack => _syncingBack.Values.Any(t => !t.IsCompleted);

    /// <summary>The running servers on this PC: only these stop when WaNut closes; VPS servers keep running.</summary>
    public IReadOnlyList<ServerViewModel> LocalRunningServers => [.. RunningServers.Where(s => s.Process is not RemoteServer)];

    /// <summary>The server being backed up or getting its Java before it starts, or null.</summary>
    public ServerViewModel? Preparing { get; private set; }

    /// <summary>True while a server gets ready or waits in line to.</summary>
    public bool IsAnyPreparing => Preparing is not null || _queue.Count > 0;

    /// <param name="automatic">A restart after a crash: no questions, since nobody may be watching.</param>
    public async Task StartAsync(ServerViewModel server, bool automatic = false)
    {
        if (server.IsPreparing || server.IsRunning)
        {
            return;
        }

        VpsProfile? vps = null;
        if (server.Metadata.VpsId is { } vpsId && (vps = app.VpsList.FirstOrDefault(v => v.Id == vpsId)) is null)
        {
            server.ShowError(Text.Get("Server_VpsMissing"));
            return;
        }

        server.BeginPreparing();
        if (!await WaitForTurnAsync(server))
        {
            server.EndPreparing();
            return;
        }

        Preparing = server;
        try
        {
            if (vps is not null)
            {
                await StartOnVpsAsync(server, vps, automatic);
                return;
            }

            if (!automatic && !ConfirmMemory(server))
            {
                return;
            }

            if (!await BackUpBeforeStartAsync(server))
            {
                return;
            }

            server.Steps.MoveTo(StepLists.Start, "Java");
            var progress = new Progress<DownloadProgress>(server.ReportJavaDownload);
            var launch = await planner.PrepareAsync(server.Metadata, progress);
            if (server.DownloadedJava)
            {
                notifier.NotifyIfAway(string.Format(Text.Get("Notify_JavaReady"), server.Name));
            }

            if (!UseFreePort(server))
            {
                return;
            }

            // Before java.exe first listens, so Windows never shows its own firewall prompt behind WaNut's window.
            if (await firewall.AskOnceAsync(launch.FileName, server.Metadata.JavaMajor) is { } change)
            {
                server.Connect.OnFirewallAsked(change);
            }

            InstallPackPlugin(server);
            await ServeMergedPackAsync(server);
            host.Start(server.Id, launch, server.Attach);
            _started.Remove(server);
            _started.Add(server);
            if (server.Process is { } started)
            {
                _ = StopPackHostAfterExitAsync(server, started);
            }
        }
        catch (ServerStartException e)
        {
            server.ShowError(Text.Get($"Server_Error_{e.Problem}"));
        }
        catch (VpsFolderMissingException)
        {
            server.ShowError(Text.Get("Server_VpsFolderMissing"));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or DownloadVerificationException or Win32Exception or InvalidDataException)
        {
            server.ShowError(string.Format(Text.Get("Server_StartFailed"), e.Message));
        }
        catch (HostKeyException e)
        {
            server.ShowError(Text.Get(e.Changed ? "Server_VpsHostKeyChanged" : "Server_VpsHostKeyNew"));
        }
        catch (VpsLoginException)
        {
            server.ShowError(Text.Get("Server_VpsLoginFailed"));
        }
        catch (VpsMemoryException e)
        {
            server.ShowError(string.Format(
                Text.Get(e.VpsTooSmall ? "Server_VpsMemoryTooSmall" : "Server_VpsMemoryTooHigh"),
                server.Metadata.MemoryMb / 1024.0,
                e.VpsMemoryMb / 1024.0,
                e.MaxServerMb / 1024.0,
                (MemoryLimits.MinimumMb + MemoryLimits.KeptForVpsSystemMb) / 1024.0));
        }
        catch (Exception e) when (e is VpsUnreachableException or SshException or InvalidOperationException)
        {
            server.ShowError(string.Format(Text.Get("Server_VpsFailed"), e.InnerException?.Message ?? e.Message));
        }
        finally
        {
            Preparing = null;
            server.EndPreparing();
            _prepareGate.Release();
        }
    }

    /// <summary>
    /// The VPS way (plan step 3): if the newest files are still on the VPS, follow the server when it still runs there
    /// or bring its files back first; then back up here, get the VPS ready and upload, and start there. No firewall,
    /// port or memory checks on this PC: none of them apply to the VPS. A folder the user keeps on the VPS
    /// (<see cref="InstanceMetadata.KeepFilesOnVps"/>) starts as it is there: nothing comes back, is backed up or uploaded.
    /// </summary>
    private async Task StartOnVpsAsync(ServerViewModel server, VpsProfile vps, bool automatic)
    {
        var useVpsCopy = false;
        if (server.Metadata.VpsCopyIsNewer)
        {
            server.VpsText = Text.Get("Status_VpsConnecting");
            var run = await vpsPlanner.CheckRunAsync(server.Metadata, vps);
            if (run.State == VpsRunState.Running)
            {
                Follow(server, vps, run.RunnerPid);
                return;
            }

            if (server.Metadata.KeepFilesOnVps)
            {
                useVpsCopy = true;
            }
            else
            {
                server.VpsText = Text.Get("Status_VpsDownloading");
                try
                {
                    await vpsPlanner.DownloadAsync(server.Metadata, vps, DownloadProgress(server));
                }
                catch (VpsFolderMissingException) when (!automatic && dialogs.Confirm(Text.Get("Server_VpsFolderMissingAsk")))
                {
                    // The VPS lost its copy and the user chose to carry on with the one here, which is uploaded below.
                }

                server.UpdateMetadata(server.Metadata with { VpsCopyIsNewer = false });
                server.VpsText = null;
            }
        }

        // The copy here is older than the one kept on the VPS, so that one is backed up on the VPS instead.
        if (!(useVpsCopy ? await BackUpOnVpsBeforeStartAsync(server) : await BackUpBeforeStartAsync(server)))
        {
            return;
        }

        await OpenVpsFirewallAsync(server, vps, automatic);

        var steps = new Progress<VpsStep>(step =>
        {
            server.VpsText = Text.Get($"Status_Vps{step}");
            server.Steps.MoveTo(StepLists.Start, step switch
            {
                VpsStep.PreparingJava => "Java",
                VpsStep.Uploading => "Upload",
                _ => "Connect",
            });
        });
        var upload = new Progress<DownloadProgress>(p =>
        {
            server.VpsText = string.Format(Text.Get("Status_VpsUploadingPercent"), p.Fraction * 100);
            server.Steps.MoveTo(StepLists.Start, "Upload");
        });
        var memoryRead = new Progress<long>(mb => app.RememberVpsMemory(vps.Id, mb));
        var launch = await vpsPlanner.PrepareAsync(server.Metadata, vps, steps, upload, memoryRead, useVpsCopy);
        server.VpsText = null;

        // From here the VPS copy is the one that counts, until it has come back.
        server.UpdateMetadata(server.Metadata with { VpsCopyIsNewer = true });
        await ServeMergedPackOnVpsAsync(server, vps, automatic);
        Track(server, vps, host.Start(server.Id, launch, server.Attach, new RemoteServerRuntime(vpsConnector, vps)));
    }

    /// <summary>
    /// Lets the server's port through the VPS's own firewall (Oracle's Ubuntu images block all but SSH). Asks once per
    /// VPS (Peanut's decision 1A); when WaNut may not or can't, the Connect tab shows the commands to run instead.
    /// Never stops the start: the reachability check after it tells whether friends get in.
    /// </summary>
    /// <summary>
    /// With two or more resource packs the server offers one merged zip: serve it from this PC and point
    /// server.properties at the address friends reach this PC on. Nothing to do for one pack (Modrinth serves it).
    /// </summary>
    /// <param name="checkLink">Whether to download the user's own link in the background and say in the console when it is stale.</param>
    private async Task ServeMergedPackAsync(ServerViewModel server, bool checkLink = true)
    {
        await StopPackHostAsync(server);
        if (packs.GetMergedPackPath(server.InstanceDir) is not { } zip)
        {
            return;
        }

        if (packs.GetCustomPackUrl(server.InstanceDir) is { } custom)
        {
            try
            {
                PackLibrary.PointMergedPackAt(Path.Combine(server.InstanceDir, GameSettingsStore.PropertiesFileName), zip, custom, PackLibrary.IsResourcePackRequired(server.InstanceDir));
                if (checkLink)
                {
                    _ = CheckCustomPackUrlAsync(server);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                server.ShowConsoleNote(string.Format(Text.Get("Server_PackHostFailed"), e.Message));
            }

            return;
        }

        if (ResourcePackAddress.Pick(LocalAddresses.Get()) is not { } address)
        {
            server.ShowConsoleNote(Text.Get("Server_PackNoAddress"));
            return;
        }

        if (Environment.ProcessPath is { } wanutExe)
        {
            await firewall.AskForPackHostOnceAsync(wanutExe);
        }

        try
        {
            var hosted = ResourcePackHost.Start(zip);
            _packHosts[server] = hosted;
            packs.PointResourcePackAt(server.InstanceDir, hosted.UrlFor(address));
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException or UnauthorizedAccessException)
        {
            await StopPackHostAsync(server);
            server.ShowConsoleNote(string.Format(Text.Get("Server_PackHostFailed"), e.Message));
        }
    }

    /// <summary>
    /// Puts WaNut's pack plugin in a Paper server's plugins folder before it starts, so a resource pack change reaches
    /// players during this run (<see cref="SendResourcePackLiveAsync"/>). Other types read the pack only at start.
    /// Never stops the start: without the plugin a pack change waits for the next start.
    /// </summary>
    private static void InstallPackPlugin(ServerViewModel server)
    {
        server.LivePacks = false;
        if (!PackPlugin.Supports(server.Metadata.Type))
        {
            return;
        }

        try
        {
            server.LivePacks = PackPlugin.EnsureInstalled(server.InstanceDir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            server.ShowConsoleNote(string.Format(Text.Get("Server_PackPluginFailed"), e.Message));
        }
    }

    /// <summary>
    /// Sends the resource pack the Packs tab now has to everyone on a running Paper server here, and to everyone who
    /// joins until it stops: shares the merged zip again (or checks the user's own link holds it), then types the
    /// plugin's command. server.properties already has the same pack for the next start.
    /// </summary>
    public async Task<LivePackOutcome> SendResourcePackLiveAsync(ServerViewModel server)
    {
        if (!server.LivePacks || server.Metadata.VpsId is not null || server.Process is not { IsRunning: true })
        {
            return LivePackOutcome.NotLive;
        }

        await ServeMergedPackAsync(server, checkLink: false);
        var merged = packs.GetMergedPackPath(server.InstanceDir);
        if (packs.GetResourcePack(server.InstanceDir) is not { } pack)
        {
            // A merged pack without an address means it could not be shared: the console says why.
            return merged is not null ? LivePackOutcome.Failed
                : await server.SendCommandAsync(LivePackCommand.Clear) ? LivePackOutcome.Cleared : LivePackOutcome.Failed;
        }

        if (merged is not null && packs.GetCustomPackUrl(server.InstanceDir) is not null)
        {
            try
            {
                if ((await packs.CheckCustomPackUrlAsync(server.InstanceDir)).Status != ResourcePackLinkStatus.Match)
                {
                    return LivePackOutcome.NeedsUpload;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or HttpRequestException)
            {
                return LivePackOutcome.NeedsUpload;
            }
        }

        if (pack.Sha1 is null || !Uri.TryCreate(pack.Url, UriKind.Absolute, out var url))
        {
            return LivePackOutcome.Failed;
        }

        string command;
        try
        {
            command = LivePackCommand.Set(url, pack.Sha1, pack.Required);
        }
        catch (ArgumentException)
        {
            return LivePackOutcome.Failed;
        }

        return await server.SendCommandAsync(command) ? LivePackOutcome.Sent : LivePackOutcome.Failed;
    }

    /// <summary>
    /// The VPS version of <see cref="ServeMergedPackAsync"/>: with two or more resource packs the merged zip goes up to
    /// the VPS, which serves it on its own port, and the VPS's server.properties gets the address and SHA-1. Never stops
    /// the start: a failure leaves a console note and the server runs without the pack.
    /// </summary>
    private async Task ServeMergedPackOnVpsAsync(ServerViewModel server, VpsProfile vps, bool automatic)
    {
        if (packs.GetMergedPackPath(server.InstanceDir) is not { } zip)
        {
            return;
        }

        if (packs.GetCustomPackUrl(server.InstanceDir) is { } custom)
        {
            await PointVpsPackAtCustomUrlAsync(server, vps, zip, custom);
            return;
        }

        server.VpsText = Text.Get("Status_VpsPackHost");
        try
        {
            var hosted = await vpsPackHost.StartAsync(vps, server.Id, SftpSyncTree.ServerRoot(server.Id), zip);
            if (hosted is null)
            {
                server.ShowConsoleNote(Text.Get("Server_VpsPackNoWebServer"));
                return;
            }

            var required = PackLibrary.IsResourcePackRequired(server.InstanceDir);
            if (server.Metadata.KeepFilesOnVps)
            {
                // The VPS's copy is the newer one: take its other settings, change only the pack lines, send it back.
                await vpsSettings.PullAsync(server.Id, vps);
            }

            PackLibrary.PointMergedPackAt(Path.Combine(server.InstanceDir, GameSettingsStore.PropertiesFileName), zip, hosted.Url, required);
            await vpsSettings.PushAsync(server.Id, vps);
            await OpenVpsPackPortAsync(server, vps, hosted.Port, automatic);
            _ = CheckVpsPackReachableAsync(server, vps.Host, hosted.Port);
        }
        catch (Exception e) when (IsVpsProblem(e) || e is FileNotFoundException)
        {
            server.ShowConsoleNote(string.Format(Text.Get("Server_PackHostFailed"), VpsMessage(e)));
        }
        finally
        {
            server.VpsText = null;
        }
    }

    /// <summary>The user hosts the merged pack: nothing is uploaded or opened, only the VPS's server.properties changes.</summary>
    private async Task PointVpsPackAtCustomUrlAsync(ServerViewModel server, VpsProfile vps, string zip, Uri custom)
    {
        server.VpsText = Text.Get("Status_VpsPackAddress");
        try
        {
            if (server.Metadata.KeepFilesOnVps)
            {
                await vpsSettings.PullAsync(server.Id, vps);
            }

            PackLibrary.PointMergedPackAt(Path.Combine(server.InstanceDir, GameSettingsStore.PropertiesFileName), zip, custom, PackLibrary.IsResourcePackRequired(server.InstanceDir));
            await vpsSettings.PushAsync(server.Id, vps);
            _ = CheckCustomPackUrlAsync(server);
        }
        catch (Exception e) when (IsVpsProblem(e) || e is FileNotFoundException)
        {
            server.ShowConsoleNote(string.Format(Text.Get("Server_PackHostFailed"), VpsMessage(e)));
        }
        finally
        {
            server.VpsText = null;
        }
    }

    /// <summary>Downloads the user's link in the background and says in the console when players would not get this zip.</summary>
    private async Task CheckCustomPackUrlAsync(ServerViewModel server)
    {
        var check = await packs.CheckCustomPackUrlAsync(server.InstanceDir);
        server.ShowConsoleNote(check.Status switch
        {
            ResourcePackLinkStatus.Match => Text.Get("Server_PackLinkOk"),
            ResourcePackLinkStatus.Different => Text.Get("Server_PackLinkDifferent"),
            ResourcePackLinkStatus.WebPage => Text.Get("Server_PackLinkWebPage"),
            _ => string.Format(Text.Get("Server_PackLinkUnreachable"), check.Detail),
        });
    }

    /// <summary>Lets the pack download port through the VPS's firewall, by the same answer the game port got; otherwise tells which commands to run.</summary>
    private async Task OpenVpsPackPortAsync(ServerViewModel server, VpsProfile vps, int port, bool automatic)
    {
        var (_, hostFirewall) = await vpsPlanner.CheckFirewallAsync(vps);
        if (hostFirewall.IsOpen(port) == true)
        {
            return;
        }

        if (hostFirewall.OpenCommand(port) is { } command && MayOpenFirewall(vps.Id, port, automatic))
        {
            try
            {
                await vpsPlanner.OpenFirewallAsync(vps, command);
                server.ShowConsoleNote(string.Format(Text.Get("Server_VpsFirewallOpened"), port));
                return;
            }
            catch (InvalidOperationException e)
            {
                server.ShowConsoleNote(string.Format(Text.Get("Server_VpsFirewallFailed"), e.Message));
            }
        }

        server.ShowConsoleNote(string.Format(Text.Get("Server_VpsPackPortManual"), port, hostFirewall.ManualCommands(port) ?? string.Empty));
    }

    /// <summary>
    /// The VPS's own firewall can be open while the cloud provider's (security list, security group) still drops the
    /// pack port, and then every player's download fails with nothing said. One connection from this PC tells; it runs
    /// beside the start so the 8 second wait costs nothing.
    /// </summary>
    private async Task CheckVpsPackReachableAsync(ServerViewModel server, string host, int port)
    {
        var reach = await VpsReachability.CheckAsync(host, port);
        if (reach is VpsReach.NoAnswer or VpsReach.Refused)
        {
            server.ShowConsoleNote(string.Format(Text.Get("Server_VpsPackUnreachable"), port));
        }
    }

    private async Task StopPackHostAfterExitAsync(ServerViewModel server, IRunningServer process)
    {
        await process.Exited;
        await StopPackHostAsync(server);
    }

    private async Task StopPackHostAsync(ServerViewModel server)
    {
        if (_packHosts.Remove(server, out var hosted))
        {
            await hosted.DisposeAsync();
        }
    }

    private async Task OpenVpsFirewallAsync(ServerViewModel server, VpsProfile vps, bool automatic)
    {
        server.Connect.VpsFirewallCommands = null;
        server.VpsText = Text.Get("Status_VpsConnecting");
        server.Steps.MoveTo(StepLists.Start, "Connect");
        var port = ServerSettingsStore.Load(server.InstanceDir).Port;
        var (info, firewall) = await vpsPlanner.CheckFirewallAsync(vps);
        app.UpdateVps(vps.Id, v => v with { MemoryMb = info.MemoryMb, Provider = info.Provider });
        if (firewall.IsOpen(port) == true)
        {
            return;
        }

        if (firewall.OpenCommand(port) is { } command && MayOpenFirewall(vps.Id, port, automatic))
        {
            server.VpsText = Text.Get("Status_VpsOpeningFirewall");
            try
            {
                await vpsPlanner.OpenFirewallAsync(vps, command);
                server.ShowConsoleNote(string.Format(Text.Get("Server_VpsFirewallOpened"), port));
                return;
            }
            catch (InvalidOperationException e)
            {
                server.ShowConsoleNote(string.Format(Text.Get("Server_VpsFirewallFailed"), e.Message));
            }
        }

        server.Connect.VpsFirewallCommands = firewall.ManualCommands(port);
    }

    private bool MayOpenFirewall(string vpsId, int port, bool automatic)
    {
        if (app.VpsList.FirstOrDefault(v => v.Id == vpsId) is not { } vps)
        {
            return false;
        }

        if (vps.OpenFirewall is { } answer)
        {
            return answer;
        }

        // A restart after a crash asks nothing, since nobody may be watching.
        if (automatic)
        {
            return false;
        }

        var allowed = dialogs.Confirm(string.Format(Text.Get("Server_VpsFirewallAsk"), vps.Name, port));
        app.UpdateVps(vpsId, v => v with { OpenFirewall = allowed });
        return allowed;
    }

    /// <summary>Follows a server that is already running on the VPS, such as one left running when WaNut closed.</summary>
    private void Follow(ServerViewModel server, VpsProfile vps, int runnerPid) =>
        Track(server, vps, host.Start(server.Id, VpsLaunchPlanner.AttachLaunch(server.Metadata), server.Attach, new RemoteServerRuntime(vpsConnector, vps, runnerPid)));

    private void Track(ServerViewModel server, VpsProfile vps, IRunningServer process)
    {
        server.RunningPort = 0; // The VPS port takes nothing from this PC.
        _started.Remove(server);
        _started.Add(server);
        _syncingBack[server] = SyncBackAfterExitAsync(server, process, vps);
    }

    /// <summary>
    /// For a server whose newest files are on a VPS while WaNut isn't following it (WaNut was closed, or the connection
    /// was lost): follows it again when it still runs there, otherwise brings its files back. Runs when WaNut starts,
    /// and from the button on the VPS banner (<paramref name="userAsked"/>); only the button brings back a folder the
    /// user keeps on the VPS.
    /// </summary>
    public async Task ReconnectAsync(ServerViewModel server, bool userAsked = false)
    {
        if (!server.Metadata.VpsCopyIsNewer || server.IsRunning || server.IsPreparing || _syncingBack.ContainsKey(server))
        {
            return;
        }

        if (app.VpsList.FirstOrDefault(v => v.Id == server.Metadata.VpsId) is not { } vps)
        {
            server.ShowError(Text.Get("Server_VpsMissing"));
            return;
        }

        server.ErrorText = null;
        server.BeginSyncBack(Text.Get("Status_VpsChecking"));
        VpsRun run;
        try
        {
            run = await vpsPlanner.CheckRunAsync(server.Metadata, vps);
        }
        catch (Exception e) when (IsVpsProblem(e))
        {
            server.ShowError(string.Format(Text.Get("Server_VpsCheckFailed"), VpsMessage(e)));
            return;
        }
        finally
        {
            server.EndSyncBack();
        }

        if (run.State == VpsRunState.Running)
        {
            Follow(server, vps, run.RunnerPid);
            return;
        }

        if (server.Metadata.KeepFilesOnVps && !userAsked)
        {
            return;
        }

        var back = SyncBackAsync(server, vps);
        _syncingBack[server] = back;
        await back;
    }

    /// <summary>
    /// Once the run on the VPS ended, brings the server's folder back here, unless the user keeps it there. A failure
    /// keeps it on the VPS until the next try.
    /// </summary>
    private async Task SyncBackAfterExitAsync(ServerViewModel server, IRunningServer process, VpsProfile vps)
    {
        await process.Exited;
        if (process is RemoteServer { ConnectionLost: true } or RemoteServer { Detached: true } || server.Metadata.KeepFilesOnVps)
        {
            _syncingBack.Remove(server);
            return;
        }

        await SyncBackAsync(server, vps);
    }

    /// <summary>Downloads the folder, then backs it up here, the same as before a start (plan step 4).</summary>
    private async Task SyncBackAsync(ServerViewModel server, VpsProfile vps)
    {
        server.BeginSyncBack(Text.Get("Status_VpsDownloading"));
        try
        {
            await vpsPlanner.DownloadAsync(server.Metadata, vps, DownloadProgress(server));
            server.UpdateMetadata(server.Metadata with { VpsCopyIsNewer = false });
            server.VpsText = null;
            await BackUpAfterVpsAsync(server);
        }
        catch (VpsFolderMissingException)
        {
            server.Steps.Hide(StepLists.Stop);
            server.ShowError(Text.Get("Server_VpsFolderMissing"));
        }
        catch (Exception e)
        {
            // Everything is caught: this task is kept and awaited when WaNut closes, where a fault would break the
            // shutdown. Whatever failed, the files stay on the VPS until the next try.
            server.Steps.Hide(StepLists.Stop);
            server.ShowError(string.Format(Text.Get("Server_VpsSyncBackFailed"), VpsMessage(e)));
        }
        finally
        {
            server.EndSyncBack();
            server.ReloadFiles();
            _syncingBack.Remove(server);
        }
    }

    /// <summary>The world as it came back from the VPS. A failure only shows on the Backups tab: the files are here now.</summary>
    private async Task BackUpAfterVpsAsync(ServerViewModel server)
    {
        try
        {
            if (await backups.CreateAsync(server.InstanceDir, BackupReason.Vps, new Progress<double>(server.ReportBackup)) is not null)
            {
                CleanUp(server);
            }
        }
        catch (Exception e) when (e is BackupException or IOException or UnauthorizedAccessException)
        {
            server.Backups.ErrorText = string.Format(Text.Get("Backups_AfterVpsFailed"), e is BackupException b ? Text.Get($"Backups_Problem_{b.Problem}") : e.Message);
        }
        finally
        {
            server.EndBackup();
            server.Backups.Reload();
        }
    }

    private static Progress<DownloadProgress> DownloadProgress(ServerViewModel server) =>
        new(p => server.VpsText = string.Format(Text.Get("Status_VpsDownloadingPercent"), p.Fraction * 100));

    /// <summary>
    /// Copies the settings file from the VPS while the server's newest files stay there, so settings can be edited
    /// without bringing the world back. False (with the reason shown) when the VPS couldn't be reached.
    /// </summary>
    public async Task<bool> PullSettingsAsync(ServerViewModel server) =>
        await SyncSettingsAsync(server, (vps, token) => vpsSettings.PullAsync(server.Id, vps, token), "Server_VpsSettingsLoadFailed");

    /// <summary>Sends the settings file edited here to the VPS; applied the next time the server starts there.</summary>
    public async Task<bool> PushSettingsAsync(ServerViewModel server) =>
        await SyncSettingsAsync(server, (vps, token) => vpsSettings.PushAsync(server.Id, vps, token), "Server_VpsSettingsSaveFailed");

    private async Task<bool> SyncSettingsAsync(ServerViewModel server, Func<VpsProfile, CancellationToken, Task> run, string failedKey)
    {
        if (app.VpsList.FirstOrDefault(v => v.Id == server.Metadata.VpsId) is not { } vps)
        {
            server.ShowError(Text.Get("Server_VpsMissing"));
            return false;
        }

        try
        {
            await run(vps, CancellationToken.None);
            return true;
        }
        catch (VpsFolderMissingException)
        {
            server.ShowError(Text.Get("Server_VpsSettingsMissing"));
            return false;
        }
        catch (Exception e) when (IsVpsProblem(e))
        {
            server.ShowError(string.Format(Text.Get(failedKey), VpsMessage(e)));
            return false;
        }
    }

    /// <summary>Opens the server's folder on its VPS for the Files tab. The connection closes when the returned file system is disposed.</summary>
    /// <exception cref="InvalidOperationException">The VPS is no longer in App settings.</exception>
    /// <summary>The name <see cref="RunnerScript.UnitName"/> gives the server's service on its VPS, or null.</summary>
    public string? VpsUnitName(ServerViewModel server) =>
        app.VpsList.FirstOrDefault(v => v.Id == server.Metadata.VpsId) is { } vps && RunnerScript.IsPlainUserName(vps.User)
            ? RunnerScript.UnitName(vps.User, SftpSyncTree.ServerRoot(server.Id))
            : null;

    public async Task<IServerFileSystem> OpenVpsFilesAsync(ServerViewModel server, CancellationToken cancellationToken)
    {
        if (app.VpsList.FirstOrDefault(v => v.Id == server.Metadata.VpsId) is not { } vps)
        {
            throw new InvalidOperationException(Text.Get("Server_VpsMissing"));
        }

        var session = new VpsSession(vpsConnector, vps);
        try
        {
            return await RemoteVpsAdapter.OpenAsync(session, SftpSyncTree.ServerRoot(server.Id), ownsSession: true, cancellationToken);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Opens the server's folder on its VPS for a datapack hot-plug, with the running server's console. The connection
    /// closes when the returned connection's <see cref="HotplugConnection.Files"/> is disposed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The server isn't running on its VPS, or the VPS is no longer in App settings.</exception>
    public async Task<HotplugConnection> OpenVpsHotplugAsync(ServerViewModel server, CancellationToken cancellationToken)
    {
        if (server.Process is not { IsRunning: true } process || !server.RunsOnVps)
        {
            throw new InvalidOperationException(Text.Get("Hotplug_NotRunning"));
        }

        if (app.VpsList.FirstOrDefault(v => v.Id == server.Metadata.VpsId) is not { } vps)
        {
            throw new InvalidOperationException(Text.Get("Server_VpsMissing"));
        }

        var session = new VpsSession(vpsConnector, vps);
        try
        {
            var files = await RemoteVpsAdapter.OpenAsync(session, SftpSyncTree.ServerRoot(server.Id), ownsSession: true, cancellationToken);
            return new HotplugConnection(session, files, process);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>The words for a failure of the Files tab, or null when it is not a VPS problem (a bug that should surface).</summary>
    public string? DescribeVpsFilesProblem(Exception e) => e switch
    {
        DirectoryNotFoundException => Text.Get("Files_NoFolder"),
        WorkspaceRootException => e.Message,
        FileNotFoundException => e.Message,
        ArgumentException => e.Message,
        _ when IsVpsProblem(e) => VpsMessage(e),
        _ => null,
    };

    /// <summary>Failures that come from reaching or using the VPS (or this PC's files), worded with <see cref="VpsMessage"/>.</summary>
    internal static bool IsVpsProblem(Exception e) =>
        e is IOException or UnauthorizedAccessException or SshException or VpsUnreachableException or VpsLoginException or HostKeyException or InvalidOperationException;

    internal static string VpsMessage(Exception e) => e switch
    {
        HostKeyException h => Text.Get(h.Changed ? "Server_VpsHostKeyChanged" : "Server_VpsHostKeyNew"),
        VpsLoginException => Text.Get("Server_VpsLoginFailed"),
        _ => e.InnerException?.Message ?? e.Message,
    };

    /// <summary>Completes once the server's folder is back from the VPS, or right away when nothing is coming back.</summary>
    public Task WaitForSyncBackAsync(ServerViewModel server) =>
        _syncingBack.GetValueOrDefault(server) ?? Task.CompletedTask;

    /// <summary>Waits while another server gets ready. False when the wait was cancelled with Stop.</summary>
    private async Task<bool> WaitForTurnAsync(ServerViewModel server)
    {
        if (_prepareGate.Wait(0))
        {
            return true;
        }

        using var cancel = new CancellationTokenSource();
        _queue[server] = cancel;
        server.IsQueued = true;
        try
        {
            await _prepareGate.WaitAsync(cancel.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _queue.Remove(server);
            server.IsQueued = false;
        }
    }

    /// <summary>Warns when the servers together would leave Windows too little memory; the user may start anyway.</summary>
    private bool ConfirmMemory(ServerViewModel server)
    {
        var running = RunningServers.Where(s => s != server && s.Metadata.VpsId is null).Select(s => s.Metadata.MemoryMb).ToList();
        var total = MemoryLimits.TotalPhysicalMb();
        if (!MemoryLimits.IsTooMuchTogether(server.Metadata.MemoryMb, running, total))
        {
            return true;
        }

        var together = (server.Metadata.MemoryMb + running.Sum()) / 1024.0;
        return dialogs.Confirm(string.Format(Text.Get("Server_MemoryTogetherConfirm"), server.Name, together, total / 1024.0));
    }

    /// <summary>
    /// Keeps the server's port unless another running server or program has it; then the next free one is saved
    /// to server.properties and the console says so. False when no port nearby is free.
    /// </summary>
    private bool UseFreePort(ServerViewModel server)
    {
        var settings = ServerSettingsStore.Load(server.InstanceDir);
        var taken = RunningServers.Where(s => s != server).Select(s => s.RunningPort).ToList();
        if (ServerPorts.Pick(settings.Port, taken, CrashFixes.IsPortFree) is not { } port)
        {
            server.ShowError(string.Format(Text.Get("Server_NoFreePort"), settings.Port));
            return false;
        }

        if (port != settings.Port)
        {
            ServerSettingsStore.Save(server.InstanceDir, settings, settings with { Port = port });
            server.OnPortMoved(settings.Port, port);
        }

        server.RunningPort = port;
        return true;
    }

    /// <summary>
    /// Backs the world up and applies the cleanup rules (decision 7). If the backup fails, the user decides whether
    /// to start anyway. Returns false to cancel the start.
    /// </summary>
    private async Task<bool> BackUpBeforeStartAsync(ServerViewModel server)
    {
        string problem;
        server.Backups.ErrorText = null;
        server.Backups.DoneText = null;
        try
        {
            var backup = await backups.CreateAsync(server.InstanceDir, BackupReason.Start, new Progress<double>(server.ReportBackup));
            if (backup is not null)
            {
                CleanUp(server);
            }

            return true;
        }
        catch (BackupException e)
        {
            problem = Text.Get($"Backups_Problem_{e.Problem}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = e.Message;
        }
        finally
        {
            server.EndBackup();
            server.Backups.Reload();
        }

        return dialogs.Confirm(string.Format(Text.Get("Server_BackupFailedConfirm"), problem));
    }

    /// <summary>
    /// <see cref="BackUpBeforeStartAsync"/> for a folder kept on the VPS: packed and cleaned up there, so nothing has
    /// to come back. If it fails, the user decides whether to start anyway.
    /// </summary>
    private async Task<bool> BackUpOnVpsBeforeStartAsync(ServerViewModel server)
    {
        string problem;
        server.Backups.ErrorText = null;
        server.Backups.DoneText = null;
        server.VpsText = Text.Get("Status_VpsBackingUp");
        try
        {
            await using var files = await OpenVpsFilesAsync(server, CancellationToken.None);
            var vpsBackups = new ServerFolderBackups(backups);
            if (await vpsBackups.CreateAsync(files, BackupReason.Start) is not null)
            {
                try
                {
                    await vpsBackups.CleanupAsync(files, app.BackupRules, DateTimeOffset.Now);
                }
                catch (Exception e) when (IsVpsProblem(e))
                {
                    server.Backups.ErrorText = string.Format(Text.Get("Backups_CleanupFailed"), VpsMessage(e));
                }
            }

            return true;
        }
        catch (BackupException e)
        {
            problem = Text.Get($"Backups_Problem_{e.Problem}");
        }
        catch (Exception e) when (IsVpsProblem(e))
        {
            problem = VpsMessage(e);
        }
        finally
        {
            server.VpsText = null;
        }

        return dialogs.Confirm(string.Format(Text.Get("Server_BackupFailedConfirm"), problem));
    }

    private void CleanUp(ServerViewModel server)
    {
        try
        {
            backups.Cleanup(server.InstanceDir, app.BackupRules);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The new backup is safe; an old one that could not be deleted is tried again next time.
            server.Backups.ErrorText = string.Format(Text.Get("Backups_CleanupFailed"), e.Message);
        }
    }

    /// <summary>
    /// Sends "stop" and waits for the world to be saved. If that takes too long, asks the user whether to force it;
    /// "No" keeps waiting. Completes once the server has exited.
    /// </summary>
    public async Task StopAsync(ServerViewModel server)
    {
        if (_queue.TryGetValue(server, out var waiting))
        {
            waiting.Cancel();
            return;
        }

        var process = server.Process;
        if (process is null || !process.IsRunning)
        {
            return;
        }

        // Stopping saves the world, which would change files the backup is still copying.
        await server.Backups.WaitForLiveBackupAsync();
        while (!await process.StopAsync(StopTimeout))
        {
            if (dialogs.Confirm(string.Format(Text.Get("Server_ForceStopConfirm"), server.Name, (int)StopTimeout.TotalSeconds)))
            {
                process.Kill();
                await process.Exited;
                break;
            }
        }
    }

    /// <summary>
    /// Before WaNut closes: stops every server on this PC at once, lets go of the VPS servers (they keep running there
    /// and WaNut follows them again on its next start, plan decision 5A), waits for folders coming back, then removes
    /// the router rules and ends the playit agent.
    /// </summary>
    public async Task ShutdownAsync()
    {
        foreach (var waiting in _queue.Values.ToList())
        {
            waiting.Cancel();
        }

        // One already stopping on the VPS finishes and comes back; any other is left running there.
        foreach (var server in RunningServers)
        {
            if (server.Process is RemoteServer remote && remote.Status != ServerStatus.Stopping)
            {
                remote.Detach();
            }
        }

        // The router rules and the playit agent must go even when a stop or a download failed.
        try
        {
            await Task.WhenAll(LocalRunningServers.Select(StopAsync));
            await Task.WhenAll(_syncingBack.Values.ToList());
        }
        finally
        {
            try
            {
                await portForwards.CloseAnyAsync();
            }
            finally
            {
                tunnels.StopAny();
            }
        }
    }

    /// <summary>A deleted server must not be kept as one that ran.</summary>
    public void Forget(ServerViewModel server) => _started.Remove(server);
}
