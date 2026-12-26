using ChordDesk.Core.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChordDesk.Storage.FileSystem;

/// <summary>Registers the file-backed library storage module.</summary>
public static class StorageServiceCollectionExtensions
{
    /// <summary>Adds <see cref="ILibraryStorageFactory"/>; storage instances
    /// themselves are created per root and owned by the session. On Android the
    /// bootstrap passes <c>FileSystem.AppDataDirectory</c> as the reparse-check
    /// boundary — other platforms leave it null and check ancestors to fs root.</summary>
    public static IServiceCollection AddFileLibraryStorage(this IServiceCollection services, string? appPrivateDirectory = null)
    {
        services.TryAddSingleton<ILibraryStorageFactory>(_ => new FileLibraryStorageFactory(
            string.IsNullOrWhiteSpace(appPrivateDirectory) ? null : new[] { appPrivateDirectory }));
        return services;
    }

    /// <summary>
    /// Boundary-list variant (Android: app-private directory + shared
    /// external-storage root). The chosen root must be a strict descendant of
    /// one boundary — anything else throws at <c>Create</c>.
    /// </summary>
    public static IServiceCollection AddFileLibraryStorageForBoundaries(
        this IServiceCollection services, IReadOnlyList<string> allowedBoundaries)
    {
        services.TryAddSingleton<ILibraryStorageFactory>(_ => new FileLibraryStorageFactory(allowedBoundaries));
        return services;
    }
}
