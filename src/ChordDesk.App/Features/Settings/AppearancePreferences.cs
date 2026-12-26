namespace ChordDesk.App.Features.Settings;

/// <summary>
/// Persisted light/dark/system appearance for this install — remembered per
/// device, applied live through <see cref="Application.UserAppTheme"/>. The
/// default preserves each platform's earlier behavior: Windows always ran a
/// forced-light chrome, Android followed the system.
/// </summary>
public sealed class AppearancePreferences(IPreferences preferences)
{
    private const string ThemeKey = "ChordDesk.Appearance.Theme";
#if WINDOWS
    private const string DefaultTheme = "light";
#else
    private const string DefaultTheme = "system";
#endif

    /// <summary>The remembered choice, normalized to a MAUI theme.</summary>
    public AppTheme Theme => preferences.Get(ThemeKey, DefaultTheme) switch
    {
        "light" => AppTheme.Light,
        "dark" => AppTheme.Dark,
        "system" => AppTheme.Unspecified,
        _ => DefaultTheme == "light" ? AppTheme.Light : AppTheme.Unspecified,
    };

    /// <summary>Persists an explicit stable string and applies the
    /// normalized value to the running app immediately.</summary>
    public void SetTheme(AppTheme theme)
    {
        preferences.Set(ThemeKey, theme switch
        {
            AppTheme.Light => "light",
            AppTheme.Dark => "dark",
            _ => "system",
        });
        if (Application.Current is { } application)
            application.UserAppTheme = Theme;
    }
}
