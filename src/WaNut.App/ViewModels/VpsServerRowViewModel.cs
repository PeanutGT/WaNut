using WaNut.App.Resources;
using WaNut.Core.Remote.Manage;
using WaNut.Core.Workspace;

namespace WaNut.App.ViewModels;

/// <summary>One server folder on a VPS, in the VPS page's server list.</summary>
public sealed class VpsServerRowViewModel(VpsServerEntry entry, bool isRunning)
{
    public VpsServerEntry Entry => entry;

    public string Name => entry.ServerName ?? string.Format(Text.Get("VpsHost_OrphanName"), entry.Id);

    public string SizeText => ByteSize.Format(entry.Bytes);

    public bool IsOrphan => entry.IsOrphan;

    public bool IsRunning => isRunning;

    public string StateText =>
        entry.IsOrphan ? Text.Get("VpsHost_OrphanState") : isRunning ? Text.Get("VpsHost_ServerRunning") : Text.Get("VpsHost_ServerStopped");

    public override string ToString() => $"{Name}, {StateText}, {SizeText}";
}
