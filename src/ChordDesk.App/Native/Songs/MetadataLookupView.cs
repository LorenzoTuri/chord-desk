using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Songs;

/// <summary>
/// Optional recording-metadata lookup (user-triggered only — strictly opt-in
/// like the Razor path). Lists MusicBrainz candidates; picking one shows its
/// applicable fields with checkboxes — only explicitly checked fields are
/// applied back to the editor.
/// </summary>
internal sealed class MetadataLookupView : WorkspaceTaskView
{
    private readonly NativeWorkspaceFeatures _f;
    private readonly string _title;
    private readonly string? _artist;
    private readonly IReadOnlyDictionary<string, string?> _current; // editor's current field values

    private readonly ActivityIndicator _spinner = new() { IsRunning = false, IsVisible = false };
    private readonly Label _status = new() { IsVisible = false };
    private readonly Button _retry = new() { Text = "Retry" };
    private readonly VerticalStackLayout _results = new() { Spacing = 4 };
    private readonly VerticalStackLayout _applyPanel = new() { Spacing = 4, IsVisible = false };
    private RecordingSuggestion? _choice;
    private CancellationTokenSource? _cts;

    /// <summary>Checked field name → value; fired once on Apply.</summary>
    public event Action<IReadOnlyDictionary<string, string>>? Applied;

    public MetadataLookupView(NativeWorkspaceFeatures features, string title, string? artist,
        IReadOnlyDictionary<string, string?> current, WorkspaceTaskHost? host = null)
        : base(host)
    {
        _f = features;
        _title = title;
        _artist = artist;
        _current = current;
        Title = "Recording info";

        var close = new Button { Text = "Close", IsVisible = !IsTabbed };
        close.Clicked += (_, _) => _ = CloseTaskAsync();
        _retry.Clicked += async (_, _) => await FindAsync();
        var scroll = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Padding = 12,
                Children = { new Label { Text = $"Candidates for “{title}”{(_artist is { } a ? $" — {a}" : "")}" }, _spinner, _status, _retry, _results, _applyPanel },
            },
        };
        // sticky footer — Close stays reachable at any scroll position
        var outer = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) },
        };
        outer.Add(scroll, 0, 0);
        outer.Add(new HorizontalStackLayout { Padding = new Thickness(10, 6), Children = { close } }, 0, 1);
        Content = outer;
        _ = FindAsync();
    }

    /// <summary>One lookup at a time — Retry stays visible but is disabled
    /// while busy. Every attempt first clears the stale results/panel.</summary>
    private async Task FindAsync()
    {
        if (_cts is not null)
            return;
        _results.Children.Clear();
        _applyPanel.Children.Clear();
        _applyPanel.IsVisible = false;
        _choice = null;
        _status.IsVisible = false;
        _cts = new CancellationTokenSource();
        _spinner.IsRunning = _spinner.IsVisible = true;
        _retry.IsEnabled = false;
        try
        {
            var results = await _f.Metadata.FindAsync(_title, _artist, _cts.Token);
            if (results.Count == 0)
            {
                Show("No recordings matched that title/artist.");
                return;
            }
            foreach (var r in results)
            {
                var label = $"{r.Title} — {r.Artist ?? "unknown artist"}"
                    + (r.Album is { } al ? $" · {al}" : "")
                    + (r.Year is { } y ? $" ({y})" : "")
                    + (r.DurationSeconds is { } d ? $" · {SongDuration.Format(d)}" : "");
                var row = new Button { Text = label, HorizontalOptions = LayoutOptions.Fill };
                var candidate = r;
                row.Clicked += (_, _) => Choose(candidate);
                _results.Children.Add(row);
            }
        }
        catch (OperationCanceledException)
        {
            // dismissed mid-lookup — stay quiet
        }
        catch (Exception ex)
        {
            Show($"Lookup failed: {ex.Message}");
        }
        finally
        {
            _spinner.IsRunning = _spinner.IsVisible = false;
            var cts = _cts;
            _cts = null;
            cts?.Dispose();
            _retry.IsEnabled = true;
        }
    }

    private void Choose(RecordingSuggestion s)
    {
        _choice = s;
        _applyPanel.Children.Clear();
        _applyPanel.Children.Add(new Label { Text = "Apply to the chart:", FontAttributes = FontAttributes.Bold });
        // Only fields the editor left blank start checked — typed values are
        // never overridden unless the user explicitly ticks them.
        foreach (var (name, value) in Applicable(s))
            _applyPanel.Children.Add(new HorizontalStackLayout
            {
                Spacing = 6,
                Children = { new CheckBox { IsChecked = string.IsNullOrWhiteSpace(_current.GetValueOrDefault(name)), AutomationId = name }, new Label { Text = $"{name}: {value}", VerticalTextAlignment = TextAlignment.Center } },
            });
        var apply = new Button { Text = "Apply selected" };
        apply.Clicked += (_, _) => Apply();
        _applyPanel.Children.Add(apply);
        _applyPanel.IsVisible = true;
    }

    private static IEnumerable<(string Name, string Value)> Applicable(RecordingSuggestion s)
    {
        if (s.Title is not null) yield return ("Title", s.Title);
        if (s.Artist is not null) yield return ("Artist", s.Artist);
        if (s.Album is not null) yield return ("Album", s.Album);
        if (s.Year is not null) yield return ("Year", s.Year);
        if (s.DurationSeconds is { } d) yield return ("Duration", SongDuration.Format(d));
    }

    private void Apply()
    {
        if (_choice is not { } s) return;
        var values = Applicable(s).ToDictionary(x => x.Name, x => x.Value);
        var picked = new Dictionary<string, string>();
        foreach (var row in _applyPanel.Children.OfType<HorizontalStackLayout>())
        {
            if (row.Children.FirstOrDefault() is CheckBox { IsChecked: true } box
                && box.AutomationId is { } name && values.TryGetValue(name, out var v))
                picked[name] = v;
        }
        Applied?.Invoke(picked);
        _ = CompleteTaskAsync();
    }

    /// <summary>Closing mid-lookup cancels the search.</summary>
    public override void OnClosed() => _cts?.Cancel();

    private void Show(string message)
    {
        _status.Text = message;
        _status.IsVisible = true;
    }
}
