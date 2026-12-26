namespace ChordDesk.App.Features.Reader;

/// <summary>Defaults and bounds shared by the reader UI and settings.</summary>
internal static class ReaderSettings
{
    public const double DefaultFontScale = 1.0;
    public const double MinFontScale = 0.6;
    public const double MaxFontScale = 2.4;
    public const double DefaultScrollSpeed = 50.0;
    public const double MinScrollSpeed = 10.0;
    public const double MaxScrollSpeed = 2000.0;
    public const int DefaultPages = 2;
    public const int MinPages = 1;
    public const int MaxPages = 3;
    public const int DefaultPagedSeconds = 6;
    public const int MinPagedSeconds = 1;
    public const int MaxPagedSeconds = 60;
    public const int DefaultPagedIntervalMs = DefaultPagedSeconds * 1000;
    public const int MinPagedIntervalMs = MinPagedSeconds * 1000;
    public const int MaxPagedIntervalMs = MaxPagedSeconds * 1000;
    public const int MaxTranspose = 12;
    public const int MinCapo = 0;
    public const int MaxCapo = 12;
}
