using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WaNut.App.Resources;
using WaNut.App.Services;
using WaNut.Core.Hosting;
using WaNut.Core.Network;
using WaNut.Core.Remote.Reach;
using WaNut.Core.Settings;
using WaNut.Core.Sharing;
using WaNut.Core.Tunnels;

namespace WaNut.App.ViewModels;

/// <summary>
/// The Connect tab: the addresses friends use to join (one per network adapter, with Copy) and whether Windows
/// Firewall lets them through, the port on the router (UPnP) and the playit.gg tunnel for friends over the internet.
/// </summary>
public sealed partial class ConnectViewModel : ObservableObject
{
    // Only these fixed sites can be opened from the guide.
    private static readonly Dictionary<string, Uri> ToolSites = new()
    {
        [nameof(AdapterKind.RadminVpn)] = new("https://www.radmin-vpn.com/"),
        [nameof(AdapterKind.ZeroTier)] = new("https://www.zerotier.com/"),
        [nameof(AdapterKind.Tailscale)] = new("https://tailscale.com/"),
        [nameof(AdapterKind.Hamachi)] = new("https://vpn.net/"),
    };

    private static readonly Uri PlayitTunnelsPage = new("https://playit.gg/account/tunnels");

    private readonly ServerViewModel _server;
    private readonly FirewallService _firewall;
    private readonly PortForwardService _portForwards;
    private readonly TunnelService _tunnels;
    private readonly IClipboardService _clipboard;
    private int _firewallCheck;

    // The router's internet address while the port is forwarded, listed with the other addresses.
    private IPAddress? _routerAddress;
    private int _routerPort;

    // The playit.gg address while the tunnel runs, and the approval in the browser while it is awaited.
    private string? _tunnelAddress;
    private CancellationTokenSource? _tunnelSetup;

    // The check from this PC to the server on the VPS; cancelled when the server stops.
    private CancellationTokenSource? _vpsReachCheck;

    public ConnectViewModel(
        ServerViewModel server, FirewallService firewall, PortForwardService portForwards, TunnelService tunnels, IClipboardService clipboard,
        AppSettingsViewModel app)
    {
        App = app;
        _server = server;
        _firewall = firewall;
        _portForwards = portForwards;
        _clipboard = clipboard;
        OpenRouterPort = server.Metadata.OpenRouterPort;
        RouterNote = OpenRouterPort ? Text.Get("Connect_RouterWhenStarted") : null;
        _tunnels = tunnels;
        UsePlayitTunnel = server.Metadata.UsePlayitTunnel;
        IsTunnelSetUp = tunnels.IsSetUp;
        TunnelNote = IdleTunnelNote();
    }

    public ObservableCollection<ConnectAddressViewModel> Addresses { get; } = [];

