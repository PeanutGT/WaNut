using WaNut.Core.Packs;

namespace WaNut.Core.Tests.Packs;

public sealed class ResourcePackDraftTests
{
    private static ResourcePackEntry Entry(string id) => new($"{id}.zip", id, id.ToUpperInvariant(), $"https://cdn.modrinth.com/{id}.zip", "sha");

    private static ResourcePackDraft Loaded(params string[] ids)
    {
        var draft = new ResourcePackDraft();
        draft.Load(ids.Select(Entry));
        return draft;
    }

    [Fact]
    public void Load_NoEdits_ItemsFollowSavedList()
    {
        var draft = Loaded("a", "b");

        Assert.False(draft.IsDirty);
        Assert.Equal(["a.zip", "b.zip"], draft.Items.Select(i => i.Key));
    }

    [Fact]
    public void Move_Down_ChangesOrderAndMarksDirty()
    {
        var draft = Loaded("a", "b", "c");

        Assert.True(draft.Move("a.zip", 1));

        Assert.Equal(["b.zip", "a.zip", "c.zip"], draft.Items.Select(i => i.Key));
        Assert.True(draft.IsDirty);
        Assert.Equal(["a.zip", "b.zip", "c.zip"], draft.Baseline.Select(i => i.Key));
    }

    [Fact]
    public void Move_PastTheEnd_DoesNothing()
    {
        var draft = Loaded("a", "b");

        Assert.False(draft.Move("a.zip", -1));
        Assert.False(draft.Move("b.zip", 1));
        Assert.False(draft.IsDirty);
    }

    [Fact]
    public void Move_BackToTheStart_IsNoLongerDirty()
    {
        var draft = Loaded("a", "b");
        draft.Move("a.zip", 1);

        draft.Move("a.zip", -1);

        Assert.False(draft.IsDirty);
    }

    [Fact]
    public void Add_SameProjectTwice_IsIgnored()
    {
        var draft = Loaded("a");

        Assert.True(draft.Add(ResourcePackDraftItem.FromModrinth("b", "B")));
        Assert.False(draft.Add(ResourcePackDraftItem.FromModrinth("b", "B")));
        Assert.False(draft.Add(ResourcePackDraftItem.FromModrinth("a", "A")));

        Assert.Equal(["a.zip", "modrinth:b"], draft.Items.Select(i => i.Key));
        Assert.True(draft.IsDirty);
    }

    [Fact]
    public void Remove_AddedPack_IsNoLongerDirty()
    {
        var draft = Loaded("a");
        draft.Add(ResourcePackDraftItem.FromModrinth("b", "B"));

        draft.Remove("modrinth:b");

        Assert.False(draft.IsDirty);
    }

    [Fact]
    public void Discard_DropsEveryEdit()
    {
        var draft = Loaded("a", "b");
        draft.Remove("a.zip");
        draft.Add(ResourcePackDraftItem.FromModrinth("c", "C"));

        draft.Discard();

        Assert.False(draft.IsDirty);
        Assert.Equal(["a.zip", "b.zip"], draft.Items.Select(i => i.Key));
    }

    [Fact]
    public void Load_WhileEdited_KeepsTheEditsButTakesTheNewBaseline()
    {
        var draft = Loaded("a", "b");
        draft.Remove("a.zip");

        draft.Load([Entry("a"), Entry("b"), Entry("c")]);

        Assert.True(draft.IsDirty);
        Assert.Equal(["b.zip"], draft.Items.Select(i => i.Key));
        Assert.Equal(3, draft.Baseline.Count);
    }

    [Fact]
    public void RemoveMissing_TakesOutOnlyListedFileNames()
    {
        var draft = Loaded("a", "b", "c");

        Assert.Equal(2, draft.RemoveMissing(["a.zip", "c.zip", "other.zip"]));

        Assert.Equal(["b.zip"], draft.Items.Select(i => i.Key));
    }

    [Fact]
    public void RemoveAll_EmptiesTheDraftOnly()
    {
        var draft = Loaded("a", "b");

        Assert.True(draft.RemoveAll());

        Assert.Empty(draft.Items);
        Assert.Equal(2, draft.Baseline.Count);
        Assert.True(draft.IsDirty);
    }
}
