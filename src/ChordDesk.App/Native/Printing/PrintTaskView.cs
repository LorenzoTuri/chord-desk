using ChordDesk.App.Features.Printing;

namespace ChordDesk.App.Native.Printing;

/// <summary>
/// Print task surface: an immutable <see cref="PrintRequest"/> captured at
/// open, a static preview WebView fed by <see cref="PrintHtmlBuilder"/>
/// (never the reader WebView), and Save PDF / Print buttons backed by
/// <see cref="IChartPrintService"/> — enabled only once the preview finished
/// navigating and its platform view exists, and disabled while an operation
/// runs. The request and the include-reader flag are passed to the service
/// per call — no shared print session.
/// </summary>
internal sealed class PrintTaskView : WorkspaceTaskView
{
    private readonly NativeWorkspaceFeatures _f;
    private readonly PrintRequest _request;
    private readonly WebView _preview = new();
    private readonly Button _savePdf = new() { Text = "Save PDF", IsEnabled = false };
    private readonly Button _print = new() { Text = "Print", IsEnabled = false };
    private readonly Button _close;
    private readonly CheckBox _useReader = new() { IsChecked = true };
    private readonly Label _status = new() { IsVisible = false, Padding = new Thickness(10, 4) };
    private bool _loaded;
    private bool _busy;

    public PrintTaskView(NativeWorkspaceFeatures features, PrintRequest request, WorkspaceTaskHost? host = null)
        : base(host)
    {
        _f = features;
        _request = request;
        Title = request.Song.Document.Metadata.Title ?? "Print";

        _close = new Button { Text = "Close", IsVisible = !IsTabbed };

        _useReader.CheckedChanged += (_, _) =>
        {
            _loaded = false;
            RefreshButtons();
            LoadPreview();
        };
        _preview.Navigated += (_, e) =>
        {
            _loaded = e.Result == WebNavigationResult.Success;
            RefreshButtons();
            if (!_loaded)
                ShowStatus("The print preview failed to render.");
        };
        _preview.HandlerChanged += (_, _) => RefreshButtons();

        _savePdf.Clicked += async (_, _) => await SavePdfAsync();
        _print.Clicked += async (_, _) => await PrintAsync();
        _close.Clicked += (_, _) => _ = CloseTaskAsync();

        var options = new HorizontalStackLayout
        {
            Spacing = 8,
            Padding = new Thickness(10, 6),
            Children =
            {
                _useReader,
                new Label { Text = "Include reader transpose/capo", VerticalTextAlignment = TextAlignment.Center },
            },
        };
        var buttons = new HorizontalStackLayout { Spacing = 6, Padding = new Thickness(10, 6) };
        if (_f.Print.CanSavePdf)
            buttons.Children.Add(_savePdf);
        if (_f.Print.CanPrint)
            buttons.Children.Add(_print);
        if (!_f.Print.CanSavePdf && !_f.Print.CanPrint)
            buttons.Children.Add(new Label { Text = "Printing is not available on this platform.", Opacity = 0.7 });
        buttons.Children.Add(new HorizontalStackLayout { HorizontalOptions = LayoutOptions.Fill });
        buttons.Children.Add(_close);

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
            },
        };
        grid.Add(options, 0, 0);
        grid.Add(_preview, 0, 1);
        grid.Add(_status, 0, 2);
        grid.Add(buttons, 0, 3);
        Content = grid;

        LoadPreview();
    }

    private void LoadPreview() =>
        _preview.Source = new HtmlWebViewSource { Html = PrintHtmlBuilder.Build(_request, _useReader.IsChecked) };

    /// <summary>The platform view behind the preview WebView exists —
    /// printing against a pre-handler WebView would fail inside the service.</summary>
    private bool NativeReady =>
#if WINDOWS
        _preview.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.WebView2;
#else
        _preview.Handler is not null;
#endif

    private void RefreshButtons()
    {
        var ready = _loaded && NativeReady && !_busy;
        _savePdf.IsEnabled = ready && _f.Print.CanSavePdf;
        _print.IsEnabled = ready && _f.Print.CanPrint;
        _close.IsEnabled = !_busy;
        _useReader.IsEnabled = !_busy;
    }

    /// <summary>Never closes while a print/save job is live.</summary>
    public override Task<bool> CanCloseAsync() => Task.FromResult(!_busy);

    private string SuggestedName =>
        string.IsNullOrWhiteSpace(Title) ? "ChordDesk chart" : Title;

    private async Task SavePdfAsync()
    {
        if (_busy)
            return;
        _busy = true;
        RefreshButtons();
        try
        {
            var saved = await _f.Print.SavePdfAsync(SuggestedName, _preview, _request, _useReader.IsChecked);
            ShowStatus(saved ? "PDF saved." : "Save cancelled or failed.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Save PDF failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
            RefreshButtons();
        }
    }

    private async Task PrintAsync()
    {
        if (_busy)
            return;
        _busy = true;
        RefreshButtons();
        try
        {
            await _f.Print.PrintAsync(SuggestedName, _preview, _request, _useReader.IsChecked);
        }
        catch (Exception ex)
        {
            ShowStatus($"Print failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
            RefreshButtons();
        }
    }

    private void ShowStatus(string message)
    {
        _status.Text = message;
        _status.IsVisible = true;
    }
}
