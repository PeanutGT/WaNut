using WaNut.App.Resources;
using WaNut.Core.Remote.Manage;

namespace WaNut.App.ViewModels;

/// <summary>One Discord bridge service on a VPS, named after its server when that server is in this WaNut.</summary>
public sealed class VpsBridgeRowViewModel(VpsBridgeUnit unit, string? serverName)
{
    public VpsBridgeUnit Unit => unit;

    public string Title => serverName ?? unit.Name;

    public string StateText => Text.Get(unit.IsActive ? "VpsHost_BridgeActive" : "VpsHost_BridgeInactive");

    public bool IsActive => unit.IsActive;

    public override string ToString() => $"{Title}, {StateText}";
}
