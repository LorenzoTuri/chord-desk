using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Features.Transfer;
using ChordDesk.Sync.GoogleDrive.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace ChordDesk.App.Platforms.Android;

/// <summary>Android platform-native implementations (PrintManager print, transfer picker).</summary>
public static class AndroidServiceCollectionExtensions
{
    public static IServiceCollection AddChordDeskAndroid(this IServiceCollection services)
    {
        services.AddSingleton<IChartPrintService, AndroidChartPrintService>();
        services.AddSingleton<IFolderPicker, AndroidLibraryFolderPicker>();
        services.AddSingleton<ITransferPicker, AndroidTransferPicker>();
        services.AddSingleton<IGoogleDriveAccessTokenSource, AndroidGoogleDriveAccessTokenSource>();
        return services;
    }
}
