using System.Text.RegularExpressions;

namespace ChordDesk.Core.Songs;

/// <summary>The block notations ChordDesk understands: guitar TAB and
/// chord grids.</summary>
public enum ChordProNotationKind { None, Tab, Grid }

/// <summary>
/// Recognition for ChordPro notation block delimiters —
/// <c>{start_of_tab}/{sot}</c>, <c>{start_of_grid}/{sog}</c> and their
/// <c>end_of_*</c>/<c>eo*</c> terminators. A line must be a complete
/// directive (anchored braces, optional <c>:</c> or whitespace argument);
/// only the matching terminator closes a block, so a mismatched end marker
/// inside a block is just literal content. Long and short names match
/// case-insensitively.
/// </summary>
public static partial class ChordProNotation
{
    /// <summary>True when <paramref name="trimmed"/> is a complete
    /// <c>{start_of_tab…}</c>/<c>{sot…}</c> or <c>{start_of_grid…}</c>/<c>{sog…}</c>
    /// directive; <paramref name="arguments"/> carries the text after the
    /// directive name (colon or whitespace separated, trimmed).</summary>
    public static bool TryStart(string trimmed, out ChordProNotationKind kind, out string arguments)
    {
        kind = ChordProNotationKind.None;
        arguments = string.Empty;
        var directive = Directive().Match(trimmed);
        if (!directive.Success)
            return false;
        kind = directive.Groups[1].Value.ToLowerInvariant() switch
        {
            "start_of_tab" or "sot" => ChordProNotationKind.Tab,
            "start_of_grid" or "sog" => ChordProNotationKind.Grid,
            _ => ChordProNotationKind.None,
        };
        if (kind == ChordProNotationKind.None)
            return false;
        arguments = directive.Groups[2].Success ? directive.Groups[2].Value : string.Empty;
        return true;
    }

    /// <summary>True when <paramref name="trimmed"/> is the complete end
    /// directive that terminates <paramref name="kind"/> — a stray end
    /// marker for the other notation does not close the block.</summary>
    public static bool IsEnd(string trimmed, ChordProNotationKind kind)
    {
        var directive = Directive().Match(trimmed);
        if (!directive.Success)
            return false;
        var name = directive.Groups[1].Value;
        return kind switch
        {
            ChordProNotationKind.Tab => name.Equals("end_of_tab", StringComparison.OrdinalIgnoreCase)
                || name.Equals("eot", StringComparison.OrdinalIgnoreCase),
            ChordProNotationKind.Grid => name.Equals("end_of_grid", StringComparison.OrdinalIgnoreCase)
                || name.Equals("eog", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    // Complete `{name}` / `{name: args}` / `{name args}` — one physical
    // line, anchored at both ends.
    [GeneratedRegex(@"^\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*(?::\s*|\s+)?(.*?)\s*\}$")]
    private static partial Regex Directive();
}
