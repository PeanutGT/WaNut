namespace WaNut.Core.Remote.Manage;

/// <summary>A Discord bridge systemd service on the VPS and whether it is running.</summary>
public sealed record VpsBridgeUnit(string Name, bool IsActive);
