using ChordDesk.Core.Sync;

namespace ChordDesk.Tests;

/// <summary>
/// Tree layout over raw destination lists — no UI involved: ordering,
/// orphan/cycle handling, expansion filtering, and depth capping.
/// </summary>
public class SyncFolderTreeTests
{
    private static SyncDestination Folder(string id, string name, string? parent = null) =>
        new(id, name, parent);

    [Fact]
    public void Rows_sort_siblings_by_name_then_id_and_nest_children()
    {
        var folders = new[]
        {
            Folder("b1", "Beta", "a1"),
            Folder("z1", "Zulu"),
            Folder("b2", "Beta", "a1"),  // same name — id breaks the tie
            Folder("a1", "Alpha"),
            Folder("c1", "gamma", "b1"),
        };

        var rows = SyncFolderTree.Layout(folders, _ => true);

        Assert.Equal(new[] { "a1", "b1", "c1", "b2", "z1" }, rows.Select(r => r.Destination.Id));
        Assert.Equal(new[] { 0, 1, 2, 1, 0 }, rows.Select(r => r.Depth));
        Assert.Equal(new[] { true, true, false, false, false }, rows.Select(r => r.Expandable));
    }

    [Fact]
    public void Orphans_and_cyclic_components_render_as_roots()
    {
        var folders = new[]
        {
            Folder("a", "A"),
            Folder("orphan", "Orphan", "gone"),  // parent not in the list
            Folder("x", "X", "y"),               // x -> y -> x
            Folder("y", "Y", "x"),
            Folder("self", "Self", "self"),      // self-parent
        };

        var rows = SyncFolderTree.Layout(folders, _ => true);

        Assert.Equal(5, rows.Count); // nothing vanishes into a cycle
        Assert.All(rows, r => Assert.Equal(0, r.Depth));
        Assert.All(rows, r => Assert.False(r.Expandable));
        Assert.Contains("orphan", rows.Select(r => r.Destination.Id));
        Assert.Contains("x", rows.Select(r => r.Destination.Id));
        Assert.Contains("y", rows.Select(r => r.Destination.Id));
        Assert.Contains("self", rows.Select(r => r.Destination.Id));
    }

    [Fact]
    public void Collapsed_branches_hide_their_children()
    {
        var folders = new[]
        {
            Folder("a", "A"),
            Folder("b", "B", "a"),
            Folder("c", "C", "b"),
        };

        var collapsed = SyncFolderTree.Layout(folders, _ => false);
        Assert.Equal(new[] { "a" }, collapsed.Select(r => r.Destination.Id));
        Assert.True(collapsed[0].Expandable);

        var open = SyncFolderTree.Layout(folders, id => id == "a");
        Assert.Equal(new[] { "a", "b" }, open.Select(r => r.Destination.Id));
        Assert.True(open[1].Expandable); // c still hidden under b
    }

    [Fact]
    public void Depth_is_capped_but_traversal_continues()
    {
        var folders = new List<SyncDestination>();
        for (var i = 0; i < 8; i++)
            folders.Add(Folder($"n{i}", $"n{i}", i == 0 ? null : $"n{i - 1}"));

        var rows = SyncFolderTree.Layout(folders, _ => true, maxDepth: 5);

        Assert.Equal(8, rows.Count);
        Assert.Equal(5, rows.Max(r => r.Depth)); // deeper rows stay at the cap
        Assert.Equal(5, rows[^1].Depth);
    }

    [Fact]
    public void Ancestors_walks_up_and_stops_at_a_cycle()
    {
        var folders = new[]
        {
            Folder("a", "A"),
            Folder("b", "B", "a"),
            Folder("c", "C", "b"),
            Folder("x", "X", "y"),
            Folder("y", "Y", "x"),
        };

        Assert.Equal(new[] { "b", "a" }, SyncFolderTree.Ancestors(folders, "c"));
        Assert.Equal(new[] { "y" }, SyncFolderTree.Ancestors(folders, "x")); // cycle terminates before looping
        Assert.Empty(SyncFolderTree.Ancestors(folders, "a"));
    }
}
