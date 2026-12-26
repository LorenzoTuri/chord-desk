using ChordDesk.App.Features.Settings;
using ChordDesk.App.Native.Library;
using ChordDesk.Core.Library;
using ChordDesk.Core.Setlists;

namespace ChordDesk.App.Native.Setlists;

/// <summary>
/// Native setlist editor (a workspace task): name, ordered entries (repeats
/// kept — every entry carries its own id), up/down reordering, remove,
/// inline add via a side panel with the shared song browser in "Add" mode
/// (no nested navigation), Save through the session, and Delete behind an
/// explicit confirm (files move to Trash). The draft only becomes real on
/// Save.
/// </summary>
internal sealed class SetlistEditorView : WorkspaceTaskView
{
    private readonly NativeWorkspaceFeatures _f;
    private readonly Guid _id;            // existing setlist id, or a fresh one for a new setlist
    private bool _isNew;
    private Setlist? _saved;             // last-saved setlist — carries the disk revision
    private readonly Entry _name = new() { Placeholder = "Setlist name" };
    private readonly List<SetlistEntry> _entries = new();
    private readonly VerticalStackLayout _rows = new() { Spacing = 0 };
    private readonly Label _status = new() { IsVisible = false, FontSize = 12, Padding = new Thickness(10, 0, 10, 4) };
    private EditorActionMenu _menu = null!; // built in the ctor before use
    private readonly LibraryBrowserView _picker = new(rowAction: "Add");
    private readonly ColumnDefinition _pickerColumn = new(new GridLength(0));
    private readonly Border _pickerPanel;
    private readonly ScrollView _scroll;
    private bool _pickerOpen;
    private bool _busy;
    private bool _dirty;

    /// <summary>The setlist id this editor owns — the workspace dedups by it.</summary>
    public Guid SetlistId => _id;

