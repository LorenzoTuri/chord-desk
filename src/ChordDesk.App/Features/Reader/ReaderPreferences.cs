using System.Text.Json;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Features.Reader;

/// <summary>
/// A chart's saved reader view — page spread, font scale, chord naming,
/// paged/continuous mode, optional capo override (display only; the .cho
/// file is never touched), flat spelling, keep-awake (legacy; the reader
/// now always keeps the screen on while active), whether the tools strip
/// was open and chord simplification. Persisted per song id as JSON under
/// <c>reader.view.{id}</c>; <see cref="Simplify"/> defaults for older blobs.
/// </summary>
internal sealed record SongReaderViewState(
    int PreferredPages,
    double FontSize,
    ChordNaming Naming,
    bool Continuous,
    int? CapoOverride,
    bool PreferFlats,
    bool KeepAwake,
    bool ToolsOpen,
    bool Simplify = false);

/// <summary>
/// Reader preferences persisted between sessions (font size, chord naming,
/// auto-scroll speed/interval, preferred page count). Two kinds of per-song
/// overrides ride on top, keyed by chart id: the temporary transpose a
/// musician dialed in, and auto-scroll timing for that chart. Capo stays a
/// session-only display setting — it is never written to the .cho file.
/// </summary>
public sealed class ReaderPreferences
{
    private const string FontSizeKey = "reader.fontSize";
    private const string ScrollSpeedKey = "reader.scrollSpeed";
    private const string PagedIntervalKey = "reader.pagedIntervalMs";
    private const string PreferredPagesKey = "reader.preferredPages";
    private const string ChordNamingKey = "reader.chordNaming";

    private readonly IPreferences _preferences;

    public ReaderPreferences(IPreferences preferences)
    {
        _preferences = preferences;
        FontSize = preferences.Get(FontSizeKey, ReaderSettings.DefaultFontScale);
        ScrollSpeed = preferences.Get(ScrollSpeedKey, ReaderSettings.DefaultScrollSpeed);
        PagedIntervalMs = preferences.Get(PagedIntervalKey, ReaderSettings.DefaultPagedIntervalMs);
        PreferredPages = preferences.Get(PreferredPagesKey, ReaderSettings.DefaultPages);
        ChordNaming = Enum.TryParse(preferences.Get(ChordNamingKey, nameof(ChordNaming.Original)),
            out ChordNaming naming) ? naming : ChordNaming.Original;
    }

    public double FontSize { get; set; } = ReaderSettings.DefaultFontScale;
    public double ScrollSpeed { get; set; } = ReaderSettings.DefaultScrollSpeed; // px/sec in continuous mode
    public int PagedIntervalMs { get; set; } = ReaderSettings.DefaultPagedIntervalMs; // ms between paged auto-scroll steps
    public int PreferredPages { get; set; } = ReaderSettings.DefaultPages;
    public ChordNaming ChordNaming { get; set; } = ChordNaming.Original;

    public void Save()
    {
        _preferences.Set(FontSizeKey, FontSize);
        _preferences.Set(ScrollSpeedKey, ScrollSpeed);
        _preferences.Set(PagedIntervalKey, PagedIntervalMs);
        _preferences.Set(PreferredPagesKey, PreferredPages);
        _preferences.Set(ChordNamingKey, ChordNaming.ToString());
    }

    // ---- per-song transpose (display only; the file is never touched) ----

    public int GetTranspose(Guid songId) =>
        Math.Clamp(_preferences.Get(TransposeKey(songId), 0), -ReaderSettings.MaxTranspose, ReaderSettings.MaxTranspose);

    /// <summary>0 (or ±) clears the remembered offset for this chart.</summary>
    public void SetTranspose(Guid songId, int semitones)
    {
        if (semitones == 0)
            _preferences.Remove(TransposeKey(songId));
        else
            _preferences.Set(TransposeKey(songId), Math.Clamp(semitones, -ReaderSettings.MaxTranspose, ReaderSettings.MaxTranspose));
    }

    // ---- per-song auto-scroll overrides (null falls back to the globals) ----

    /// <summary>Effective paged delay for a chart: per-song override or the
    /// global <see cref="PagedIntervalMs"/>.</summary>
    public int GetPagedIntervalMs(Guid songId) =>
        _preferences.Get(PagedKey(songId), PagedIntervalMs);

    public double GetScrollSpeed(Guid songId) =>
        _preferences.Get(SpeedKey(songId), ScrollSpeed);

    /// <summary>Stores a per-song override; pass null to reset to the global.</summary>
    public void SetPagedIntervalMs(Guid songId, int? ms)
    {
        if (ms is null)
            _preferences.Remove(PagedKey(songId));
        else
            _preferences.Set(PagedKey(songId), Math.Clamp(ms.Value, ReaderSettings.MinPagedIntervalMs, ReaderSettings.MaxPagedIntervalMs));
    }

    public void SetScrollSpeed(Guid songId, double? pxPerSec)
    {
        if (pxPerSec is null)
            _preferences.Remove(SpeedKey(songId));
        else
            _preferences.Set(SpeedKey(songId), Math.Clamp(pxPerSec.Value, ReaderSettings.MinScrollSpeed, ReaderSettings.MaxScrollSpeed));
    }

    public bool HasSongOverrides(Guid songId) =>
        _preferences.ContainsKey(PagedKey(songId)) || _preferences.ContainsKey(SpeedKey(songId));

    // ---- per-song view state (JSON blob; globals remain the defaults) ----

    /// <summary>The saved view for a chart, or one built from the current
    /// globals when nothing was stored (bool flags off, no capo override).
    /// Stored values are clamped on the way out; corrupt JSON falls back to
    /// defaults.</summary>
    internal SongReaderViewState GetSongView(Guid songId)
    {
        var defaults = new SongReaderViewState(PreferredPages, FontSize, ChordNaming,
            Continuous: false, CapoOverride: null, PreferFlats: false, KeepAwake: false, ToolsOpen: false);
        var raw = _preferences.Get<string?>(ViewKey(songId), null);
        if (string.IsNullOrWhiteSpace(raw))
            return defaults;
        try
        {
            var stored = JsonSerializer.Deserialize<SongReaderViewState>(raw);
            if (stored is null)
                return defaults;
            return stored with
            {
                PreferredPages = Math.Clamp(stored.PreferredPages, ReaderSettings.MinPages, ReaderSettings.MaxPages),
                FontSize = double.IsFinite(stored.FontSize) ? Math.Clamp(stored.FontSize, ReaderSettings.MinFontScale, ReaderSettings.MaxFontScale) : defaults.FontSize,
                Naming = Enum.IsDefined(stored.Naming) ? stored.Naming : defaults.Naming,
                CapoOverride = stored.CapoOverride is { } c ? Math.Clamp(c, ReaderSettings.MinCapo, ReaderSettings.MaxCapo) : null,
            };
        }
        catch (JsonException)
        {
            return defaults;
        }
    }

    internal void SetSongView(Guid songId, SongReaderViewState settings) =>
        _preferences.Set(ViewKey(songId), JsonSerializer.Serialize(settings));

    private static string ViewKey(Guid id) => $"reader.view.{id:N}";
    private static string TransposeKey(Guid id) => $"reader.transpose.{id:N}";
    private static string PagedKey(Guid id) => $"reader.paged.{id:N}";
    private static string SpeedKey(Guid id) => $"reader.speed.{id:N}";
}
