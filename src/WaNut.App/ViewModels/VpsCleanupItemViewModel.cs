using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using WaNut.App.Resources;
using WaNut.Core.Remote.Manage;
using WaNut.Core.Workspace;

namespace WaNut.App.ViewModels;

/// <summary>One checkable line of the VPS page's clean-up list.</summary>
public sealed partial class VpsCleanupItemViewModel(VpsCleanupItem item, string? serverName, Action changed) : ObservableObject
{
    public VpsCleanupItem Item => item;

    [ObservableProperty]
    private bool _isChecked = item.CheckedByDefault;

    /// <summary>The server's name where the item belongs to one in this WaNut (an upload or pack folder), else the folder name.</summary>
    public string Title => serverName is { } name && item.Kind is VpsCleanupKind.StaleUpload or VpsCleanupKind.PackHost
        ? string.Format(CultureInfo.CurrentCulture, Text.Get("VpsHost_ItemOfServer"), name)
        : item.Name;

    public string DetailText => $"{Text.Get($"VpsHost_Kind_{item.Kind}")} · {ByteSize.Format(item.Bytes)}";

    public string AccessibleName => $"{Title}, {DetailText}";

    partial void OnIsCheckedChanged(bool value) => changed();

    public override string ToString() => AccessibleName;
}
