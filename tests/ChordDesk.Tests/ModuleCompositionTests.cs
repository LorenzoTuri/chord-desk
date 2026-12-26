using ChordDesk.Core.Import;
using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;
using ChordDesk.Importers.AccordiESpartiti;
using ChordDesk.Importers.Web;
using ChordDesk.Storage.FileSystem;
using ChordDesk.Metadata.MusicBrainz;
using ChordDesk.Sync.FileSystem;
using Microsoft.Extensions.DependencyInjection;

namespace ChordDesk.Tests;

/// <summary>
/// Module registration seams: TryAdd/Enumerable semantics, override points
/// and per-root storage instances — no network, no real library roots.
/// </summary>
public class ModuleCompositionTests
{
    private static ServiceCollection Modules(ServiceCollection? services = null)
    {
        services ??= new ServiceCollection();
        services
            .AddFileLibraryStorage()
            .AddFileSystemSync()
            .AddWebSheetImport()
            .AddAccordiESpartitiImporter()
            .AddMusicBrainzMetadata();
        return services;
    }

    [Fact]
    public void Registrations_resolve_the_neutral_interfaces()
    {
        using var provider = Modules().BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IWebSheetImporter>());
        Assert.NotNull(provider.GetRequiredService<IHtmlSheetFetcher>());
        Assert.NotNull(provider.GetRequiredService<ISongMetadataLookup>());
        Assert.NotNull(provider.GetRequiredService<ILibraryStorageFactory>());
        Assert.NotNull(provider.GetRequiredService<IFolderLibraryExchange>());
        var staged = provider.GetRequiredService<IStagedFolderLibraryExchange>();
        Assert.Same(provider.GetRequiredService<IFolderLibraryExchange>(), staged); // one instance backs both contracts
    }

    [Fact]
    public void Registering_twice_adds_no_duplicates()
    {
        var services = Modules();
        services
            .AddFileLibraryStorage()
            .AddFileSystemSync()
            .AddWebSheetImport()
            .AddAccordiESpartitiImporter()
            .AddMusicBrainzMetadata(); // second pass must be a no-op

        using var provider = services.BuildServiceProvider();
        Assert.Single(provider.GetServices<ISongMetadataLookup>());
        Assert.Single(provider.GetServices<IHtmlSheetFetcher>());
        Assert.Single(provider.GetServices<IWebSheetImporter>());
        Assert.Single(provider.GetServices<ILibraryStorageFactory>());
        Assert.Single(provider.GetServices<IFolderLibraryExchange>());
        Assert.Single(provider.GetServices<IStagedFolderLibraryExchange>());
        Assert.Single(provider.GetServices<ISheetSourceAdapter>()); // TryAddEnumerable dedupes the type
    }

    [Fact]
    public void A_caller_supplied_lookup_is_not_replaced()
    {
        var services = new ServiceCollection();
        var fake = new FakeLookup();
        services.AddSingleton<ISongMetadataLookup>(fake);
        Modules(services);

        using var provider = services.BuildServiceProvider();
        Assert.Same(fake, provider.GetRequiredService<ISongMetadataLookup>());
        Assert.Single(provider.GetServices<ISongMetadataLookup>());
    }

    [Fact]
    public void Storage_factory_creates_independent_root_scoped_instances()
    {
        using var provider = Modules().BuildServiceProvider();
        var factory = provider.GetRequiredService<ILibraryStorageFactory>();

        var rootA = Path.Combine(Path.GetTempPath(), "cd-modtest-a");
        var rootB = Path.Combine(Path.GetTempPath(), "cd-modtest-b");
        using var a = factory.Create(rootA);
        using var b = factory.Create(rootA);
        using var c = factory.Create(rootB);

        Assert.NotSame(a, b);
        Assert.NotSame(a, c);
        Assert.Same(factory, provider.GetRequiredService<ILibraryStorageFactory>()); // the factory itself is the singleton
    }

    private sealed class FakeLookup : ISongMetadataLookup
    {
        public Task<IReadOnlyList<RecordingSuggestion>> FindAsync(
            string title, string? artist, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecordingSuggestion>>(Array.Empty<RecordingSuggestion>());
    }
}
