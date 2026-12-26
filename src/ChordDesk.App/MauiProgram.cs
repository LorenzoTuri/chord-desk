using ChordDesk.Importers.AccordiESpartiti;
using ChordDesk.Importers.Web;
using ChordDesk.Storage.FileSystem;
using ChordDesk.Metadata.MusicBrainz;
using ChordDesk.Sync.FileSystem;
using ChordDesk.Sync.GoogleDrive;
using ChordDesk.App.Native;
using Microsoft.Extensions.Logging;
#if WINDOWS
using ChordDesk.App.Platforms.Windows;
#elif ANDROID
using ChordDesk.App.Platforms.Android;
#endif

namespace ChordDesk.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
#if WINDOWS
        // Unpackaged WebView2 would default its profile to a folder beside the
        // exe; keep it outside the install directory and the Data library.
        // Must be set before the WebView host is created.
        Environment.SetEnvironmentVariable(
            "WEBVIEW2_USER_DATA_FOLDER",
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ChordDesk",
                "WebView2"));
#endif

        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
#if WINDOWS
            // Explorer chrome: real WinUI TabView/CommandBar/NavigationView
            // elements hosted inside the MAUI tree.
            .ConfigureMauiHandlers(handlers =>
                handlers.AddHandler<Native.Windows.WindowsChromeHost, Native.Windows.WindowsChromeHandler>())
#endif
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
            });

        // Native workspace — MAUI controls; the chart surface is the only WebView.
        builder.Services.AddNativeWorkspace();

        // Composition root — feature modules only; each owns its registrations.
        builder.Services.AddChordDeskApp();
#if ANDROID
        // Bound reparse checks at OS-provided dirs: app-private always, plus
        // the shared-storage root for the opt-in All-files-access folder.
        var boundaries = new List<string> { FileSystem.AppDataDirectory };
#pragma warning disable CA1422 // canonical shared-storage root — see AndroidLibraryFolderPicker
        var sharedRoot = Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath;
#pragma warning restore CA1422
        if (!string.IsNullOrEmpty(sharedRoot))
            boundaries.Add(sharedRoot);
        builder.Services.AddFileLibraryStorageForBoundaries(boundaries);
#else
        builder.Services.AddFileLibraryStorage();
#endif
        builder.Services
            .AddFileSystemSync()
            .AddWebSheetImport()
            .AddAccordiESpartitiImporter()
            .AddMusicBrainzMetadata();

#if WINDOWS
        builder.Services.AddChordDeskWindows();
#elif ANDROID
        builder.Services.AddChordDeskAndroid();
#endif
        // After the platform registrations so the token source resolves.
        builder.Services.AddGoogleDriveDiscovery();
        // Any other target keeps the Null service fallbacks from AddChordDeskApp.

#if DEBUG
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }
}
