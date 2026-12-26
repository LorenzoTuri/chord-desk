namespace ChordDesk.Core.Sync;

/// <summary>
/// One rendered tree row: the destination, its visual depth (already
/// capped), and whether children exist under it.
/// </summary>
public sealed record SyncFolderTreeRow(SyncDestination Destination, int Depth, bool Expandable);

/// <summary>
/// Pure hierarchy layout for destination trees: sorts siblings by name then
/// id, treats orphans and members of a parent cycle as roots, and walks
/// iteratively — malformed provider data can never recurse or hide a folder.
/// UI supplies expansion state; everything else is deterministic from the
/// folder list.
/// </summary>
public static class SyncFolderTree
{
    /// <summary>Visible rows in pre-order. Children of a folder appear only
    /// when <paramref name="isExpanded"/> says so; <paramref name="maxDepth"/>
    /// caps the reported depth, not the traversal.</summary>
    public static IReadOnlyList<SyncFolderTreeRow> Layout(
        IReadOnlyList<SyncDestination> folders, Func<string, bool> isExpanded, int maxDepth = 5)
    {
        var byId = new Dictionary<string, SyncDestination>(StringComparer.Ordinal);
        foreach (var folder in folders)
            byId.TryAdd(folder.Id, folder);

        var children = new Dictionary<string, List<SyncDestination>>(StringComparer.Ordinal);
        var roots = new List<SyncDestination>();
        foreach (var folder in folders)
        {
            var parent = ParentOf(folder, byId);
            if (parent is null || HasCycle(folder, byId))
            {
                roots.Add(folder);
            }
            else
            {
                if (!children.TryGetValue(parent.Id, out var siblings))
                    children[parent.Id] = siblings = new List<SyncDestination>();
                siblings.Add(folder);
            }
        }

        roots.Sort(Compare);
        foreach (var siblings in children.Values)
            siblings.Sort(Compare);

        var rows = new List<SyncFolderTreeRow>();
        var stack = new Stack<(SyncDestination Folder, int Depth)>();
        for (var i = roots.Count - 1; i >= 0; i--)
            stack.Push((roots[i], 0));
        while (stack.Count > 0)
        {
            var (folder, depth) = stack.Pop();
            var kids = children.GetValueOrDefault(folder.Id);
            var expandable = kids is { Count: > 0 };
            rows.Add(new SyncFolderTreeRow(folder, Math.Min(depth, maxDepth), expandable));
            if (expandable && isExpanded(folder.Id))
                for (var i = kids!.Count - 1; i >= 0; i--)
                    stack.Push((kids[i], depth + 1));
        }
        return rows;
    }

    /// <summary>The ancestor ids of <paramref name="id"/> from the nearest
    /// parent upward — used to reveal the chain to a selection. Stops at a
    /// missing parent or a cycle.</summary>
    public static IReadOnlyList<string> Ancestors(IReadOnlyList<SyncDestination> folders, string id)
    {
        var byId = new Dictionary<string, SyncDestination>(StringComparer.Ordinal);
        foreach (var folder in folders)
            byId.TryAdd(folder.Id, folder);

        var chain = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };
        for (var parent = byId.TryGetValue(id, out var start) ? start.ParentId : null;
             parent is not null && seen.Add(parent) && byId.TryGetValue(parent, out var next);
             parent = next.ParentId)
        {
            chain.Add(parent);
        }
        return chain;
    }

    private static SyncDestination? ParentOf(
        SyncDestination folder, Dictionary<string, SyncDestination> byId) =>
        folder.ParentId is { } pid && byId.TryGetValue(pid, out var parent)
            ? parent
            : null;

    /// <summary>Walking the folder's ancestor chain reaches the folder
    /// itself — the whole component renders as roots instead of vanishing.</summary>
    private static bool HasCycle(SyncDestination folder, Dictionary<string, SyncDestination> byId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var cursor = ParentOf(folder, byId);
             cursor is not null && seen.Add(cursor.Id);
             cursor = ParentOf(cursor, byId))
        {
            if (cursor.Id == folder.Id)
                return true;
        }
        return false;
    }

    private static int Compare(SyncDestination a, SyncDestination b)
    {
        var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        return byName != 0 ? byName : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
    }
}
