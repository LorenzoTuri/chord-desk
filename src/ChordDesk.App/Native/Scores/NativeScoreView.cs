#if WINDOWS
using Microsoft.Web.WebView2.Core;
#endif
#if ANDROID
using Android.Webkit;
#endif

namespace ChordDesk.App.Native.Scores;

/// <summary>
/// Offline Guitar Pro / MusicXML score reader: vendored alphaTab 1.10
/// (<c>Resources/Raw/score</c>) inside a locked-down WebView navigated to the
/// app-owned synthetic origin <c>https://score.chorddesk.invalid/</c>. All
/// subresources on that origin are intercepted and answered from packaged
/// assets; anything else is blocked. Score bytes are served from memory via
/// the <c>/score.bin</c> route (no user-controlled path or script content).
/// JS→host events arrive as cancelled <c>/__event/</c> navigations; the only
/// host→JS calls are the fixed <c>chordDeskScore.pause/reload</c> scripts.
/// Hosts: the reader surfaces it inside <c>NativeReaderView</c> and the
/// score editor uses it as the decode-gated preview.
/// </summary>
internal sealed partial class NativeScoreView : ContentView
{
    internal const string ScoreOrigin = "https://score.chorddesk.invalid";
    internal const string ScoreHome = ScoreOrigin + "/score.html";
    internal const int MaxScoreBytes = 16 * 1024 * 1024;

    private const string EventPrefix = ScoreOrigin + "/__event/";
    private const string ScoreDataPath = "/score.bin";

    /// <summary>Allow-listed asset routes: (URL path, package asset, MIME).</summary>
    private static readonly (string Path, string Asset, string Mime)[] s_routes =
    {
        ("/score.html", "score/score.html", "text/html; charset=utf-8"),
        ("/score.css", "score/score.css", "text/css; charset=utf-8"),
        ("/score.js", "score/score.js", "text/javascript; charset=utf-8"),
        ("/alphaTab.min.js", "score/alphaTab.min.js", "text/javascript; charset=utf-8"),
        ("/font/Bravura.woff2", "score/font/Bravura.woff2", "font/woff2"),
        ("/font/Bravura.woff", "score/font/Bravura.woff", "font/woff"),
        ("/font/Bravura.otf", "score/font/Bravura.otf", "font/otf"),
        ("/soundfont/default.sf3", "score/soundfont/default.sf3", "application/octet-stream"),
    };

    private readonly Microsoft.Maui.Controls.WebView _web = new();
    private readonly Label _status = new()
    {
        FontSize = 11,
        Opacity = 0.85,
        Padding = new Thickness(8, 3),
        IsVisible = false,
    };

    private byte[]? _score;
    private Dictionary<string, (byte[] Bytes, string Mime)>? _assets;
    private Task<Dictionary<string, (byte[] Bytes, string Mime)>>? _assetLoad;
    private TaskCompletionSource _loadTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _hostReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _navUrl;

    /// <summary>Title/artist the loaded score self-reports — set by the
    /// bounded <c>info/</c> event the document sends at score-loaded time;
    /// never trusted, only offered to prefill editor fields.</summary>
    public string? LoadedTitle { get; private set; }
    public string? LoadedArtist { get; private set; }

#if WINDOWS
    private CoreWebView2? _core;
#endif

    public NativeScoreView()
    {
        var root = new Grid { RowDefinitions = new RowDefinitionCollection(new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto)) };
        root.Add(_web);
        Grid.SetRow(_status, 1);
        root.Add(_status);
        Content = root;

