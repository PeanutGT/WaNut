namespace WaNut.Core.Packs;

/// <summary>
/// The resource pack list as the user edits it before saving: adding, removing and reordering only change this
/// in-memory copy, and <see cref="PackLibrary.ApplyResourcePackDraftAsync"/> writes it once.
/// </summary>
public sealed class ResourcePackDraft
{
    private List<ResourcePackDraftItem> _items = [];
    private List<ResourcePackDraftItem> _baseline = [];

    /// <summary>The list as edited, highest priority first.</summary>
    public IReadOnlyList<ResourcePackDraftItem> Items => _items;

    /// <summary>The list as saved on the server.</summary>
    public IReadOnlyList<ResourcePackDraftItem> Baseline => _baseline;

    public bool IsDirty => !_items.Select(i => i.Key).SequenceEqual(_baseline.Select(i => i.Key), StringComparer.Ordinal);

    /// <summary>Takes the saved list. An unsaved edit stays; without one the draft follows the saved list.</summary>
    public void Load(IEnumerable<ResourcePackEntry> saved)
    {
        var dirty = IsDirty;
        _baseline = [.. saved.Select(ResourcePackDraftItem.FromEntry)];
        if (!dirty)
        {
            _items = [.. _baseline];
        }
    }

    /// <summary>Drops every unsaved edit.</summary>
    public void Discard() => _items = [.. _baseline];

    /// <summary>Forgets the draft and the saved list, so the next <see cref="Load"/> starts from the server.</summary>
    public void Clear()
    {
        _items = [];
        _baseline = [];
    }

    /// <summary>Adds at the bottom (lowest priority). False when the list already has that pack.</summary>
    public bool Add(ResourcePackDraftItem item)
    {
        if (_items.Any(i => i.ProjectId == item.ProjectId || i.Key == item.Key))
        {
            return false;
        }

        _items.Add(item);
        return true;
    }

    public bool Remove(string key) => _items.RemoveAll(i => i.Key == key) > 0;

    /// <summary>Takes out every pack in the list; the draft stays editable until it is saved or discarded.</summary>
    public bool RemoveAll()
    {
        var any = _items.Count > 0;
        _items = [];
        return any;
    }

    /// <summary>Takes out the listed packs whose zip is gone.</summary>
    public int RemoveMissing(IReadOnlyCollection<string> fileNames) =>
        _items.RemoveAll(i => i.Existing is not null && fileNames.Contains(i.Existing.FileName));

    /// <summary>Moves a pack up (negative) or down; index 0 has the top priority.</summary>
    public bool Move(string key, int step)
    {
        var from = _items.FindIndex(i => i.Key == key);
        var to = from + step;
        if (from < 0 || to < 0 || to >= _items.Count || step == 0)
        {
            return false;
        }

        var item = _items[from];
        _items.RemoveAt(from);
        _items.Insert(to, item);
        return true;
    }
}
