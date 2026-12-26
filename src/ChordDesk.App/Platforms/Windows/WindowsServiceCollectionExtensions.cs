using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Features.Sheets;
using ChordDesk.App.Features.Transfer;
using ChordDesk.Sync.GoogleDrive.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace ChordDesk.App.Platforms.Windows;

/// <summary>Windows platform-native implementations (WebView2 print, pickers).</summary>
public static class WindowsServiceCollectionExtensions
{
    public static IServiceCollection AddChordDeskWindows(this IServiceCollection services)
    {
        services.AddSingleton<IChartPrintService, WindowsChartPrintService>();
        services.AddSingleton<IFolderPicker, WindowsFolderPicker>();
        services.AddSingleton<ITransferPicker, WindowsTransferPicker>();
        services.AddSingleton<IChartImageClipboard, WindowsChartImageClipboard>();
        services.AddSingleton<IGoogleDriveAccessTokenSource, WindowsGoogleDriveAccessTokenSource>();
        return services;
    }
}
