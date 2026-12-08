using System.Text.RegularExpressions;
using WaNut.Core.Remote.Run;

namespace WaNut.Core.Remote.Manage;

/// <summary>Restarts a Discord bridge systemd service on the VPS from the VPS page.</summary>
public static partial class VpsBridgeControl
{
    /// <summary>Only the bridge services WaNut installs, so the command can never restart anything else.</summary>
    public static bool IsBridgeUnit(string unit) => BridgeUnit().IsMatch(unit);

    /// <exception cref="ArgumentException">Not a WaNut bridge service name.</exception>
    public static string RestartCommand(string unit)
    {
        if (!IsBridgeUnit(unit))
        {
            throw new ArgumentException($"Not a WaNut bridge service: {unit}", nameof(unit));
        }

        return "sudo -n systemctl restart " + RemoteShell.Quote(unit);
    }

    /// <summary>The server id in a bridge service name, such as "abc" in wanut-bridge-abc.service.</summary>
    public static string? ServerIdOf(string unit) =>
        IsBridgeUnit(unit) ? unit["wanut-bridge-".Length..^".service".Length] : null;

    [GeneratedRegex(@"^wanut-bridge-[A-Za-z0-9_.-]{1,100}\.service$")]
    private static partial Regex BridgeUnit();
}
