using ChordDesk.App.Native.Library;
using ChordDesk.App.Native.Setlists;
using ChordDesk.Core.Setlists;

namespace ChordDesk.App.Native.Android;

/// <summary>
/// Shell "Setlists" flyout page: the library's setlists plus a "New setlist"
/// modal flow; tapping one pushes its ordered entries
/// (<see cref="NativeSetlistPage"/>).
/// </summary>
internal sealed class NativeSetlistsPage : ContentPage
{
    private readonly NativeWorkspaceFeatures _f;
    private readonly CollectionView _view = new() { SelectionMode = SelectionMode.Single };
    private readonly Label _status = new() { FontSize = 12, Opacity = 0.6, Margin = new Thickness(12, 4) };
    private bool _isVisible;

    public NativeSetlistsPage(NativeWorkspaceFeatures features)
    {
        _f = features;
        Title = "Setlists";
        SafeAreaEdges = SafeAreaEdges.Container;

        _view.ItemTemplate = new DataTemplate(() =>
        {
            // icon buttons handle their own tap — edit/delete never opens
            var edit = NativeActionButtons.IconOnly(NativeActionButtons.Edit(), "Edit setlist");
            var delete = NativeActionButtons.IconOnly(NativeActionButtons.Delete(), "Delete setlist");
            edit.Clicked += async (s, _) =>
            {
                if (((Button)s!).BindingContext is Setlist setlist)
                    await Navigation.PushModalAsync(new SetlistEditorView(_f, setlist).CreatePage());
            };
            delete.Clicked += async (s, _) =>
            {
                if (((Button)s!).BindingContext is Setlist setlist)
                    await DeleteSetlistAsync(setlist);
            };
            var row = new NativeListRow(new HorizontalStackLayout
            {
                Spacing = 2,
                VerticalOptions = LayoutOptions.Center,
                Children = { edit, delete },
            });
            row.SetBinding(NativeListRow.TitleProperty, nameof(Setlist.Name));
            row.SetBinding(NativeListRow.SubtitleProperty, new Binding("Entries.Count", stringFormat: "{0} song(s)"));
            row.SetBinding(SemanticProperties.DescriptionProperty, new Binding(nameof(Setlist.Name), stringFormat: "Open {0}"));
            return row;
        });
        _view.EmptyView = new Label { Text = "No setlists yet.", HorizontalTextAlignment = TextAlignment.Center, Margin = new Thickness(0, 24) };
        _view.SelectionChanged += OnSelectionChanged;

        var create = new Button { Text = "New setlist", MinimumHeightRequest = 48, Margin = new Thickness(12, 2) };
        create.Clicked += async (_, _) => await Navigation.PushModalAsync(new SetlistEditorView(_f, null).CreatePage());

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
        };
        grid.Add(_status, 0, 0);
        grid.Add(create, 0, 1);
        grid.Add(_view, 0, 2);
        Content = grid;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _isVisible = true;
        _f.Session.Changed += OnSessionChanged;
        RefreshSnapshot();
    }

    protected override void OnDisappearing()
    {
        _f.Session.Changed -= OnSessionChanged;
        _isVisible = false;
        base.OnDisappearing();
    }

    private void OnSessionChanged() =>
        Dispatcher.Dispatch(() => { if (_isVisible) RefreshSnapshot(); });

    private void RefreshSnapshot()
    {
        _view.ItemsSource = _f.Session.Snapshot.Setlists;
        _status.Text = _f.Session.InitError ?? _f.Session.Status;
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not Setlist setlist)
            return;

        _view.SelectedItem = null; // reset before navigating so a re-tap still fires
        _ = NativeNavigation.PushAsync(this, new NativeSetlistPage(_f, setlist.Id, setlist.Name));
    }

    private async Task DeleteSetlistAsync(Setlist setlist)
    {
        if (!await DisplayAlertAsync("Delete setlist?",
            $"Delete “{setlist.Name}”? The file moves to Trash.", "Delete", "Cancel"))
            return;
        try
        {
            await _f.Session.DeleteSetlistAsync(setlist);
        }
        catch (Exception ex)
        {
            _status.Text = $"Delete failed: {ex.Message}";
        }
    }
}
