using WaNut.Core.Workspace;

namespace WaNut.App.ViewModels;

/// <summary>One bar of the VPS page's ~/wanut usage chart.</summary>
public sealed class VpsFolderRowViewModel(string name, long bytes, double fraction)
{
    public string Name => name;

    public double Fraction => fraction;

    public string SizeText => ByteSize.Format(bytes);

    public string AccessibleName => $"{name}, {SizeText}, {fraction:P0}";

    public override string ToString() => AccessibleName;
}
