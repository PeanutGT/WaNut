namespace WaNut.App.Services;

/// <summary>What <see cref="ServerController.SendResourcePackLiveAsync"/> did.</summary>
public enum LivePackOutcome
{
    /// <summary>Not a Paper server running here with WaNut's pack plugin: the change counts from the next start.</summary>
    NotLive,

    /// <summary>Everyone online got the new pack; players who join later get it too.</summary>
    Sent,

    /// <summary>The pack was taken away (1.20.3 and newer; older games keep it until they rejoin).</summary>
    Cleared,

    /// <summary>The user's own link does not hold the new merged zip yet, so nothing was sent.</summary>
    NeedsUpload,

    /// <summary>The pack could not be shared or the command did not reach the server; the console or error line says why.</summary>
    Failed,
}