    public SetlistEditorView(NativeWorkspaceFeatures features, Setlist? existing, WorkspaceTaskHost? host = null)
        : base(host)
    {
        _f = features;
        _isNew = existing is null;
        _saved = existing;
        _id = existing?.Id ?? Guid.NewGuid();
        _entries.AddRange(existing?.Entries ?? Array.Empty<SetlistEntry>());
        Title = _isNew ? "New setlist" : "Edit setlist";
        _name.Text = existing?.Name ?? string.Empty;
        _name.TextChanged += (_, _) => _dirty = true;

        // every pick appends to the in-memory draft — repeats allowed;
        // nothing touches the library until Save
        _picker.SongOpened += songId =>
        {
            _dirty = true;
            _entries.Add(new SetlistEntry(Guid.NewGuid(), songId));
            RebuildRows();
            Show("Added — not saved until you press Save.");
        };

        _menu = new EditorActionMenu(() => DialogOwner, "Setlist actions", SetlistMenuItems);
        var save = NativeActionButtons.Save();
        save.Clicked += async (_, _) => await SaveAsync();
        var close = new Button { Text = "Close", IsVisible = !IsTabbed };
        close.Clicked += async (_, _) => await CloseTaskAsync();

#if ANDROID
        // discoverable inline Add above the entries — the footer menu keeps
        // the same action for every platform
        var addSongs = new Button { Text = "Add songs…", MinimumHeightRequest = 48, HorizontalOptions = LayoutOptions.Start };
        addSongs.Clicked += (_, _) => SetPickerOpen(true);
#endif
        _scroll = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 8,
                Padding = 12,
                Children =
                {
                    _name,
                    new Label { Text = "Entries (in play order)", FontSize = 12, FontAttributes = FontAttributes.Bold, Opacity = 0.7 },
#if ANDROID
                    addSongs,
#endif
                    _rows,
                },
            },
        };

        // inline picker — a full-height side panel inside this page
        var doneAdding = new Button { Text = "Done adding", FontSize = 13 };
        doneAdding.Clicked += (_, _) => SetPickerOpen(false);
        _pickerPanel = new Border
        {
            StrokeThickness = 1,
            Padding = new Thickness(8, 4),
            Margin = new Thickness(8, 4, 4, 4),
            IsVisible = false,
            Content = new Grid
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Star),
                },
                Children =
                {
                    new VerticalStackLayout
                    {
                        Spacing = 2,
                        Children =
                        {
                            new HorizontalStackLayout
                            {
                                Spacing = 6,
                                Children =
                                {
                                    new Label { Text = "Add songs", FontAttributes = FontAttributes.Bold, VerticalTextAlignment = TextAlignment.Center, HorizontalOptions = LayoutOptions.Fill },
                                    doneAdding,
                                },
                            },
                            new Label { Text = "Each Add appends immediately — repeats are allowed.", FontSize = 11, Opacity = 0.65 },
                        },
                    },
                    _picker,
                },
            },
        };
        _pickerPanel.SetAppTheme<Brush>(Border.StrokeProperty,
            new SolidColorBrush(Color.FromArgb(AppPalette.DividerLight)),
            new SolidColorBrush(Color.FromArgb(AppPalette.DividerDark)));
        Grid.SetRow(_picker, 1);

        // sticky footer — Save primary, everything else in the menu,
        // Close is mobile-only (task tabs close via the tab strip); save
        // feedback sits right above it so it's never scrolled out of view
        var buttons = new Grid
        {
            Padding = new Thickness(10, 6),
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        buttons.Add(save, 0, 0);
        buttons.Add(_menu.Button, 1, 0);
        buttons.Add(close, 3, 0);
#if ANDROID
        save.MinimumHeightRequest = _menu.Button.MinimumHeightRequest
            = close.MinimumHeightRequest = 48;
#endif
        var footer = new Border
        {
            Content = new VerticalStackLayout { Children = { _status, buttons } },
        };
        var outer = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) },
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), _pickerColumn },
        };
        outer.Add(_scroll, 0, 0);
        outer.Add(_pickerPanel, 1, 0);
        outer.Add(footer, 0, 1);
        Grid.SetColumnSpan(footer, 2);
        Content = outer;
        // on a narrow page the picker can't afford a 320px side column —
        // it takes over the content cell instead; re-evaluated on resize
        SizeChanged += (_, _) => ApplyPickerLayout();
        RebuildRows();
    }

    private void SetPickerOpen(bool open)
    {
        _pickerOpen = open;
        ApplyPickerLayout();
        _menu.Sync(); // the flyout label flips Add songs… ↔ Hide song picker
        if (open)
            _picker.SetSongs(_f.Session.Snapshot.Songs);
    }

    private void ApplyPickerLayout()
    {
        var narrow = Width is > 0 and < 680;
        if (!_pickerOpen)
        {
            _pickerColumn.Width = new GridLength(0);
            _pickerPanel.IsVisible = false;
            _scroll.IsVisible = true;
            return;
        }
        if (narrow)
        {
            // same cell as the entries — the list comes back with Done/Back
            Grid.SetColumn(_pickerPanel, 0);
            _pickerColumn.Width = new GridLength(0);
            _pickerPanel.IsVisible = true;
            _scroll.IsVisible = false;
        }
        else
        {
            Grid.SetColumn(_pickerPanel, 1);
            _pickerColumn.Width = new GridLength(320);
            _pickerPanel.IsVisible = true;
            _scroll.IsVisible = true;
        }
    }

    private void RebuildRows()
    {
        _rows.Children.Clear();
        if (_entries.Count == 0)
            _rows.Children.Add(new Label { Text = "No songs yet — More actions → Add songs…", Opacity = 0.6, Margin = new Thickness(10, 4) });

        var byId = _f.Session.Snapshot.Songs.ToDictionary(s => s.Id);
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            var title = byId.TryGetValue(entry.SongId, out var song) ? song.Title : "Missing song";
            var index = i;
            var up = new Button { Text = "↑", WidthRequest = 40, IsEnabled = index > 0 };
            var down = new Button { Text = "↓", WidthRequest = 40, IsEnabled = index < _entries.Count - 1 };
            var remove = new Button { Text = "✕", WidthRequest = 40 };
            up.Clicked += (_, _) => Move(index, -1);
            down.Clicked += (_, _) => Move(index, +1);
            remove.Clicked += (_, _) => { _dirty = true; _entries.RemoveAt(index); RebuildRows(); };
            var row = new NativeListRow(new HorizontalStackLayout
            {
                Spacing = 4,
                VerticalOptions = LayoutOptions.Center,
                Children = { up, down, remove },
            })
            {
                Title = $"{index + 1}. {title}",
                Subtitle = song?.Artist ?? string.Empty,
                Opacity = byId.ContainsKey(entry.SongId) ? 1 : 0.55,
            };
            _rows.Children.Add(row);
        }
    }

    private void Move(int index, int delta)
    {
        var to = index + delta;
        if (to < 0 || to >= _entries.Count) return;
        _dirty = true;
        (_entries[index], _entries[to]) = (_entries[to], _entries[index]);
        RebuildRows();
    }

    private void Show(string message)
    {
        _status.Text = message;
        _status.IsVisible = true;
    }

    /// <summary>Footer menu: the picker toggle plus Delete for setlists
    /// that exist on disk — drafts only become real on Save.</summary>
    private IReadOnlyList<EditorActionMenu.Item> SetlistMenuItems()
    {
        var items = new List<EditorActionMenu.Item>
        {
            new(_pickerOpen ? "Hide song picker" : "Add songs…",
                () => { SetPickerOpen(!_pickerOpen); return Task.CompletedTask; }),
        };
        if (!_isNew)
            items.Add(new("Delete", DeleteAsync, Destructive: true, Icon: "action_delete.png"));
        return items;
    }

    private async Task SaveAsync()
    {
        if (_busy) return;
        var name = _name.Text?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            Show("Name the setlist first.");
            return;
        }
        _busy = true;
        try
        {
            var draft = new Setlist(_id, name, _entries.ToList()) { Revision = _saved?.Revision };
            _saved = await _f.Session.SaveSetlistAsync(draft);
            // edits that arrived during the write stay dirty — only a draft
            // identical to what just landed on disk counts as clean
            _dirty = !string.Equals(_name.Text?.Trim(), draft.Name, StringComparison.Ordinal)
                || !_entries.SequenceEqual(draft.Entries);
            if (_isNew)
            {
                // real on disk now — Delete enters the menu and the tab
                // retitles alongside every other saved setlist editor
                _isNew = false;
                Title = "Edit setlist";
                _menu.Sync();
            }
            Show(_dirty ? "Saved; newer edits are not saved yet." : "Saved.");
        }
        catch (LibraryConflictException ex)
        {
            // never imply a reopen keeps the edits — the draft is untouched
            Show($"Save conflict: {ex.Message} Your draft has not been discarded.");
        }
        catch (Exception ex)
        {
            Show($"Save failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task DeleteAsync()
    {
        if (_busy || !await DialogOwner.DisplayAlertAsync("Delete setlist?",
            $"Delete “{_name.Text?.Trim()}”? The file moves to Trash.", "Delete", "Cancel"))
            return;
        if (_saved is not { } expected)
        {
            Show("Save the setlist before deleting it.");
            return;
        }
        _busy = true;
        try
        {
            await _f.Session.DeleteSetlistAsync(expected);
            // cleared before completing so the close guard can't re-ask
            _dirty = false;
            _busy = false;
            await CompleteTaskAsync();
        }
        catch (LibraryConflictException ex)
        {
            Show($"Delete conflict: {ex.Message} Your draft has not been discarded.");
            _busy = false;
        }
        catch (Exception ex)
        {
            Show($"Delete failed: {ex.Message}");
            _busy = false;
        }
    }

    /// <summary>Close guard: never while a save/delete is running; dirty
    /// drafts ask first.</summary>
    public override async Task<bool> CanCloseAsync()
    {
        if (_busy)
            return false;
        if (_dirty && !await DialogOwner.DisplayAlertAsync(
                "Close setlist editor?", "Unsaved changes are lost.", "Close", "Keep editing"))
            return false;
        return true;
    }

    /// <summary>Back closes the inline picker before the task itself.</summary>
    public override bool OnBackRequested()
    {
        if (_pickerOpen)
        {
            SetPickerOpen(false);
            return true;
        }
        return base.OnBackRequested();
    }
}
