using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

public class LibrarySearchTests
{
    private static SongSummary S(Guid id, string title, string? artist = null, params string[] tags) =>
        new(id, title, artist, tags);

    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(),
        C = Guid.NewGuid(), D = Guid.NewGuid(), E = Guid.NewGuid();

    private static readonly List<SongSummary> Lib = new()
    {
        S(A, "Blue in Green", "Miles Davis", "jazz", "chill"),
        S(B, "Blue Bossa", "João Gilberto", "bossa"),
        S(C, "Creep", "Radiohead", "rock"),
        S(D, "Blue Skies", "Hank Jones"),
        S(E, "Green Eyes", "Café Quijano", "latin"),
    };

    [Fact]
    public void Empty_query_returns_all_in_order()
    {
        var r = LibrarySearch.Find(Lib, null);
        Assert.Equal(5, r.Count);
        Assert.Equal(A, r[0].Id);
    }

    [Fact]
    public void Accent_insensitive_token_matching()
    {
        // "joao" must match "João"; "cafe" must match "Café"
        var r = LibrarySearch.Find(Lib, "joao");
        Assert.Single(r);
        Assert.Equal(B, r[0].Id);

        r = LibrarySearch.Find(Lib, "cafe");
        Assert.Single(r);
        Assert.Equal(E, r[0].Id);
    }

    [Fact]
    public void Punctuation_acts_as_separator()
    {
        var r = LibrarySearch.Find(Lib, "blue-green");
        Assert.Single(r);
        Assert.Equal(A, r[0].Id);
    }

    [Fact]
    public void Tokens_split_across_fields_still_match()
    {
        // "blue" in title + "hank" in artist
        var r = LibrarySearch.Find(Lib, "blue hank");
        Assert.Single(r);
        Assert.Equal(D, r[0].Id);
    }

    [Fact]
    public void All_tokens_must_match()
    {
        var r = LibrarySearch.Find(Lib, "blue radiohead");
        Assert.Empty(r);
    }

    [Fact]
    public void Exact_title_ranks_first()
    {
        // "blue in green" exact > "blue bossa"/"blue skies" prefix
        var r = LibrarySearch.Find(Lib, "blue in green");
        Assert.Equal(A, r[0].Id);
    }

    [Fact]
    public void Title_prefix_outranks_artist_only_match()
    {
        var lib = new List<SongSummary>
        {
            S(Guid.NewGuid(), "Zed", "Blue Note Five"),
            S(Guid.NewGuid(), "Blue", "Someone"),
        };
        var r = LibrarySearch.Find(lib, "blue");
        Assert.Equal("Blue", r[0].Title);
    }

    [Fact]
    public void Artist_filter_narrows()
    {
        var r = LibrarySearch.Find(Lib, "blue", artist: "Hank Jones");
        Assert.Single(r);
        Assert.Equal(D, r[0].Id);
    }

    [Fact]
    public void Tag_filter_narrows()
    {
        var r = LibrarySearch.Find(Lib, null, selectedTags: new HashSet<string> { "JAZZ" });
        Assert.Single(r);
        Assert.Equal(A, r[0].Id);
    }

    [Fact]
    public void Artist_and_tag_filters_compose()
    {
        var r = LibrarySearch.Find(Lib, null, artist: "miles davis",
            selectedTags: new HashSet<string> { "chill" });
        Assert.Single(r);
        Assert.Equal(A, r[0].Id);
    }

    [Fact]
    public void Single_edit_typo_corrects_only_when_exact_fails()
    {
        // "creepx" -> "creep" (one edit, unique corpus candidate)
        var r = LibrarySearch.Find(Lib, "creepx");
        Assert.Single(r);
        Assert.Equal(C, r[0].Id);

        // exact matches present -> no correction applied, ranked normally
        r = LibrarySearch.Find(Lib, "creep");
        Assert.Single(r);
        Assert.Equal(C, r[0].Id);
    }

    [Fact]
    public void Short_token_typos_are_not_guessed()
    {
        // "gb" is <4 chars — no correction attempted
        var r = LibrarySearch.Find(Lib, "gbx");
        Assert.Empty(r);
    }

    [Fact]
    public void Stable_order_preserved_for_equal_scores()
    {
        var lib = new List<SongSummary>
        {
            S(Guid.NewGuid(), "First Song", "x"),
            S(Guid.NewGuid(), "Second Song", "x"),
            S(Guid.NewGuid(), "Third Song", "x"),
        };
        var r = LibrarySearch.Find(lib, "song");
        Assert.Equal("First Song", r[0].Title);
        Assert.Equal("Second Song", r[1].Title);
        Assert.Equal("Third Song", r[2].Title);
    }
}
