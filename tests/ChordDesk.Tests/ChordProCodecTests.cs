using ChordDesk.Core.Identity;
using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

public class ChordProCodecTests
{
    private const string RichSource = """
        {title: Café Chansons}
        {artist: Björk Band}
        {album: Nights}
        {year: 2019}
        {copyright: Demo Only}
        {key: Am}
        {capo: 2}
        {tempo: 92}
        {composer: Anaïs Plume}
        {lyricist: René Maré}
        {arranger: Sol Iste}
        {meta: tag ballad}
        {meta: tag live}
        {meta: credit street press}
        {meta: tuning standard}
        {meta: notes play softly}
        {meta: source_url https://example.test/sheet}
        {x_custom_directive: keep me}
        {comment_italic: preserved comment}
        {meta: unknownthing keeps this}
        {highlight: preserve me too}

        [C]Líne one [G]with chórds — 
        {soc}
        Chorus stays in the body
        {new_song}
        [Am] [F] [C]
        """;

    [Fact]
    public void Parse_maps_typed_metadata_and_preserves_body_verbatim()
    {
        var doc = ChordProCodec.Parse(RichSource, "cafe.cho");

        Assert.Equal("Café Chansons", doc.Metadata.Title);
        Assert.Equal("Björk Band", doc.Metadata.Artist);
        Assert.Equal("Nights", doc.Metadata.Album);
        Assert.Equal("2019", doc.Metadata.Year);
        Assert.Equal("Demo Only", doc.Metadata.Copyright);
        Assert.Equal("Am", doc.Metadata.Key);
        Assert.Equal(2, doc.Metadata.Capo);
        Assert.Equal("92", doc.Metadata.Tempo);
        Assert.Equal("standard", doc.Metadata.Tuning);
        Assert.Equal("play softly", doc.Metadata.Notes);
        Assert.Equal("https://example.test/sheet", doc.Metadata.SourceUrl);
        Assert.Equal(new[] { "ballad", "live" }, doc.Metadata.Tags);
        Assert.Equal(new[] { "street press" }, doc.Metadata.Credits);
        Assert.Equal(new[] { "Anaïs Plume" }, doc.Metadata.Composers);
        Assert.Equal(new[] { "René Maré" }, doc.Metadata.Lyricists);
        Assert.Equal(new[] { "Sol Iste" }, doc.Metadata.Arrangers);

        // Body starts at the first body-start directive — section/comment
        // directives before the first lyric belong to the body verbatim.
        Assert.Equal(RichSource[RichSource.IndexOf("{comment_italic")..], doc.Body);
    }

    [Fact]
    public void Parse_preserves_unsupported_header_directives_verbatim()
    {
        var doc = ChordProCodec.Parse(RichSource, "cafe.cho");

        Assert.Equal(new[] { "{x_custom_directive: keep me}" }, doc.UnknownHeader);
        // Comment/display directives before the first lyric are body content.
        Assert.Contains("{comment_italic: preserved comment}", doc.Body);
        Assert.Contains("{meta: unknownthing keeps this}", doc.Body);
        Assert.Contains("{highlight: preserve me too}", doc.Body);
    }

    [Fact]
    public void Round_trip_is_stable_with_unicode_unknowns_and_repeats()
    {
        var first = ChordProCodec.Parse(RichSource, "cafe.cho");
        var serialized = ChordProCodec.Serialize(first);
        var second = ChordProCodec.Parse(serialized, "cafe.cho");

        Assert.Equal(first.Id, second.Id);
        // SongMetadata is a record over lists, so compare the stable wire form.
        Assert.Equal(ChordProCodec.Serialize(first), ChordProCodec.Serialize(second));
        Assert.Equal(first.Body, second.Body);
        Assert.Equal(first.UnknownHeader, second.UnknownHeader);
    }

    [Fact]
    public void Mid_song_directives_stay_in_the_body()
    {
        var source = "{title: T}\n\nVerse\n{key: D}\nMore lyrics\n";
        var doc = ChordProCodec.Parse(source, "t.cho");

        Assert.Equal("T", doc.Metadata.Title);
        Assert.Null(doc.Metadata.Key); // a mid-song key is a body directive, not a header change
        Assert.Equal("Verse\n{key: D}\nMore lyrics\n", doc.Body);
    }

