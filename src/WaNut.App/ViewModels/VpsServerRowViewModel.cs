using WaNut.App.Resources;
using WaNut.Core.Remote.Manage;
using WaNut.Core.Workspace;

namespace WaNut.App.ViewModels;

/// <summary>One server folder on a VPS, in the VPS page's server list. <see cref="Server"/> is null for an unknown folder.</summary>
public sealed class VpsServerRowViewModel(VpsServerEntry entry, ServerViewModel? server)
{
    public VpsServerEntry Entry => entry;

    public ServerViewModel? Server => server;

    public string Name => entry.ServerName ?? string.Format(Text.Get("VpsHost_OrphanName"), entry.Id);

    public string SizeText => ByteSize.Format(entry.Bytes);

    public bool IsOrphan => server is null;

    public bool IsKnown => server is not null;

    public string StateText => server?.StatusText ?? Text.Get("VpsHost_OrphanState");

    public override string ToString() => $"{Name}, {StateText}, {SizeText}";
}
