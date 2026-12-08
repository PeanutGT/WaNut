using System.Globalization;
using WaNut.App.Resources;
using WaNut.Core.Remote.Manage;
using WaNut.Core.Workspace;

namespace WaNut.App.ViewModels;

/// <summary>One folder waiting in the VPS trash, with when it goes for good.</summary>
public sealed class VpsTrashRowViewModel(VpsTrashEntry entry)
{
    public VpsTrashEntry Entry => entry;

    public string Title => entry.OriginalName;

    public string DetailText => string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_TrashDetail"),
        ByteSize.Format(entry.Bytes), entry.PurgeAtUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));

    public string AccessibleName => $"{Title}, {DetailText}";

    public override string ToString() => AccessibleName;
}
