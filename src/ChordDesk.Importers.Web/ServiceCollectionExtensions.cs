using ChordDesk.Core.Import;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChordDesk.Importers.Web;

/// <summary>Registers the web import pipeline (fetcher + importer).</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Adds <see cref="IHtmlSheetFetcher"/> and
    /// <see cref="IWebSheetImporter"/>. Site adapters are contributed
    /// separately via <c>TryAddEnumerable</c> in each adapter module.</summary>
    public static IServiceCollection AddWebSheetImport(this IServiceCollection services)
    {
        services.TryAddSingleton<IHtmlSheetFetcher, HttpSheetFetcher>();
        services.TryAddSingleton<IWebSheetImporter, WebSheetImporter>();
        return services;
    }
}
