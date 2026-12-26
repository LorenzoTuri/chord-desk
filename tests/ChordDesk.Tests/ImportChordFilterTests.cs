using ChordDesk.Core.Import;

namespace ChordDesk.Tests;

/// <summary>
/// ImportChordFilter — the "Include chords" off path: lyrics-only stripping
/// that removes recognizable chord markers but never rewrites directives,
/// bracketed prose, escapes, whitespace or line endings.
/// </summary>
public class ImportChordFilterTests
{
    private static ImportDraft DraftOf(string body, string title = "T") =>
        PasteSheetImporter.FromChordPro($"{{title: {title}}}\n\n{body}", "t.cho");

    [Fact]
    public void Include_true_returns_the_same_draft_untouched()
    {
        var draft = DraftOf("[Am]Words [G]here\n", "Keep");

        Assert.Same(draft, ImportChordFilter.Apply(draft, true));
        Assert.Equal("Keep", draft.Document.Metadata.Title);
    }

    [Fact]
    public void Nothing_to_strip_keeps_the_same_instance()
    {
        var draft = DraftOf("just plain lyrics\nno chords here\n");

        Assert.Same(draft, ImportChordFilter.Apply(draft, false));
    }

    [Fact]
    public void Inline_chords_strip_lyrics_and_spacing_stay()
    {
        var draft = DraftOf("Twinkle [C]twi[G]nkle [Am]little star\n");

        var stripped = ImportChordFilter.Apply(draft, false);

        Assert.Equal("Twinkle twinkle little star\n", stripped.Document.Body);
        Assert.Equal("T", stripped.Document.Metadata.Title);   // metadata unchanged
        Assert.Equal(draft.Provenance, stripped.Provenance);   // provenance unchanged
        Assert.Equal(draft.Document.Id, stripped.Document.Id); // identity unchanged
    }

    [Fact]
    public void Slash_and_italian_chords_strip_too()
    {
        var draft = DraftOf("[G/B]walk [Do]on [Rem7]by\n");

        var stripped = ImportChordFilter.Apply(draft, false);

        Assert.Equal("walk on by\n", stripped.Document.Body);
    }

    [Fact]
    public void Chord_only_lines_disappear_but_their_words_do_not()
    {
        var draft = DraftOf("[G] [C] [Am]\nWords here\n");

        var stripped = ImportChordFilter.Apply(draft, false);

        Assert.Equal("Words here\n", stripped.Document.Body);
    }

    [Fact]
    public void Aligned_bare_chord_rows_drop_single_A_stays_lyrics()
    {
        // aligned chord-over-lyrics text can sit raw in a file body
        var draft = DraftOf("G          C    Am\nAmazing grace\nA\n");

        var stripped = ImportChordFilter.Apply(draft, false);

        Assert.Equal("Amazing grace\nA\n", stripped.Document.Body);
    }

    [Fact]
    public void Directives_sections_escapes_blank_lines_and_crlf_survive()
    {
        var draft = DraftOf("{comment: Chorus}\n[Verse]\n[Dance] the night away \\[C]\n\nMore [Am]words\r\n");

        var stripped = ImportChordFilter.Apply(draft, false);

        Assert.Equal("{comment: Chorus}\n[Verse]\n[Dance] the night away \\[C]\n\nMore words\r\n",
            stripped.Document.Body);
    }

    [Fact]
    public void Aligned_paste_converted_then_stripped_leaves_lyrics()
    {
        // the aligned importer folds chord rows into bracketed markers first
        var outcome = PasteSheetImporter.Parse("G          C\nAmazing grace\n");
        Assert.NotNull(outcome.Draft);

        var stripped = ImportChordFilter.Apply(outcome.Draft!, false);

        Assert.DoesNotContain('[', stripped.Document.Body);
        Assert.Contains("Amazing grace", stripped.Document.Body);
    }
}
