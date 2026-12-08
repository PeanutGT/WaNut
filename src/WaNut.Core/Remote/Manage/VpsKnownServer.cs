namespace WaNut.Core.Remote.Manage;

/// <summary>A server in this WaNut that runs on the VPS being cleaned, and whether WaNut is busy with it right now.</summary>
public sealed record VpsKnownServer(string Id, int JavaMajor, bool IsBusy);
