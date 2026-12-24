namespace WaNut.Bridge.Relay;

/// <summary>
/// Who is in the game, from join and leave lines and the <c>list</c> command. Used to tell a real death line from a
/// server message that happens to start with a name and "was". Until the first <c>list</c> answer it is not known
/// who was already online, and every name is let through. The <c>list</c> answer can be ahead of the log (which is read
/// a moment later) or behind it, so what the log says about a player always wins, and only the log decides whether a
/// join or leave is news.
/// </summary>
public sealed class PlayerRoster
{
    private HashSet<string> _listed = NewSet();

    /// <summary>The <c>list</c> answer before the last one: the last one may already lack a player whose leave line is still unread.</summary>
    private HashSet<string> _listedBefore = NewSet();

    /// <summary>The last thing the log said about each player: true for joined, false for left.</summary>
    private readonly Dictionary<string, bool> _logged = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _known;

    /// <summary>The log says the player joined; false when it already said so (servers write a login line and a join line).</summary>
    public bool Add(string name)
    {
        lock (_gate)
        {
            var isNews = !_logged.TryGetValue(name, out var online) || !online;
            _logged[name] = true;
            return isNews;
        }
    }

    /// <summary>The log says the player left; false when it already said so or the player never got in.</summary>
    public bool Remove(string name)
    {
        lock (_gate)
        {
            // Someone who was in before the bridge started has no join line here; the list tells whether they were.
            var isNews = _logged.TryGetValue(name, out var online)
                ? online
                : !_known || _listed.Contains(name) || _listedBefore.Contains(name);
            _logged[name] = false;
            return isNews;
        }
    }

    /// <summary>The server (re)started or stopped: nobody is online.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _listed = NewSet();
            _listedBefore = NewSet();
            _logged.Clear();
            _known = true;
        }
    }

    /// <summary>The <c>list</c> answer.</summary>
    public void Replace(IEnumerable<string> names)
    {
        lock (_gate)
        {
            _listedBefore = _listed;
            _listed = NewSet();
            _listed.UnionWith(names);
            _known = true;
        }
    }

    /// <summary>The name is known to be in the game now; unlike <see cref="MayBeOnline"/>, false while nobody is known yet.</summary>
    public bool IsOnline(string name)
    {
        lock (_gate)
        {
            return IsIn(name);
        }
    }

    public bool AnyoneOnline
    {
        get
        {
            lock (_gate)
            {
                return _logged.ContainsValue(true) || _listed.Any(IsIn);
            }
        }
    }

    public bool MayBeOnline(string name)
    {
        lock (_gate)
        {
            return !_known || IsIn(name);
        }
    }

    private static HashSet<string> NewSet() => new(StringComparer.OrdinalIgnoreCase);

    private bool IsIn(string name) => _logged.TryGetValue(name, out var online) ? online : _listed.Contains(name);
}
