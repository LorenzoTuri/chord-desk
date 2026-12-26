using ChordDesk.Core.Songs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChordDesk.Metadata.MusicBrainz;

/// <summary>Registers the opt-in MusicBrainz metadata lookup.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>Adds <see cref="ISongMetadataLookup"/> backed by MusicBrainz.
    /// TryAdd keeps a caller-supplied (or test) implementation in place.</summary>
    public static IServiceCollection AddMusicBrainzMetadata(this IServiceCollection services)
    {
        services.TryAddSingleton<ISongMetadataLookup>(static _ => new MusicBrainzSongMetadataLookup());
        return services;
    }
}