    /// <summary>For the invite note, which every server shares.</summary>
    public AppSettingsViewModel App { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FirewallText), nameof(ShowFirewallOk), nameof(ShowFirewallProblem), nameof(CanAllowFirewall))]
    [NotifyCanExecuteChangedFor(nameof(AllowFirewallCommand))]
    private FirewallState? _firewallState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FirewallText), nameof(CanAllowFirewall))]
    [NotifyCanExecuteChangedFor(nameof(AllowFirewallCommand))]
    private bool _isCheckingFirewall;

    [ObservableProperty]
    private string? _firewallMessage;

    [ObservableProperty]
    private string? _copiedText;

    /// <summary>Forward the port on the router while this server runs (saved in instance.json).</summary>
    [ObservableProperty]
    private bool _openRouterPort;

    [ObservableProperty]
    private bool _isAskingRouter;

    /// <summary>How the router answered when all is well, or what happens next.</summary>
    [ObservableProperty]
    private string? _routerNote;

    /// <summary>Why friends still can't come in over the internet, with what to do.</summary>
    [ObservableProperty]
    private string? _routerProblem;

    /// <summary>Run the playit.gg tunnel while this server runs (saved in instance.json).</summary>
    [ObservableProperty]
    private bool _usePlayitTunnel;

    [ObservableProperty]
    private bool _isTunnelBusy;

    /// <summary>The approval page while WaNut waits for the user to approve it on playit.gg.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaitingForApproval))]
    private Uri? _claimUrl;

    [ObservableProperty]
    private string? _tunnelNote;

    [ObservableProperty]
    private string? _tunnelProblem;

    [ObservableProperty]
    private bool _isTunnelSetUp;

    [ObservableProperty]
    private string? _errorText;

    public bool IsWaitingForApproval => ClaimUrl is not null;

    public bool HasAddresses => Addresses.Count > 0;

    /// <summary>The address that reaches the most friends, for the header and the Overview tab; null when there is none.</summary>
    public ConnectAddressViewModel? BestAddress => ShareAddress.Pick(Addresses, a => a.Kind);

    /// <summary>True for a moment after an address was copied, for the check mark on the header's copy button.</summary>
    [ObservableProperty]
    private bool _justCopied;

    private int _copies;

    /// <summary>The server runs on one of the user's VPS hosts: friends use its address, and this PC's network doesn't matter.</summary>
    public bool RunsOnVps => _server.Metadata.VpsId is not null;

    public bool ShowsThisPcNetwork => !RunsOnVps;

    /// <summary>The last check from this PC to the server on the VPS; null before the first one and once it stops.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VpsReachText), nameof(ShowVpsReachOk), nameof(ShowVpsReachProblem), nameof(ShowVpsReachInfo), nameof(ShowVpsFirewallCommands))]
    private VpsReach? _vpsReach;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VpsReachText), nameof(ShowVpsReachOk), nameof(ShowVpsReachProblem), nameof(ShowVpsReachInfo))]
    [NotifyCanExecuteChangedFor(nameof(CheckVpsReachCommand))]
    private bool _isCheckingVpsReach;

    public string? VpsReachText => VpsEndpoint() is not { } endpoint
        ? null
        : IsCheckingVpsReach
            ? string.Format(Text.Get("Connect_VpsReachChecking"), endpoint)
            : VpsReach is { } reach ? string.Format(Text.Get(ReachKey(reach)), endpoint, LoadPort()) : null;

    /// <summary>For no answer, the cloud firewall's own name and steps when the provider is known.</summary>
    private string ReachKey(VpsReach reach) =>
        reach == Core.Remote.Reach.VpsReach.NoAnswer && App.VpsList.FirstOrDefault(v => v.Id == _server.Metadata.VpsId)?.Provider == Core.Remote.VpsProvider.Oracle
            ? "Connect_VpsReach_NoAnswer_Oracle"
            : $"Connect_VpsReach_{reach}";

    /// <summary>
    /// What to paste on the VPS to open the port when WaNut may not or can't (no password-less sudo); set at each VPS
    /// start, null when nothing is known to be needed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVpsFirewallCommands))]
    private string? _vpsFirewallCommands;

    public bool ShowVpsFirewallCommands => VpsFirewallCommands is not null && VpsReach != Core.Remote.Reach.VpsReach.Open;

    [RelayCommand]
    private void CopyVpsFirewallCommands()
    {
        if (VpsFirewallCommands is { } commands)
        {
            CopiedText = _clipboard.TrySetText(commands) ? Text.Get("Connect_VpsFirewallCopied") : null;
        }
    }

    public bool ShowVpsReachOk => !IsCheckingVpsReach && VpsReach == Core.Remote.Reach.VpsReach.Open;

    public bool ShowVpsReachProblem => !IsCheckingVpsReach && VpsReach is Core.Remote.Reach.VpsReach.Refused or Core.Remote.Reach.VpsReach.NoAnswer;

    /// <summary>Checking, or a result that says nothing about the VPS: plain text.</summary>
    public bool ShowVpsReachInfo => VpsReachText is not null && !ShowVpsReachOk && !ShowVpsReachProblem;

    /// <summary>The Server tab changed where this server runs.</summary>
    internal void OnRunLocationChanged()
    {
        OnPropertyChanged(nameof(RunsOnVps));
        OnPropertyChanged(nameof(ShowsThisPcNetwork));
        LoadAddresses();
    }

    public bool ShowFirewallOk => FirewallState == Core.Network.FirewallState.Allowed;

    public bool ShowFirewallProblem => FirewallState is Core.Network.FirewallState.NotAllowed or Core.Network.FirewallState.Blocked;

    public string? FirewallText => IsCheckingFirewall
        ? Text.Get("Connect_FirewallChecking")
        : FirewallState is { } state ? Text.Get($"Connect_Firewall_{state}") : null;

    public bool CanAllowFirewall => !IsCheckingFirewall && ShowFirewallProblem;

    /// <summary>
    /// The tab was opened: adapters come and go (Radmin VPN connects, Wi-Fi changes), and the port may have changed.
    /// The firewall note stays, since it may answer the question asked when the server started.
    /// </summary>
    public void OnShown()
    {
        IsTunnelSetUp = _tunnels.IsSetUp;
        CopiedText = null;
        ErrorText = null;
        LoadAddresses();
        if (!RunsOnVps)
        {
            _ = CheckFirewallAsync(keepMessage: true);
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        LoadAddresses();

        // A new tunnel can take a moment to get its address from playit.gg.
        if (UsePlayitTunnel && _server.IsRunning && _tunnelAddress is null && !IsTunnelBusy && _tunnels.IsSetUp)
        {
            _ = StartTunnelAsync();
        }

        _ = CheckFirewallAsync();
    }

    [RelayCommand]
    private void Copy(ConnectAddressViewModel? address)
    {
        if (address is null)
        {
            return;
        }

        if (_clipboard.TrySetText(address.Endpoint))
        {
            ErrorText = null;
            CopiedText = string.Format(Text.Get("Connect_Copied"), address.Endpoint);
            _ = ShowJustCopiedAsync();
        }
        else
        {
            CopiedText = null;
            ErrorText = Text.Get("Connect_CopyFailed");
        }
    }

    private async Task ShowJustCopiedAsync()
    {
        // Copying again keeps the check mark for the full time.
        var copy = ++_copies;
        JustCopied = true;
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (copy == _copies)
        {
            JustCopied = false;
        }
    }

    /// <summary>Copies a ready-to-paste invite: name, version, every address, the host's note and, for a modded server, the mods.</summary>
    [RelayCommand]
    private void CopyInvite()
    {
        LoadAddresses();
        var mods = Core.Instances.ServerCreator.LoadsMods(_server.Metadata.Type)
            ? _server.Mods.Installed.Select(m => m.Name).ToList()
            : [];
        var content = new InviteCardContent(
            _server.Name, _server.TypeAndVersionText, Addresses.Select(a => (a.Title, a.Endpoint)).ToList(), App.InviteNote, mods);
        var labels = new InviteCardLabels(
            Text.Get("Invite_Title"), Text.Get("Invite_Version"), Text.Get("Invite_Addresses"), Text.Get("Invite_NoAddress"),
            Text.Get("Invite_Note"), string.Format(Text.Get("Invite_Mods"), Text.Get($"CreateServer_Type{_server.Metadata.Type}")));

        if (_clipboard.TrySetText(InviteCard.Compose(content, labels)))
        {
            ErrorText = null;
            CopiedText = Text.Get("Invite_Copied");
        }
        else
        {
            CopiedText = null;
            ErrorText = Text.Get("Connect_CopyFailed");
        }
    }

    [RelayCommand(CanExecute = nameof(CanAllowFirewall))]
    private async Task AllowFirewallAsync()
    {
        var major = _server.Metadata.JavaMajor;
        if (_firewall.FindJavaExe(major) is not { } javaExe)
        {
            FirewallMessage = Text.Get("Connect_FirewallNoJava");
            return;
        }

        IsCheckingFirewall = true;
        try
        {
            ShowFirewallChange(await _firewall.AllowAsync(javaExe, major), javaExe);
        }
        finally
        {
            IsCheckingFirewall = false;
        }

        await CheckFirewallAsync(keepMessage: true);
    }

    [RelayCommand]
    private static void OpenSite(string? tool)
    {
        if (tool is not null && ToolSites.TryGetValue(tool, out var site))
        {
            ShellOpener.TryOpen(site);
        }
    }

    /// <summary>False when the choice could not be saved; the error is shown, since WPF swallows what a setter throws.</summary>
    private bool SaveMetadata(Core.Instances.InstanceMetadata metadata)
    {
        try
        {
            _server.UpdateMetadata(metadata);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _server.ShowError(string.Format(Text.Get("Settings_SaveFailed"), e.Message));
            return false;
        }
    }

    partial void OnOpenRouterPortChanged(bool value)
    {
        if (value == _server.Metadata.OpenRouterPort)
        {
            return;
        }

        if (!SaveMetadata(_server.Metadata with { OpenRouterPort = value }))
        {
            return;
        }

        if (value && _server.IsRunning)
        {
            _ = OpenRouterPortNowAsync();
        }
        else
        {
            _ = CloseRouterPortAsync();
        }
    }

    /// <summary>The port is forwarded while the server runs, and the rule is removed once it stops.</summary>
    internal void OnServerStatusChanged(ServerStatus status)
    {
        CheckVpsReachCommand.NotifyCanExecuteChanged();
        if (status == ServerStatus.Stopped)
        {
            _vpsReachCheck?.Cancel();
            VpsReach = null;
        }

        // The home router and playit.gg are for a server on this PC; a VPS is reached directly.
        if (RunsOnVps && status == ServerStatus.Online)
        {
            _ = CheckVpsReachAsync();
        }

        if (RunsOnVps && status != ServerStatus.Stopped)
        {
            return;
        }

        if (status == ServerStatus.Starting && OpenRouterPort)
        {
            _ = OpenRouterPortNowAsync();
        }
        else if (status == ServerStatus.Stopped)
        {
            _ = CloseRouterPortAsync();
        }

        if (status == ServerStatus.Starting && UsePlayitTunnel && _tunnels.IsSetUp)
        {
            _ = StartTunnelAsync();
        }
        else if (status == ServerStatus.Stopped)
        {
            StopTunnel();
        }
    }

    partial void OnUsePlayitTunnelChanged(bool value)
    {
        if (value == _server.Metadata.UsePlayitTunnel)
        {
            return;
        }

        if (!SaveMetadata(_server.Metadata with { UsePlayitTunnel = value }))
        {
            return;
        }

        if (!value)
        {
            _tunnelSetup?.Cancel();
            StopTunnel();
        }
        else if (!_tunnels.IsSetUp)
        {
            _ = SetUpTunnelAsync();
        }
        else if (_server.IsRunning)
        {
            _ = StartTunnelAsync();
        }
    }

    /// <summary>The first use: playit.gg asks the user to approve this PC once, in the browser.</summary>
    private async Task SetUpTunnelAsync()
    {
        _tunnelSetup?.Cancel();
        using var setup = _tunnelSetup = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        TunnelProblem = null;
        TunnelNote = Text.Get("Connect_TunnelApproveInBrowser");
        try
        {
            await _tunnels.SetUpAsync(url => ClaimUrl = url, new Progress<PlayitClaimStatus>(OnClaimStatus), setup.Token);
            IsTunnelSetUp = true;
            TunnelNote = IdleTunnelNote();
            if (UsePlayitTunnel && _server.IsRunning)
            {
                await StartTunnelAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Turned off, or nobody approved it in 30 minutes.
            UsePlayitTunnel = false;
            TunnelNote = null;
        }
        catch (Exception e) when (e is PlayitException or HttpRequestException)
        {
            UsePlayitTunnel = false;
            ShowTunnelProblem(e);
        }
        finally
        {
            ClaimUrl = null;
            if (_tunnelSetup == setup)
            {
                _tunnelSetup = null;
            }
        }
    }

    private void OnClaimStatus(PlayitClaimStatus status)
    {
        if (status == PlayitClaimStatus.WaitingForApproval && ClaimUrl is not null)
        {
            TunnelNote = Text.Get("Connect_TunnelPressApprove");
        }
    }

    private async Task StartTunnelAsync()
    {
        TunnelProblem = null;
        TunnelNote = null;
        IsTunnelBusy = true;
        PlayitTunnel tunnel;
        try
        {
            tunnel = await _tunnels.StartAsync(_server.Id, _server.Name, _server.Metadata.PlayitTunnelId, LoadPort(), null, CancellationToken.None);
        }
        catch (Exception e) when (e is PlayitException or HttpRequestException or IOException or InvalidDataException
            or UnauthorizedAccessException or Core.Downloads.DownloadVerificationException or System.ComponentModel.Win32Exception)
        {
            IsTunnelSetUp = _tunnels.IsSetUp;
            ShowTunnelProblem(e);
            return;
        }
        finally
        {
            IsTunnelBusy = false;
        }

        if (tunnel.Id != _server.Metadata.PlayitTunnelId)
        {
            _server.UpdateMetadata(_server.Metadata with { PlayitTunnelId = tunnel.Id });
        }

        // Turned off, or stopped, while playit was answering.
        if (!UsePlayitTunnel || !_server.IsRunning)
        {
            StopTunnel();
            return;
        }

        if (tunnel.OfflineReasons.Contains("AgentOverLimit") || tunnel.OfflineReasons.Contains("TunnelDisabled"))
        {
            TunnelProblem = Text.Get("Connect_Tunnel_Limit");
        }

        _tunnelAddress = tunnel.Address;
        TunnelNote = Text.Get(tunnel.Address is null ? "Connect_TunnelNoAddressYet" : "Connect_TunnelReady");
        LoadAddresses();
    }

    private void StopTunnel()
    {
        _tunnels.Stop(_server.Id);
        TunnelProblem = null;
        TunnelNote = IdleTunnelNote();
        if (_tunnelAddress is not null)
        {
            _tunnelAddress = null;
            LoadAddresses();
        }
    }

    private string? IdleTunnelNote() => UsePlayitTunnel ? Text.Get("Connect_TunnelWhenStarted") : null;

    private void ShowTunnelProblem(Exception e)
    {
        TunnelNote = null;
        TunnelProblem = e switch
        {
            PlayitException { Code: "NotSetUp" } => Text.Get("Connect_Tunnel_NotSetUp"),
            PlayitException { Code: "UserRejected" } => Text.Get("Connect_Tunnel_Rejected"),
            PlayitException { Code: "RequiresPlayitPremium" or "RequiresVerifiedAccount" or "AgentOverLimit" } => Text.Get("Connect_Tunnel_Limit"),
            PlayitException { Code: "TooManyRequests" } => Text.Get("Connect_Tunnel_Busy"),
            PlayitException p => string.Format(Text.Get("Connect_Tunnel_Refused"), p.Code),
            HttpRequestException => Text.Get("Connect_Tunnel_Offline"),
            _ => string.Format(Text.Get("Connect_Tunnel_AgentFailed"), e.Message),
        };
    }

    [RelayCommand]
    private void CancelTunnelSetup() => UsePlayitTunnel = false;

    [RelayCommand]
    private void OpenClaimPage()
    {
        if (ClaimUrl is { } url)
        {
            TunnelService.OpenInBrowser(url);
        }
    }

    [RelayCommand]
    private static void OpenPlayitTunnels() => TunnelService.OpenInBrowser(PlayitTunnelsPage);

    /// <summary>Deletes the key; the tunnels and their addresses stay on playit.gg for when WaNut is approved again.</summary>
    [RelayCommand]
    private void ForgetPlayit()
    {
        _tunnels.Forget();
        IsTunnelSetUp = false;
        UsePlayitTunnel = false;
        StopTunnel();
    }

    private async Task OpenRouterPortNowAsync()
    {
        var port = LoadPort();
        RouterNote = null;
        RouterProblem = null;
        IsAskingRouter = true;
        PortForwardResult result;
        try
        {
            result = await _portForwards.OpenAsync(_server.Id, port);
        }
        finally
        {
            IsAskingRouter = false;
        }

        // Turned off, or stopped, while the router was answering.
        if (!OpenRouterPort || !_server.IsRunning)
        {
            await CloseRouterPortAsync();
            return;
        }

        if (result.Outcome == PortForwardOutcome.Opened)
        {
            _routerAddress = result.PublicAddress;
            _routerPort = port;
            RouterNote = string.Format(Text.Get(_routerAddress is null ? "Connect_RouterOpenedNoAddress" : "Connect_RouterOpened"), port);
            LoadAddresses();
        }
        else
        {
            RouterProblem = string.Format(Text.Get($"Connect_Router_{result.Outcome}"), port);
        }
    }

    private async Task CloseRouterPortAsync()
    {
        RouterProblem = null;
        RouterNote = OpenRouterPort ? Text.Get("Connect_RouterWhenStarted") : null;
        if (_routerAddress is not null)
        {
            _routerAddress = null;
            LoadAddresses();
        }

        await _portForwards.CloseAsync(_server.Id);
    }

    /// <summary>The start of a server asked about the firewall; show the outcome here too.</summary>
    internal void OnFirewallAsked(FirewallChange change)
    {
        if (_firewall.FindJavaExe(_server.Metadata.JavaMajor) is { } javaExe)
        {
            ShowFirewallChange(change, javaExe);
        }

        _ = CheckFirewallAsync(keepMessage: true);
    }

    private void ShowFirewallChange(FirewallChange change, string javaExe) => FirewallMessage = change switch
    {
        FirewallChange.Done => null,
        FirewallChange.Declined => Text.Get("Connect_FirewallDeclined"),
        _ => string.Format(Text.Get("Connect_FirewallFailed"), javaExe),
    };

    private int LoadPort()
    {
        try
        {
            return ServerSettingsStore.Load(_server.InstanceDir).Port;
        }
        catch (IOException)
        {
            // Show the default port rather than no addresses at all.
            return ServerSettings.DefaultPort;
        }
    }

    private string? VpsEndpoint() =>
        RunsOnVps && App.VpsList.FirstOrDefault(v => v.Id == _server.Metadata.VpsId) is { } vps ? vps.Endpoint(LoadPort()) : null;

    private bool CanCheckVpsReach() => RunsOnVps && _server.Status == ServerStatus.Online && !IsCheckingVpsReach;

    /// <summary>
    /// Once the server is up on the VPS: one connection from this PC to its address, the way a friend joins, so a
    /// blocked port shows here instead of as "Connection timed out" in a friend's game.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCheckVpsReach))]
    private async Task CheckVpsReachAsync()
    {
        if (App.VpsList.FirstOrDefault(v => v.Id == _server.Metadata.VpsId) is not { } vps)
        {
            return;
        }

        _vpsReachCheck?.Cancel();
        using var check = _vpsReachCheck = new CancellationTokenSource();
        IsCheckingVpsReach = true;
        try
        {
            VpsReach = await VpsReachability.CheckAsync(vps.Host, LoadPort(), cancellationToken: check.Token);
        }
        catch (OperationCanceledException)
        {
            // The server stopped meanwhile.
        }
        finally
        {
            if (_vpsReachCheck == check)
            {
                _vpsReachCheck = null;
                IsCheckingVpsReach = false;
            }
        }
    }

    /// <summary>The Overview tab or the header shows the address: look again, without the Connect tab's firewall check.</summary>
    internal void RefreshShareAddress()
    {
        CopiedText = null;
        ErrorText = null;
        LoadAddresses();
    }

    private void OnAddressesChanged()
    {
        OnPropertyChanged(nameof(HasAddresses));
        OnPropertyChanged(nameof(BestAddress));
    }

    private void LoadAddresses()
    {
        var port = LoadPort();
        Addresses.Clear();
        if (RunsOnVps)
        {
            if (App.VpsList.FirstOrDefault(v => v.Id == _server.Metadata.VpsId) is { } vps)
            {
                Addresses.Add(new ConnectAddressViewModel(AdapterKind.Vps, vps.Endpoint(port)));
            }

            OnAddressesChanged();
            return;
        }

        try
        {
            foreach (var address in LocalAddresses.Get())
            {
                Addresses.Add(new ConnectAddressViewModel(address, port));
            }
        }
        catch (NetworkInformationException e)
        {
            ErrorText = string.Format(Text.Get("Connect_ListFailed"), e.Message);
        }

        if (_routerAddress is { } internet)
        {
            Addresses.Add(new ConnectAddressViewModel(new LocalAddress(string.Empty, AdapterKind.Internet, internet), _routerPort));
        }

        if (_tunnelAddress is { } tunnel)
        {
            Addresses.Add(new ConnectAddressViewModel(AdapterKind.Playit, tunnel));
        }

        OnAddressesChanged();
    }

    private async Task CheckFirewallAsync(bool keepMessage = false)
    {
        // Several checks can overlap (tab shown, Refresh, a start); only the newest one updates the screen.
        var check = ++_firewallCheck;
        if (!keepMessage)
        {
            FirewallMessage = null;
        }

        if (_firewall.FindJavaExe(_server.Metadata.JavaMajor) is not { } javaExe)
        {
            FirewallState = null;
            FirewallMessage = Text.Get("Connect_FirewallNoJava");
            return;
        }

        IsCheckingFirewall = true;
        try
        {
            var state = await _firewall.GetStateAsync(javaExe);
            if (check == _firewallCheck)
            {
                FirewallState = state;
            }
        }
        finally
        {
            if (check == _firewallCheck)
            {
                IsCheckingFirewall = false;
            }
        }
    }
}
