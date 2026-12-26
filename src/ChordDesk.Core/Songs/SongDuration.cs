namespace ChordDesk.Core.Songs;

/// <summary>
/// Duration text <-> seconds. Accepted input: positive integer seconds,
/// <c>m:ss</c> or <c>h:mm:ss</c>. <see cref="Format"/> always emits
/// <c>m:ss</c>/<c>h:mm:ss</c> — the canonical <c>{duration:}</c> form.
/// </summary>
public static class SongDuration
{
    public static bool TryParse(string? raw, out int seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        raw = raw.Trim();

        if (int.TryParse(raw, out var plain))
        {
            if (plain <= 0)
                return false;
            seconds = plain;
            return true;
        }

        var parts = raw.Split(':');
        if (parts.Length is < 2 or > 3)
            return false;
        var values = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 || part.Any(c => !char.IsAsciiDigit(c))
                || !int.TryParse(part, out var v))
            {
                return false;
            }
            values[3 - parts.Length + i] = v;
        }

        if (values[1] > 59 || values[2] > 59)
            return false;
        seconds = values[0] * 3600 + values[1] * 60 + values[2];
        return seconds > 0;
    }

    public static string Format(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        var h = seconds / 3600;
        var m = (seconds % 3600) / 60;
        var s = seconds % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m}:{s:D2}";
    }
}
