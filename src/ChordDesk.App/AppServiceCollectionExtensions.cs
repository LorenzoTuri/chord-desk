using ChordDesk.App.Features.Library;
using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Reader;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Features.Sheets;
using ChordDesk.App.Features.Sync;
using ChordDesk.App.Features.Transfer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChordDesk.App;

/// <summary>
/// Cross-platform app services: preferences, session state singletons and the
/// Null platform fallbacks. Target-specific registrations
/// (<c>AddChordDeskWindows</c> / <c>AddChordDeskAndroid</c>) are applied after
/// this and replace the fallbacks.
/// </summary>
public static class AppServiceCollectionExtensions
{
    public static IServiceCollection AddChordDeskApp(this IServiceCollection services)
    {
        services.TryAddSingleton<IPreferences>(_ => Preferences.Default);
        services.TryAddSingleton<LibrarySession>();
        services.TryAddSingleton<ReaderPreferences>();
        services.TryAddSingleton<AppearancePreferences>();
        services.TryAddSingleton<SyncPreferences>();
        services.TryAddSingleton<FolderExchangeMonitor>();
        services.TryAddSingleton<IChartPrintService, NullChartPrintService>();
        services.TryAddSingleton<IFolderPicker, NullFolderPicker>();
        services.TryAddSingleton<ITransferPicker, NullTransferPicker>();
        services.TryAddSingleton<IChartImageClipboard, NullChartImageClipboard>();
        return services;
    }
}
