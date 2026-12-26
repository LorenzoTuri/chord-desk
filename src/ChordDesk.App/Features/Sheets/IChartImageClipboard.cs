namespace ChordDesk.App.Features.Sheets;

/// <summary>
/// Reads a PNG image off the system clipboard for chart embedding.
/// Implementations are platform services; the null fallback reports the
/// capability as absent. Returned bytes are always a PNG the caller still
/// validates through <see cref="ChordDesk.Core.Songs.ChordProInlineImage"/>.
/// </summary>
public interface IChartImageClipboard
{
    bool IsSupported { get; }

    /// <summary>
    /// PNG bytes ready for embedding, or null when the clipboard holds no
    /// bitmap, the source is too large to decode safely, or the result
    /// cannot be squeezed under the embed size limit.
    /// </summary>
    Task<byte[]?> ReadPngAsync();
}

public sealed class NullChartImageClipboard : IChartImageClipboard
{
    public bool IsSupported => false;

    public Task<byte[]?> ReadPngAsync() => Task.FromResult<byte[]?>(null);
}
