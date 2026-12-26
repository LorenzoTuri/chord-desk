using ChordDesk.Core.Import;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChordDesk.Importers.AccordiESpartiti;

/// <summary>Registers the accordiespartiti.it source adapter.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Adds <see cref="AccordiESpartitiSheetAdapter"/> to the adapter
    /// set — TryAddEnumerable keeps other adapters and repeat calls safe —
    /// and the labeled site-search provider (<see cref="ISheetSourceSearch"/>).</summary>
    public static IServiceCollection AddAccordiESpartitiImporter(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISheetSourceAdapter, AccordiESpartitiSheetAdapter>());
        services.TryAddSingleton<ISheetSourceSearch, AccordiESpartitiSearch>();
        return services;
    }
}
