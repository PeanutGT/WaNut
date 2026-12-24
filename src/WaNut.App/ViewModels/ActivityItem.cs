using System.Globalization;

namespace WaNut.App.ViewModels;

/// <summary>One line of "Recent activity" on the Overview tab.</summary>
public sealed record ActivityItem(string Message, DateTime Time)
{
    public string TimeText => Time.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>What screen readers read for the row.</summary>
    public override string ToString() => $"{TimeText} {Message}";
}
