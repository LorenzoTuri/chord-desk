using ChordDesk.App.Features.Reader;
using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Settings;

/// <summary>
/// Native settings: library storage (Windows folder picker / Android
/// opt-in shared folder + app-private default + retry), archive export
/// &amp; restore with preview and confirm, and reader defaults backed by
/// <c>ReaderPreferences</c>.
/// </summary>
internal sealed class NativeSettingsView : ContentView
{
    private static readonly AppTheme[] Themes = [AppTheme.Light, AppTheme.Dark, AppTheme.Unspecified];

    private readonly NativeWorkspaceFeatures _f;
    private readonly Page _dialogOwner;
    private readonly Label _storage = new();
    private readonly Label _status = new() { IsVisible = false };
    private readonly Button _retry = new() { Text = "Retry opening library", IsVisible = false };
    private readonly Picker _theme = new();
    private readonly Entry _fontSize = new() { Keyboard = Keyboard.Numeric };
    private readonly Entry _scrollSpeed = new() { Keyboard = Keyboard.Numeric };
    private readonly Entry _pagedInterval = new() { Keyboard = Keyboard.Numeric };
    private readonly Entry _preferredPages = new() { Keyboard = Keyboard.Numeric };
    private readonly Picker _naming = new();
    private bool _busy;

    public NativeSettingsView(NativeWorkspaceFeatures features, Page dialogOwner)
    {
        _f = features;
        _dialogOwner = dialogOwner;

        _theme.ItemsSource = new[] { "Light", "Dark", "System" };
        _theme.SelectedIndex = Array.IndexOf(Themes, _f.Appearance.Theme);
        _theme.SelectedIndexChanged += (_, _) =>
        {
            if (_theme.SelectedIndex >= 0 && _theme.SelectedIndex < Themes.Length)
                _f.Appearance.SetTheme(Themes[_theme.SelectedIndex]);
        };

        var export = new Button { Text = "Export library…" };
        export.Clicked += async (_, _) => await ExportAsync();
        var restore = new Button { Text = "Restore library…" };
        restore.Clicked += async (_, _) => await RestoreAsync();
        var saveDefaults = new Button { Text = "Save reader defaults" };
        saveDefaults.Clicked += (_, _) => SaveReaderDefaults();
        _retry.Clicked += async (_, _) => await RetryAsync();

        var storageButtons = new VerticalStackLayout { Spacing = 6 };
        if (_f.Folder.IsSupported)
        {
            var pick = new Button { Text = "Choose folder…" };
            pick.Clicked += async (_, _) => await PickFolderAsync();
            var useDefault = new Button { Text = "Use default" };
            useDefault.Clicked += async (_, _) => await UseDefaultAsync();
            storageButtons.Children.Add(pick);
            storageButtons.Children.Add(useDefault);
            if (DeviceInfo.Platform == DevicePlatform.Android)
            {
                storageButtons.Children.Add(new Label
                {
                    Text = "Choosing a shared folder asks for Android's \"All files access\" permission — only then, never at launch. Your files are not moved; ChordDesk reads and writes them in place. ZIP export/restore below stays the recommended way to transfer a library between devices.",
                    FontSize = 12, Opacity = 0.6,
                });
            }
        }
        else if (_f.Transfer.IsSupported)
        {
            storageButtons.Children.Add(new Label
            {
                Text = "ChordDesk keeps the live library in app-private storage on this device. Use Export library and Restore library below to choose where to save or open a ZIP backup.",
                FontSize = 12, Opacity = 0.6,
            });
            storageButtons.Children.Add(_retry);
        }
        else
        {
            storageButtons.Children.Add(new Label { Text = "Library location and archive transfer are not available on this platform.", FontSize = 12, Opacity = 0.6 });
        }

        _naming.ItemsSource = Enum.GetNames<ChordNaming>();
        _naming.SelectedItem = _f.Preferences.ChordNaming.ToString();
        _fontSize.Text = _f.Preferences.FontSize.ToString("0.0#");
        _scrollSpeed.Text = _f.Preferences.ScrollSpeed.ToString("0");
        _pagedInterval.Text = (_f.Preferences.PagedIntervalMs / 1000d).ToString("0.###");
        _preferredPages.Text = _f.Preferences.PreferredPages.ToString();

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 8,
                Padding = 12,
                Children =
                {
                    new Label { Text = "Appearance", FontAttributes = FontAttributes.Bold },
                    new Label { Text = "Light, dark, or follow the system — remembered on this device only. Print and PDF always stay light.", FontSize = 12, Opacity = 0.6 },
                    _theme,
                    new Label { Text = "Library storage", FontAttributes = FontAttributes.Bold },
                    _storage,
                    storageButtons,
                    new Label { Text = "Transfer", FontAttributes = FontAttributes.Bold },
                    new Label { Text = "Export the whole library to one .zip, or restore one — restoring replaces the current library; a rollback copy is kept beside it.", FontSize = 12, Opacity = 0.6 },
                    new HorizontalStackLayout { Spacing = 6, Children = { export, restore } },
                    new Label { Text = "Reader defaults", FontAttributes = FontAttributes.Bold },
                    Labeled($"Font size ({ReaderSettings.MinFontScale}–{ReaderSettings.MaxFontScale})", _fontSize),
                    Labeled($"Scroll speed ({ReaderSettings.MinScrollSpeed}–{ReaderSettings.MaxScrollSpeed} px/s)", _scrollSpeed),
                    Labeled($"Paged interval ({ReaderSettings.MinPagedSeconds}–{ReaderSettings.MaxPagedSeconds} s)", _pagedInterval),
                    Labeled($"Preferred pages ({ReaderSettings.MinPages}–{ReaderSettings.MaxPages})", _preferredPages),
                    Labeled("Chord naming", _naming),
                    saveDefaults,
                    _status,
                },
            },
        };
        RefreshStorage();
    }

    private static View Labeled(string label, View input) =>
        new VerticalStackLayout { Spacing = 0, Children = { new Label { Text = label, FontSize = 11, Opacity = 0.6 }, input } };

    private void RefreshStorage()
    {
        _storage.Text = _f.Session.IsReady
            ? $"Library: {_f.Session.RootPath}"
            : _f.Session.InitError is { } err ? err : "Library not open yet.";
        _retry.IsVisible = !_f.Session.IsReady && _f.Session.InitError is not null;
    }

    private void Show(string message)
    {
        _status.Text = message;
        _status.IsVisible = true;
    }

    private async Task RetryAsync()
    {
        if (_f.Session.IsReady || _busy) return;
        _busy = true;
        try { await _f.Session.InitializeAsync(); }
        catch (Exception ex) { Show($"Retry failed: {ex.Message}"); }
        finally { _busy = false; RefreshStorage(); }
    }

    private async Task PickFolderAsync()
    {
        string? path;
        try
        {
            path = await _f.Folder.PickFolderAsync();
        }
        catch (Exception ex)
        {
            Show($"Could not pick a folder: {ex.Message}");
            return;
        }

        if (path is null)
        {
#if ANDROID
            // The picker sent the user to the All-files-access toggle instead
            // of a folder UI — they come back and tap Choose folder again.
            if (OperatingSystem.IsAndroidVersionAtLeast(30)
                && !global::Android.OS.Environment.IsExternalStorageManager)
                Show("Android's \"All files access\" permission is required for a shared folder — enable it for ChordDesk, then tap Choose folder… again.");
#endif
            return;
        }
        if (await _f.Session.ChangeRootAsync(path)) Show($"Library opened at {path}");
        else Show(_f.Session.InitError ?? "Could not open that folder.");
        RefreshStorage();
    }

    private async Task UseDefaultAsync()
    {
        if (await _f.Session.ChangeRootAsync(Features.Library.LibrarySession.DefaultRoot)) Show("Using the default library folder.");
        else Show(_f.Session.InitError ?? "Could not open the default folder.");
        RefreshStorage();
    }

    private async Task ExportAsync()
    {
        if (_busy || !_f.Transfer.IsSupported) return;
        _busy = true;
        string? temp = null;
        try
        {
            temp = await _f.Session.ExportArchiveAsync();
            await using (var stream = File.OpenRead(temp))
            {
                var ok = await _f.Transfer.SaveArchiveAsync($"ChordDesk-library-{DateTime.Now:yyyy-MM-dd}.zip", stream);
                Show(ok ? "Library exported." : "Export cancelled.");
            }
        }
        catch (Exception ex)
        {
            Show($"Export failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
            if (temp is not null)
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    private async Task RestoreAsync()
    {
        if (_busy || !_f.Transfer.IsSupported) return;
        _busy = true;
        IPreparedLibraryRestore? prepared = null;
        try
        {
            await using var stream = await _f.Transfer.OpenArchiveAsync();
            if (stream is null) return;

            prepared = await _f.Session.PrepareRestoreAsync(stream);
            var detail = $"{prepared.SongCount} song(s), {prepared.SetlistCount} setlist(s)"
                + (prepared.Warnings.Count > 0 ? $"\n\nWarnings:\n• {string.Join("\n• ", prepared.Warnings)}" : string.Empty);
            if (!await _dialogOwner.DisplayAlertAsync("Replace the library?", $"{detail}\n\nThis replaces the current library — a rollback copy is kept beside it.", "Restore", "Cancel"))
                return;
            await _f.Session.ApplyRestoreAsync(prepared);
            prepared = null; // ownership moved to the applied restore
            Show("Library restored.");
        }
        catch (Exception ex)
        {
            Show($"Restore failed: {ex.Message}");
        }
        finally
        {
            prepared?.Dispose();
            _busy = false;
            RefreshStorage();
        }
    }

    private void SaveReaderDefaults()
    {
        if (double.TryParse(_fontSize.Text, out var font) && double.IsFinite(font)) _f.Preferences.FontSize = Math.Clamp(font, ReaderSettings.MinFontScale, ReaderSettings.MaxFontScale);
        if (double.TryParse(_scrollSpeed.Text, out var speed) && double.IsFinite(speed)) _f.Preferences.ScrollSpeed = Math.Clamp(speed, ReaderSettings.MinScrollSpeed, ReaderSettings.MaxScrollSpeed);
        if (double.TryParse(_pagedInterval.Text, out var seconds) && double.IsFinite(seconds)) _f.Preferences.PagedIntervalMs = (int)Math.Round(Math.Clamp(seconds, ReaderSettings.MinPagedSeconds, ReaderSettings.MaxPagedSeconds) * 1000);
        if (int.TryParse(_preferredPages.Text, out var pages)) _f.Preferences.PreferredPages = Math.Clamp(pages, ReaderSettings.MinPages, ReaderSettings.MaxPages);
        if (_naming.SelectedItem is string name && Enum.TryParse<ChordNaming>(name, out var naming)) _f.Preferences.ChordNaming = naming;
        _f.Preferences.Save();
        Show("Reader defaults saved.");
    }
}
