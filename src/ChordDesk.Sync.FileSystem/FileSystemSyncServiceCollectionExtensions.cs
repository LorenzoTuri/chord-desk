using ChordDesk.Core.Library;
using ChordDesk.Core.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChordDesk.Sync.FileSystem;

/// <summary>Folder-exchange registrations: the provider is stateless — the
/// active <see cref="ILibraryStorage"/> is supplied per call.</summary>
public static class FileSystemSyncServiceCollectionExtensions
{
    public static IServiceCollection AddFileSystemSync(this IServiceCollection services)
    {
        // One stateless instance backs both contracts — the staged variant is
        // the same provider with the partner-marker requirement relaxed for
        // provider-owned scratch. TryAdd keeps a caller's override intact.
        services.TryAddSingleton<FolderLibraryExchange>();
        services.TryAddSingleton<IFolderLibraryExchange>(
            sp => sp.GetRequiredService<FolderLibraryExchange>());
        services.TryAddSingleton<IStagedFolderLibraryExchange>(
            sp => sp.GetRequiredService<FolderLibraryExchange>());
        return services;
    }
}
