namespace ChordDesk.App.Native;

/// <summary>
/// A single "More actions" button backed by <c>DisplayActionSheetAsync</c>
/// on every platform — predictable on Android where MAUI ContextFlyout is
/// unsupported. On Windows the same items also surface as a native
/// right-click <see cref="MenuFlyout"/> on the button.
/// </summary>
internal sealed class EditorActionMenu
{
    /// <summary>
    /// One menu entry — the shown label and the action to run.
    /// <paramref name="Destructive"/> moves the entry out of the regular
    /// options into the ActionSheet's destructive slot (styled red on
    /// platforms that render it); at most one item should set it.
    /// <paramref name="Icon"/> is an optional MauiImage name shown beside
    /// the label where the platform flyout supports item icons.
    /// </summary>
    public sealed record Item(string Label, Func<Task> Run, bool Destructive = false, string? Icon = null);

    private readonly Func<Page?> _owner;
    private readonly string _title;
    private readonly Func<IReadOnlyList<Item>> _items;
#if WINDOWS
    private readonly MenuFlyout _flyout = new();
#endif

    /// <summary>The button to place in a footer or toolbar.</summary>
    public Button Button { get; }

    /// <param name="owner">Resolves the page dialogs anchor to — a provider
    /// because <c>DialogOwner</c> only exists once the task is hosted.</param>
    /// <param name="title">Sheet/flyout heading, e.g. "Chart actions".</param>
    /// <param name="items">Evaluated fresh every time the menu opens.</param>
    public EditorActionMenu(Func<Page?> owner, string title, Func<IReadOnlyList<Item>> items)
    {
        _owner = owner;
        _title = title;
        _items = items;
        Button = new Button { Text = "More actions" };
        SemanticProperties.SetDescription(Button, title);
#if WINDOWS
        FlyoutBase.SetContextFlyout(Button, _flyout);
#endif
        Button.Clicked += async (_, _) => await ShowAsync();
        Sync();
    }

    /// <summary>Rebuilds the native right-click menu — call it whenever the
    /// offered items change; the ActionSheet always builds fresh anyway.</summary>
    public void Sync()
    {
#if WINDOWS
        _flyout.Clear();
        foreach (var item in _items())
        {
            var run = item.Run;
            var entry = new MenuFlyoutItem { Text = item.Label };
            if (item.Icon is not null)
                entry.IconImageSource = ImageSource.FromFile(item.Icon);
            entry.Clicked += (_, _) => _ = run();
            _flyout.Add(entry);
        }
#endif
    }

    private async Task ShowAsync()
    {
        var owner = _owner();
        var items = _items();
        if (owner is null || items.Count == 0)
            return;
        var destructive = items.FirstOrDefault(i => i.Destructive);
        var pick = await owner.DisplayActionSheetAsync(
            _title, "Cancel", destructive?.Label,
            items.Where(i => !i.Destructive).Select(i => i.Label).ToArray());
        var hit = items.FirstOrDefault(i => i.Label == pick);
        if (hit?.Run is { } run)
            await run();
    }
}
