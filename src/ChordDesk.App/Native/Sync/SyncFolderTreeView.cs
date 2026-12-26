using ChordDesk.Core.Sync;

namespace ChordDesk.App.Native.Sync;

/// <summary>
/// Expandable folder tree for the Sync page: pure rows from
/// <see cref="SyncFolderTree"/> rendered as native Buttons in one
/// VerticalStackLayout — the surrounding ScrollView scrolls it. Orphaned
/// and cyclic folders surface as roots, branches collapse/expand, and a
/// saved selection survives refreshes by folder id.
/// </summary>
internal sealed class SyncFolderTreeView : ContentView
{
    private const int MaxDepth = 5;
    private const int Indent = 18;

    private readonly VerticalStackLayout _rows = new() { Spacing = 2 };
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly bool _showIds;
    private IReadOnlyList<SyncDestination> _folders = Array.Empty<SyncDestination>();
    private string? _selectedId;

    /// <param name="showIds">When false the row label is the name only —
    /// for path-backed trees where the id would be a full path.</param>
    public SyncFolderTreeView(bool showIds = true)
    {
        _showIds = showIds;
        Content = _rows;
    }

    public SyncDestination? Selected { get; private set; }

    public event Action? SelectionChanged;

    /// <summary>New folder list — rebuilds the adjacency once, keeps the
    /// expansion state, and re-selects the same folder id when it survives.</summary>
    public void SetFolders(IReadOnlyList<SyncDestination> folders)
    {
        _folders = folders;
        Select(_selectedId);
    }

    /// <summary>Selects a folder by id (null clears) and reveals its
    /// ancestor chain — programmatic, so it never raises
    /// <see cref="SelectionChanged"/>.</summary>
    public void Select(string? id)
    {
        _selectedId = id;
        Selected = id is null ? null : _folders.FirstOrDefault(f => f.Id == id);
        if (id is not null)
            foreach (var ancestor in SyncFolderTree.Ancestors(_folders, id))
                _expanded.Add(ancestor);
        Render();
    }

    /// <summary>Expands one branch without changing the selection —
    /// programmatic, so it never raises <see cref="SelectionChanged"/>.</summary>
    public void Expand(string id)
    {
        _expanded.Add(id);
        Render();
    }

    private void Render()
    {
        _rows.Children.Clear();
        foreach (var row in SyncFolderTree.Layout(_folders, id => _expanded.Contains(id), MaxDepth))
        {
            var folder = row.Destination;
            var expanded = _expanded.Contains(folder.Id);

            var name = new Button
            {
                Text = _showIds ? $"{folder.Name} ({folder.Id})" : folder.Name,
                FontAttributes = ReferenceEquals(folder, Selected) || folder.Id == Selected?.Id
                    ? FontAttributes.Bold
                    : FontAttributes.None,
                FontSize = 13,
                Padding = new Thickness(6, 4),
                HorizontalOptions = LayoutOptions.Start,
                LineBreakMode = LineBreakMode.MiddleTruncation,
            };
            SemanticProperties.SetDescription(name, $"Select folder {folder.Name}");
            var selectedId = folder.Id;
            name.Clicked += (_, _) =>
            {
                Select(selectedId);
                SelectionChanged?.Invoke();
            };

            var rowGrid = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                },
                Margin = new Thickness(row.Depth * Indent, 0, 0, 0),
            };
            if (row.Expandable)
            {
                var toggle = new Button
                {
                    Text = expanded ? "▾" : "▸",
                    FontSize = 13,
                    Padding = new Thickness(6, 4),
                    WidthRequest = 34,
                };
                SemanticProperties.SetDescription(toggle,
                    expanded ? $"Collapse {folder.Name}" : $"Expand {folder.Name}");
                toggle.Clicked += (_, _) =>
                {
                    if (!_expanded.Add(selectedId))
                        _expanded.Remove(selectedId);
                    Render();
                };
                rowGrid.Add(toggle, 0, 0);
            }
            else
            {
                rowGrid.Add(new BoxView { WidthRequest = 34 }, 0, 0);
            }
            rowGrid.Add(name, 1, 0);
            _rows.Children.Add(rowGrid);
        }
    }
}