        _web.Navigating += OnWebNavigating;
        _web.Navigated += OnWebNavigated;
        // Platform wiring lives exactly as long as the handler: a cached
        // view that unloads and reattaches keeps its interceptors; only a
        // real handler swap/disconnect detaches — before native teardown.
        _web.HandlerChanging += OnViewHandlerChanging;
        _web.HandlerChanged += OnViewHandlerChanged;
        Unloaded += (_, _) => _ = PauseAsync(); // playback stops offscreen; wiring stays
    }

    /// <summary>
    /// Loads score bytes (Guitar Pro 3–8 or MusicXML) into the reader and
    /// completes once the page reports <c>score-loaded</c>. Fails when the
    /// engine reports a parse/asset error. Waits for the platform interception
    /// to be wired, so the view must reach a handler to complete.
    /// </summary>
    public Task LoadAsync(byte[] score, CancellationToken cancellationToken = default) =>
        LoadAsync(score, null, cancellationToken);

    /// <summary>
    /// Loads score bytes (Guitar Pro 3–8 or MusicXML) into the reader and
    /// completes once the page reports <c>score-loaded</c>. Fails when the
    /// engine reports a parse/asset error. Waits for the platform interception
    /// to be wired, so the view must reach a handler to complete.
    /// <paramref name="practiceId"/> binds the document's per-song
    /// localStorage practice state to the song id (never a user-controlled
    /// string) — pass null for a stateless preview.
    /// </summary>
    public async Task LoadAsync(byte[] score, Guid? practiceId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(score);
        if (score.Length == 0)
            throw new ArgumentException("Score data is empty.", nameof(score));
        if (score.Length > MaxScoreBytes)
            throw new ArgumentOutOfRangeException(nameof(score), $"Score exceeds the {MaxScoreBytes / (1024 * 1024)} MiB limit.");

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _loadTcs = tcs;
        _score = score;
        LoadedTitle = LoadedArtist = null;
        var url = ScoreHome + (practiceId is Guid id ? $"?id={id:N}" : string.Empty);

        using (cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken)))
        {
            await EnsureAssetsAsync().WaitAsync(cancellationToken);
            await _hostReady.Task.WaitAsync(cancellationToken);
            if (_navUrl != url)
            {
                _navUrl = url;
                RunOnMain(() => _web.Source = new UrlWebViewSource { Url = url });
            }
            else
            {
                _ = EvalAsync("window.chordDeskScore&&window.chordDeskScore.reload()");
            }
            await tcs.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Pauses playback — the fixed bounded host→JS bridge call.</summary>
    public async Task PauseAsync()
    {
        await EvalAsync("window.chordDeskScore&&window.chordDeskScore.pause()");
    }

    private static void RunOnMain(Action action)
    {
        if (MainThread.IsMainThread) action();
        else MainThread.BeginInvokeOnMainThread(action);
    }

    private async Task EnsureAssetsAsync()
    {
        _assetLoad ??= LoadAssetsAsync();
        try
        {
            _assets = await _assetLoad;
        }
        catch (Exception ex)
        {
            _assetLoad = null; // allow retry
            ShowError($"Score assets unavailable: {ex.Message}");
            _loadTcs.TrySetException(ex);
            throw;
        }
    }

    private static async Task<Dictionary<string, (byte[] Bytes, string Mime)>> LoadAssetsAsync()
    {
        var assets = new Dictionary<string, (byte[] Bytes, string Mime)>(StringComparer.Ordinal);
        foreach (var (path, asset, mime) in s_routes)
        {
            await using var stream = await FileSystem.OpenAppPackageFileAsync(asset);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            assets[path] = (ms.ToArray(), mime);
        }
        return assets;
    }

    /// <summary>Answers a synthetic-origin request; null = not allow-listed.</summary>
    private bool TryGetResponse(string path, out byte[]? bytes, out string? mime)
    {
        bytes = null; mime = null;
        if (path.Equals(ScoreDataPath, StringComparison.Ordinal))
        {
            if (_score is null || _score.Length == 0) return false;
            bytes = _score; mime = "application/octet-stream";
            return true;
        }
        if (_assets is { } a && a.TryGetValue(path, out var hit))
        {
            bytes = hit.Bytes; mime = hit.Mime;
            return true;
        }
        return false;
    }

    /// <summary>Navigation allow-list. Returns true when navigation may proceed.</summary>
    private bool AllowNavigation(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.StartsWith("about:", StringComparison.Ordinal))
            return true;
        if (url.StartsWith(EventPrefix, StringComparison.Ordinal))
        {
            HandleSentinel(url[EventPrefix.Length..]);
            return false;
        }
        // Only the reader document itself (with its optional bounded ?id=
        // practice-state key) — event navigations and anything foreign
        // (links, redirects, exfiltration attempts) are blocked.
        if (url.Equals(ScoreOrigin + "/", StringComparison.Ordinal) ||
            url.Equals(ScoreHome + "/", StringComparison.Ordinal))
            return true;
        if (!url.StartsWith(ScoreHome, StringComparison.Ordinal))
            return false;
        var query = url[ScoreHome.Length..];
        return query.Length == 0
            || (query.StartsWith("?id=", StringComparison.Ordinal)
                && query.Length == 4 + 32
                && AllHex(query.AsSpan(4)));

        static bool AllHex(ReadOnlySpan<char> s)
        {
            foreach (var c in s)
                if (!Uri.IsHexDigit(c) || char.IsUpper(c))
                    return false;
            return true;
        }
    }

    private void HandleSentinel(string path)
    {
        var cut = path.IndexOf('?');
        if (cut >= 0) path = path[..cut];
        if (path == "ready" || path == "player-ready" || path == "rendered") return;
        if (path == "score-loaded")
        {
            _loadTcs.TrySetResult();
            return;
        }
        if (path.StartsWith("error/", StringComparison.Ordinal))
        {
            var message = Uri.UnescapeDataString(path["error/".Length..]);
            ShowError(message);
            _loadTcs.TrySetException(new InvalidOperationException(message));
            return;
        }
        if (path.StartsWith("info/", StringComparison.Ordinal))
        {
            // bounded self-reported score info (title/artist) — used only to
            // prefill empty editor fields, never stored or trusted
            try
            {
                var json = Uri.UnescapeDataString(path["info/".Length..]);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("t", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String)
                    LoadedTitle = t.GetString()?.Trim();
                if (doc.RootElement.TryGetProperty("a", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.String)
                    LoadedArtist = a.GetString()?.Trim();
            }
            catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException)
            {
                // malformed self-report — ignored, the load still stands
            }
            return;
        }
        // player-state/<n> and future events are informational for now.
    }

    /// <summary>Prints the score through the platform's own print UI —
    /// WebView2's ShowPrintUI on Windows, the Android PrintManager +
    /// CreatePrintDocumentAdapter elsewhere. Returns false when the platform
    /// surface isn't ready yet.</summary>
    public bool TryPrint()
    {
#if WINDOWS
        if (_core is null)
            return false;
        _core.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
        return true;
#elif ANDROID
        if (_web.Handler?.PlatformView is not global::Android.Webkit.WebView wv)
            return false;
        var activity = Platform.CurrentActivity;
        if (activity?.GetSystemService(global::Android.Content.Context.PrintService)
                is not global::Android.Print.PrintManager printManager)
            return false;
        var name = $"score-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        printManager.Print(name, wv.CreatePrintDocumentAdapter(name), null);
        return true;
#else
        return false;
#endif
    }

    private void OnWebNavigating(object? sender, WebNavigatingEventArgs e)
    {
        if (!AllowNavigation(e.Url))
            e.Cancel = true;
    }

    private void OnWebNavigated(object? sender, WebNavigatedEventArgs e)
    {
        if (e.Result != WebNavigationResult.Success)
        {
            ShowError("The score reader failed to load.");
            _loadTcs.TrySetException(new InvalidOperationException("Score page navigation failed."));
        }
    }

    private void ShowError(string message)
    {
        RunOnMain(() =>
        {
            _status.Text = message;
            _status.IsVisible = true;
        });
    }

    private async Task EvalAsync(string script)
    {
        try
        {
            if (MainThread.IsMainThread)
                await _web.EvaluateJavaScriptAsync(script);
            else
                await MainThread.InvokeOnMainThreadAsync(async () => await _web.EvaluateJavaScriptAsync(script));
        }
        catch (Exception ex)
        {
            ShowError($"Score engine unavailable: {ex.Message}");
        }
    }

    /// <summary>The platform object is about to be swapped or torn down —
    /// drop its interceptors now and cancel any pending load rather than
    /// let it wait on a dead WebView.</summary>
    private void OnViewHandlerChanging(object? sender, HandlerChangingEventArgs e)
    {
        _ = PauseAsync(); // best-effort — the engine may already be gone
        _loadTcs.TrySetCanceled();
        DetachPlatform();
    }

    private void OnViewHandlerChanged(object? sender, EventArgs e)
    {
        if (_web.Handler is null)
        {
            DetachPlatform();
            return;
        }
        _ = WirePlatformAsync();
    }

    private async Task WirePlatformAsync()
    {
        try
        {
#if WINDOWS
            if (_web.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.WebView2 wv) return;
            await wv.EnsureCoreWebView2Async();
            // The view may have detached or re-handled during the await —
            // only wire the platform still attached right now, and never
            // register the same core twice (a same-handler HandlerChanged
            // must not stack filters).
            if (_web.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.WebView2 current
                || !ReferenceEquals(current, wv))
                return;
            var core = wv.CoreWebView2;
            if (ReferenceEquals(_core, core))
            {
                _hostReady.TrySetResult();
                return;
            }
            _core = core;
            core.WebResourceRequested += OnWebResourceRequested;
            // The catch-all filter is deliberate: every request (any origin,
            // workers and worklets included) is inspected and only the
            // allow-listed asset routes are served.
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            _hostReady.TrySetResult();
#elif ANDROID
            if (_web.Handler?.PlatformView is not global::Android.Webkit.WebView wv) return;
            wv.Settings.JavaScriptEnabled = true;
            wv.Settings.DomStorageEnabled = true; // app-owned synthetic origin only — practice state per score id
            wv.SetWebChromeClient(new WebChromeClient()); // localStorage needs a WebChromeClient on some engines
            wv.Settings.AllowFileAccess = false;
            wv.Settings.AllowContentAccess = false;
            // MediaPlaybackRequiresUserGesture stays at its default (true):
            // Play is always a real user tap.
            wv.SetWebViewClient(new ScoreWebViewClient(this));
            _hostReady.TrySetResult();
#else
            _hostReady.TrySetResult(); // other platforms: no interception wired yet
#endif
        }
        catch (Exception ex)
        {
            ShowError($"Score reader setup failed: {ex.Message}");
            _hostReady.TrySetException(ex);
        }
    }

    private void DetachPlatform()
    {
#if WINDOWS
        if (_core is not null)
        {
            _core.WebResourceRequested -= OnWebResourceRequested;
            _core.RemoveWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            _core = null;
        }
#endif
        // Detach loses the document but not the loaded bytes/assets: a later
        // LoadAsync re-navigates and the same _score is served again.
        _navUrl = null;
        _hostReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

#if WINDOWS
    // Runs on the UI thread inside WebView2's event — assets are already in
    // memory before navigation, so the response is built synchronously.
    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        try
        {
            args.Response = BuildResponse(sender.Environment, args.Request.Uri);
        }
        catch
        {
            args.Response = Blocked(sender.Environment, 403, "Blocked");
        }
    }

    private static CoreWebView2WebResourceResponse Blocked(CoreWebView2Environment env, int code, string reason)
    {
        var empty = new MemoryStream().AsRandomAccessStream();
        return env.CreateWebResourceResponse(empty, code, reason, "Content-Type: text/plain\r\nCache-Control: no-store\r\n");
    }

    private CoreWebView2WebResourceResponse BuildResponse(CoreWebView2Environment env, string uriString)
    {
        if (!Uri.TryCreate(uriString, UriKind.Absolute, out var uri) ||
            !uri.AbsoluteUri.StartsWith(ScoreOrigin + "/", StringComparison.Ordinal))
            return Blocked(env, 403, "Blocked");

        var path = uri.AbsolutePath;
        if (!TryGetResponse(path, out var bytes, out var mime))
            return Blocked(env, 404, "Not Found");

        var stream = new MemoryStream(bytes!, writable: false).AsRandomAccessStream();
        var headers = $"Content-Type: {mime}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n";
        return env.CreateWebResourceResponse(stream, 200, "OK", headers);
    }