    [Fact]
    public void Missing_title_parses_but_cannot_serialize()
    {
        var doc = ChordProCodec.Parse("{artist: Someone}\n\nSome lyrics\n", "ext.cho");

        Assert.Null(doc.Metadata.Title);
        Assert.Throws<ArgumentException>(() => ChordProCodec.Serialize(doc));
    }

    [Fact]
    public void Whitespace_title_cannot_serialize()
    {
        var doc = ChordProCodec.Parse("{title:   }\n\nBody\n", "ext.cho");
        Assert.Throws<ArgumentException>(() => ChordProCodec.Serialize(doc));
    }

    [Fact]
    public void Repeated_scalar_header_lines_are_preserved_not_lost()
    {
        var source = "{title: First}\n{title: Second}\n{key: Am}\n{key: D}\n\nBody\n";
        var doc = ChordProCodec.Parse(source, "rep.cho");

        Assert.Equal("First", doc.Metadata.Title);
        Assert.Equal("Am", doc.Metadata.Key);
        Assert.Contains("{title: Second}", doc.UnknownHeader);
        Assert.Contains("{key: D}", doc.UnknownHeader);
    }

    [Fact]
    public void Empty_and_body_only_sources_parse_to_missing_title()
    {
        var empty = ChordProCodec.Parse("", "x.cho");
        Assert.Null(empty.Metadata.Title);
        Assert.Equal(string.Empty, empty.Body);

        var lyrics = ChordProCodec.Parse("Just words\nmore words\n", "y.cho");
        Assert.Null(lyrics.Metadata.Title);
        Assert.Equal("Just words\nmore words\n", lyrics.Body);
    }

    [Fact]
    public void Embedded_id_beats_guid_filename_which_beats_uuid5()
    {
        var embedded = Guid.NewGuid();
        var fileNameGuid = Guid.NewGuid();
        var source = $"{{meta: chorddesk_id {embedded:D}}}\n{{title: T}}\n\nBody\n";

        var doc = ChordProCodec.Parse(source, $"{fileNameGuid:D}.cho");
        Assert.Equal(embedded, doc.Id);

        var named = ChordProCodec.Parse("{title: T}\n\nBody\n", $"{fileNameGuid:D}.cho");
        Assert.Equal(fileNameGuid, named.Id);

        var derived = ChordProCodec.Parse("{title: T}\n\nBody\n", "My Song.cho");
        Assert.Equal(SongIdentity.FromFileName("My Song.cho"), derived.Id);
        Assert.Equal(derived.Id, ChordProCodec.Parse("{title: T}\n\nBody\n", "MY SONG.cho").Id); // case-insensitive
    }

    [Fact]
    public void Invalid_embedded_id_is_preserved_and_falls_back()
    {
        var doc = ChordProCodec.Parse("{meta: chorddesk_id not-a-guid}\n{title: T}\n\nBody\n", "abc.cho");
        Assert.Equal(SongIdentity.FromFileName("abc.cho"), doc.Id);
        Assert.Contains("{meta: chorddesk_id not-a-guid}", doc.UnknownHeader);
    }

    [Fact]
    public void Chord_only_and_directive_body_lines_survive_round_trip()
    {
        var source = "{title: T}\n\n[G] [Em] [C] [D]\n{start_of_chorus}\nSing\n";
        var doc = ChordProCodec.Parse(source, "t.cho");
        var again = ChordProCodec.Parse(ChordProCodec.Serialize(doc), "t.cho");
        Assert.Equal(doc.Body, again.Body);
    }
}

