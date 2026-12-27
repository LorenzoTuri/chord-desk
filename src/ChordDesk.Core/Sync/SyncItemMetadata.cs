using System.Text.Json;

namespace ChordDesk.Core.Sync;

/// <summary>The portable kinds a provider may carry per item.</summary>
public enum SyncItemKind
{
    Song,
    Setlist,
}

/// <summary>
/// One item's portable sync metadata — the fields a provider stores beside
/// an item so another device can compare without downloading content. All
/// values are provider-neutral and portable across platforms.
/// </summary>
/// <param name="Kind">Which library item the metadata describes.</param>
/// <param name="ItemId">The item's stable identity.</param>
/// <param name="ChangedAtUtc">When the content version was recorded —
/// paired with <see cref="ContentFingerprint"/>: both present or both
/// absent. A REAL date is recorded by a save or arrived with an imported
/// item; a synthesized export sidecar carries the legacy file mtime as a
/// best-effort estimate. Either way it is display-only — sync compares
/// content bytes, never clocks.</param>
/// <param name="ContentFingerprint">Opaque nonblank content stamp (≤256
/// chars) — treated as bytes, never interpreted. The only recognized
/// shape is the first-party <c>sha256:</c> stamp from
/// <see cref="SyncItemMetadataCodec.StampForContent"/>; a first-party
/// stamp that no longer matches the item's content marks the paired
/// instant as stale (an external edit happened after it).</param>
/// <param name="Properties">Optional bag of logical item metadata (keys →
/// arbitrary JSON). Never carries auth tokens, account details, or local
/// paths — it travels verbatim with the item.</param>
/// <param name="Resources">Songs only — the flat safe leaf names of the
/// companion files the chart references (PNG images and MP3 audio), the
/// same list <c>SongResources.ReferencedFiles</c> produces. Declared so a
/// device can recognize companion files before fetching them — it never
/// authorizes deleting or owning a file on its own. <c>null</c> (or a
/// sidecar without the key) means "unknown", not "none".</param>
public sealed record SyncItemMetadata(
    SyncItemKind Kind,
    Guid ItemId,
    DateTimeOffset? ChangedAtUtc,
    string? ContentFingerprint,
    IReadOnlyDictionary<string, JsonElement>? Properties = null,
    IReadOnlyList<string>? Resources = null);