#endif

#if ANDROID
    private sealed class ScoreWebViewClient : WebViewClient
    {
        private readonly NativeScoreView _host;

        public ScoreWebViewClient(NativeScoreView host) => _host = host;

        public override bool ShouldOverrideUrlLoading(global::Android.Webkit.WebView? view, IWebResourceRequest? request)
        {
            // true = handled here: sentinel events and all blocked navigation.
            return !_host.AllowNavigation(request?.Url?.ToString());
        }

        public override WebResourceResponse? ShouldInterceptRequest(global::Android.Webkit.WebView? view, IWebResourceRequest? request)
        {
            var url = request?.Url?.ToString();
            if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !uri.AbsoluteUri.StartsWith(ScoreOrigin + "/", StringComparison.Ordinal))
                return Failure(403, "Blocked");

            var path = uri.AbsolutePath;
            if (_host.TryGetResponse(path, out var bytes, out var mime))
            {
                var response = new WebResourceResponse(mime, "utf-8", new MemoryStream(bytes!, writable: false));
                response.SetStatusCodeAndReasonPhrase(200, "OK");
                response.ResponseHeaders = new Dictionary<string, string>
                {
                    ["Cache-Control"] = "no-store",
                    ["X-Content-Type-Options"] = "nosniff",
                };
                return response;
            }
            return Failure(404, "Not Found");
        }

        public override void OnReceivedError(global::Android.Webkit.WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            base.OnReceivedError(view, request, error);
            if (request?.IsForMainFrame == true)
                _host.ShowError($"Score reader failed to load ({error?.ErrorCode}).");
        }

        private static WebResourceResponse Failure(int code, string reason)
        {
            var response = new WebResourceResponse("text/plain", "utf-8", new MemoryStream());
            response.SetStatusCodeAndReasonPhrase(code, reason);
            return response;
        }
    }
#endif
}
