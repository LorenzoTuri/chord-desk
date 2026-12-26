using ChordDesk.Core.Library;
using ChordDesk.Core.Sync;
using ChordDesk.Sync.GoogleDrive.Authentication;
using ChordDesk.Sync.GoogleDrive.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChordDesk.Sync.GoogleDrive;

/// <summary>Composition for the read-only Drive discovery seam.</summary>
public static class GoogleDriveServiceCollectionExtensions
{
    /// <summary>
    /// One shared discovery/setup adapter for the app lifetime: a dedicated
    /// no-redirect <see cref="HttpClient"/> (bounded request setup) plus the
    /// platform's token source — which the platform registration must already
    /// supply. The same instance backs <see cref="ISyncDestinationDiscovery"/>
    /// and <see cref="ISyncDestinationSetup"/>.
    /// </summary>
    public static IServiceCollection AddGoogleDriveDiscovery(this IServiceCollection services)
    {
        services.TryAddSingleton<GoogleDriveDestinationDiscovery>(sp => new GoogleDriveDestinationDiscovery(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(30),
            },
            sp.GetRequiredService<IGoogleDriveAccessTokenSource>()));
        services.TryAddSingleton<ISyncDestinationDiscovery>(
            sp => sp.GetRequiredService<GoogleDriveDestinationDiscovery>());
        services.TryAddSingleton<ISyncDestinationSetup>(
            sp => sp.GetRequiredService<GoogleDriveDestinationDiscovery>());
        services.TryAddSingleton<ISyncInitialArchiveWriter>(
            sp => sp.GetRequiredService<GoogleDriveDestinationDiscovery>());
        // The ZIP exchange gets its own no-redirect client: a whole preview
        // or upload can stream ~100 MiB, so the 30-second discovery timeout
        // must not cut it — one 3-minute budget per request, cancellation
        // still wins.
        services.TryAddSingleton<IDriveLibraryExchange>(sp => new GoogleDriveLibraryExchange(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromMinutes(3),
            },
            sp.GetRequiredService<IGoogleDriveAccessTokenSource>(),
            sp.GetRequiredService<ILibraryStorageFactory>(),
            sp.GetRequiredService<IFolderLibraryExchange>(),
            sp.GetRequiredService<IStagedFolderLibraryExchange>()));
        return services;
    }
}
