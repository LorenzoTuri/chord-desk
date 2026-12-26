namespace ChordDesk.App.Native.Android;

/// <summary>
/// Serializes Shell push navigation: rapid double-taps can't stack duplicate
/// pages, and runtime navigation failures surface as a native alert instead
/// of escaping to an unobserved task.
/// </summary>
internal static class NativeNavigation
{
    private static bool _navigating;

    public static async Task PushAsync(Page source, Page destination)
    {
        if (_navigating)
            return;
        _navigating = true;
        try
        {
            await source.Navigation.PushAsync(destination);
        }
        catch (Exception ex)
        {
            await source.DisplayAlertAsync("Navigation failed", ex.Message, "OK");
        }
        finally
        {
            _navigating = false;
        }
    }
}