/// <summary>Duration and custom-field codec coverage (milestone 2).</summary>
public class SongDurationTests
{
    [Theory]
    [InlineData("225", 225)]
    [InlineData("3:45", 225)]
    [InlineData("0:07", 7)]
    [InlineData("1:02:30", 3750)]
    [InlineData(" 4:05 ", 245)]
    public void Valid_durations_parse(string raw, int expected)
    {
        Assert.True(SongDuration.TryParse(raw, out var seconds));
        Assert.Equal(expected, seconds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-30")]
    [InlineData("1:99")]
    [InlineData("3:4:5:6")]
    [InlineData("3:4.5")]
    public void Invalid_durations_rejected(string? raw)
    {
        Assert.False(SongDuration.TryParse(raw, out _));
    }

    [Theory]
    [InlineData(225, "3:45")]
    [InlineData(7, "0:07")]
    [InlineData(3750, "1:02:30")]
    public void Format_emits_canonical_shape(int seconds, string expected) =>
        Assert.Equal(expected, SongDuration.Format(seconds));
}

public class DurationAndFieldCodecTests
{
    [Theory]
    [InlineData("{duration: 3:45}")]
    [InlineData("{meta: duration 225}")]
    [InlineData("{meta: duration 1:02:30}")]
    public void Duration_parses_from_directive_and_meta(string directive)
    {
        var doc = ChordProCodec.Parse($"{{title: T}}\n{directive}\n\nBody\n", "t.cho");
        Assert.NotNull(doc.Metadata.DurationSeconds);
    }

    [Fact]
    public void Duration_round_trips_in_canonical_form()
    {
        var doc = ChordProCodec.Parse("{title: T}\n{meta: duration 225}\n\nBody\n", "t.cho");
        Assert.Equal(225, doc.Metadata.DurationSeconds);

        var text = ChordProCodec.Serialize(doc);
        Assert.Contains("{duration: 3:45}", text);
        Assert.Equal(225, ChordProCodec.Parse(text, "t.cho").Metadata.DurationSeconds);
    }

    [Fact]
    public void Invalid_or_repeated_duration_is_preserved_not_dropped()
    {
        var doc = ChordProCodec.Parse(
            "{title: T}\n{duration: soon}\n{duration: 3:00}\n{duration: 4:00}\n\nBody\n", "t.cho");

        Assert.Equal(180, doc.Metadata.DurationSeconds);
        Assert.Contains("{duration: soon}", doc.UnknownHeader);
        Assert.Contains("{duration: 4:00}", doc.UnknownHeader);
    }

    [Fact]
    public void Custom_fields_round_trip_with_order_duplicates_and_unicode()
    {
        var doc = new SongDocument(
            Guid.NewGuid(),
            new SongMetadata
            {
                Title = "T",
                CustomFields = new[]
                {
                    new CustomSongField("Strum", "D-DU-UDU"),
                    new CustomSongField("Notë", "valué — ☺"),
                    new CustomSongField("Strum", "second copy"),
                },
            },
            "[C]Body\n",
            Array.Empty<string>());

        var text = ChordProCodec.Serialize(doc);
        Assert.Contains("{meta: chorddesk_field [\"Strum\",\"D-DU-UDU\"]}", text);

        var again = ChordProCodec.Parse(text, "t.cho");
        Assert.Equal(
            doc.Metadata.CustomFields,
            again.Metadata.CustomFields);
    }

    [Fact]
    public void Malformed_field_lines_are_preserved_as_unknown_header()
    {
        var source = """
            {title: T}
            {meta: chorddesk_field not-json}
            {meta: chorddesk_field ["","has no name"]}
            {meta: chorddesk_field ["only one"]}
            {meta: chorddesk_field ["ok","fine"]}

            Body
            """;
        var doc = ChordProCodec.Parse(source, "t.cho");

        Assert.Single(doc.Metadata.CustomFields);
        Assert.Equal(new CustomSongField("ok", "fine"), doc.Metadata.CustomFields[0]);
        Assert.Contains("{meta: chorddesk_field not-json}", doc.UnknownHeader);
        Assert.Contains("{meta: chorddesk_field [\"\",\"has no name\"]}", doc.UnknownHeader);
        Assert.Contains("{meta: chorddesk_field [\"only one\"]}", doc.UnknownHeader);
    }

    [Fact]
    public void Oversized_field_values_stay_in_unknown_header()
    {
        var huge = new string('x', ChordProCodec.MaxFieldValueLength + 1);
        var source = $"{{title: T}}\n{{meta: chorddesk_field [\"note\",\"{huge}\"]}}\n\nBody\n";
        var doc = ChordProCodec.Parse(source, "t.cho");

        Assert.Empty(doc.Metadata.CustomFields);
        Assert.Contains(doc.UnknownHeader, l => l.StartsWith("{meta: chorddesk_field"));
    }

    [Fact]
    public void Legacy_directives_and_credit_commas_survive_unchanged()
    {
        var source = "{title: T}\n{composer: One}\n{meta: credit Smith, Jones and Wesson}\n\nBody\n";
        var doc = ChordProCodec.Parse(source, "t.cho");

        // A single legacy credit containing commas is one value — never split.
        Assert.Equal(new[] { "Smith, Jones and Wesson" }, doc.Metadata.Credits);
        var again = ChordProCodec.Parse(ChordProCodec.Serialize(doc), "t.cho");
        Assert.Equal(doc.Metadata.Credits, again.Metadata.Credits);
    }

    [Fact]
    public void Cr_and_crlf_line_endings_parse_with_verbatim_body()
    {
        var source = "{title: Example}\r\n\r\n{section: Intro}\r[C]Demo\r\r{image: src=\"image-valid.png\"}\rNext";
        var doc = ChordProCodec.Parse(source, "cr.cho");

        Assert.Equal("Example", doc.Metadata.Title);
        // body is preserved byte-for-byte from the body-start directive onward
        Assert.Equal("{section: Intro}\r[C]Demo\r\r{image: src=\"image-valid.png\"}\rNext", doc.Body);
    }

    [Fact]
    public void Cr_terminated_header_lines_still_parse()
    {
        var doc = ChordProCodec.Parse("{title: T}\r{artist: A}\r\r[C]body\r", "x.cho");

        Assert.Equal("T", doc.Metadata.Title);
        Assert.Equal("A", doc.Metadata.Artist);
        Assert.Equal("[C]body\r", doc.Body);
    }

    // ---- subtitle / sort / time metadata ----

    [Fact]
    public void Subtitle_is_a_distinct_field_not_an_artist_alias()
    {
        var doc = ChordProCodec.Parse(
            "{title: Song}\n{artist: Band}\n{subtitle: Second line}\n\nBody\n", "m.cho");

        Assert.Equal("Band", doc.Metadata.Artist);
        Assert.Equal("Second line", doc.Metadata.Subtitle);
        var wire = ChordProCodec.Serialize(doc);
        Assert.Contains("{subtitle: Second line}", wire);
        Assert.Contains("{artist: Band}", wire);
    }

    [Fact]
    public void Subtitle_alone_does_not_populate_artist()
    {
        // legacy files wrote a real {artist:} — {subtitle:} never fills it in
        var doc = ChordProCodec.Parse("{title: T}\n{subtitle: st value}\n\nB\n", "s.cho");

        Assert.Equal("st value", doc.Metadata.Subtitle);
        Assert.Null(doc.Metadata.Artist);
    }

    [Fact]
    public void Sort_and_time_round_trip_direct_and_meta()
    {
        var doc = ChordProCodec.Parse(
            "{title: Song}\n{sorttitle: Song, The}\n{meta: sortartist Band, The}\n{time: 6/8}\n\nBody\n",
            "m.cho");

        Assert.Equal("Song, The", doc.Metadata.SortTitle);
        Assert.Equal("Band, The", doc.Metadata.SortArtist);
        Assert.Equal("6/8", doc.Metadata.TimeSignature);

        var wire = ChordProCodec.Serialize(doc);
        Assert.Contains("{sorttitle: Song, The}", wire);
        Assert.Contains("{sortartist: Band, The}", wire);
        Assert.Contains("{time: 6/8}", wire);
        var again = ChordProCodec.Parse(wire, "m.cho");
        Assert.Equal(wire, ChordProCodec.Serialize(again));
    }

    [Fact]
    public void Tag_directives_collect_and_emit_canonically()
    {
        var doc = ChordProCodec.Parse(
            "{title: T}\n{tag: live}\n{tag: acoustic}\n{meta: tag ballad}\n\nB\n", "t.cho");

        Assert.Equal(new[] { "live", "acoustic", "ballad" }, doc.Metadata.Tags);
        var wire = ChordProCodec.Serialize(doc);
        Assert.Contains("{meta: tag live}", wire);   // canonical emit unchanged
        Assert.DoesNotContain("{tag:", wire);
    }

    [Fact]
    public void Duplicate_subtitle_and_time_are_preserved_not_lost()
    {
        var doc = ChordProCodec.Parse(
            "{title: T}\n{subtitle: First}\n{subtitle: Second}\n{time: 4/4}\n{meta: time 3/4}\n\nB\n",
            "d.cho");

        Assert.Equal("First", doc.Metadata.Subtitle);
        Assert.Equal("4/4", doc.Metadata.TimeSignature);
        Assert.Contains("{subtitle: Second}", doc.UnknownHeader);
        Assert.Contains("{meta: time 3/4}", doc.UnknownHeader);
    }
}
