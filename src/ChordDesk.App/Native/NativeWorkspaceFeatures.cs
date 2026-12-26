using ChordDesk.App.Features.Library;
using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Reader;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Features.Sheets;
using ChordDesk.App.Features.Sync;
using ChordDesk.App.Features.Transfer;
using ChordDesk.Core.Import;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;
using Microsoft.Maui.Storage;

namespace ChordDesk.App.Native;

/// <summary>
/// Typed bag of the existing app services the native workspace pages need —
/// passed to pages by constructor, never resolved through a locator.
/// </summary>
internal sealed class NativeWorkspaceFeatures(
    LibrarySession Session,
    IWebSheetImporter Web,
    ISheetSourceSearch Search,
    ISongMetadataLookup Metadata,
    IFolderPicker Folder,
    ITransferPicker Transfer,
    ReaderPreferences Preferences,
    IChartPrintService Print,
    IChartImageClipboard Clipboard,
    ISyncDestinationDiscovery DriveDiscovery,
    ISyncDestinationSetup DriveSetup,
    ISyncInitialArchiveWriter DriveWriter,
    IPreferences AppPreferences,
    SyncPreferences SyncSettings,
    FolderExchangeMonitor FolderMonitor,
    AppearancePreferences Appearance)
{
    public LibrarySession Session { get; } = Session;
    public IWebSheetImporter Web { get; } = Web;
    public ISheetSourceSearch Search { get; } = Search;
    public ISongMetadataLookup Metadata { get; } = Metadata;
    public IFolderPicker Folder { get; } = Folder;
    public ITransferPicker Transfer { get; } = Transfer;
    public ReaderPreferences Preferences { get; } = Preferences;
    public IChartPrintService Print { get; } = Print;
    public IChartImageClipboard Clipboard { get; } = Clipboard;
    public ISyncDestinationDiscovery DriveDiscovery { get; } = DriveDiscovery;
    public ISyncDestinationSetup DriveSetup { get; } = DriveSetup;
    public ISyncInitialArchiveWriter DriveWriter { get; } = DriveWriter;
    public IPreferences AppPreferences { get; } = AppPreferences;
    public SyncPreferences SyncSettings { get; } = SyncSettings;
    public FolderExchangeMonitor FolderMonitor { get; } = FolderMonitor;
    public AppearancePreferences Appearance { get; } = Appearance;
}
