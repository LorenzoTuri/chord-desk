using ChordDesk.Core.Import;
using ChordDesk.Importers.AccordiESpartiti;
using Microsoft.Extensions.DependencyInjection;

namespace ChordDesk.Tests;

/// <summary>
/// accordiespartiti.it search provider — synthetic markup only (the real
/// result list shape is `ul.risultati a[rel=bookmark]`); the transport is a
/// stub fetcher so no network happens here.
/// </summary>
public class AccordiESpartitiSearchTests
{
    private sealed class StubFetcher : IHtmlSheetFetcher
    {
        public Uri? Requested;
        public Func<Uri, FetchedPage> Fn = u => new FetchedPage(u, "<html></html>");
        public Task<FetchedPage> FetchAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            Requested = uri;
            return Task.FromResult(Fn(uri));
        }
    }

    private static readonly Uri End =
        new("https://www.accordiespartiti.it/?s=x");

    private static string ResultsHtml(string items) =>
        $"<html><body><ul class=\"risultati\">{items}</ul></body></html>";

    [Fact]
    public async Task RequestUsesFixedEndpointWithEncodedQuery()
    {
        var fetcher = new StubFetcher { Fn = u => new FetchedPage(u, "<html></html>") };
        var search = new AccordiESpartitiSearch(fetcher);
        await search.SearchAsync("blu öyster cult");
        Assert.NotNull(fetcher.Requested);
        Assert.Equal("www.accordiespartiti.it", fetcher.Requested!.Host);
        Assert.Equal(Uri.UriSchemeHttps, fetcher.Requested.Scheme);
        Assert.Contains("?s=blu%20%C3%B6yster%20cult", fetcher.Requested.AbsoluteUri);
    }

    [Fact]
    public async Task EmptyQuerySkipsTheFetch()
    {
        var fetcher = new StubFetcher();
        var results = await new AccordiESpartitiSearch(fetcher).SearchAsync("   ");
        Assert.Empty(results);
        Assert.Null(fetcher.Requested);
    }

    [Fact]
    public async Task SameHostLinksBecomeLabeledResults()
    {
        var html = ResultsHtml(
            "<li><a rel=\"bookmark\" href=\"/accordi/canzoni/blue-song\" title=\"Visualizza Blue Song\">Blue Song</a></li>"
            + "<li><a rel=\"bookmark\" href=\"https://accordiespartiti.it/accordi/canzoni/red-song\">Red Song</a></li>");
        var fetcher = new StubFetcher { Fn = _ => new FetchedPage(End, html) };
        var results = await new AccordiESpartitiSearch(fetcher).SearchAsync("song");
        Assert.Equal(2, results.Count);
        Assert.Equal("Blue Song", results[0].Title); // Italian prefix stripped
        Assert.Equal("https://www.accordiespartiti.it/accordi/canzoni/blue-song", results[0].Url.AbsoluteUri);
        Assert.Equal("Red Song", results[1].Title); // falls back to link text
        Assert.Equal("https://accordiespartiti.it/accordi/canzoni/red-song", results[1].Url.AbsoluteUri);
    }

    [Fact]
    public async Task ExternalWrongPathDuplicatesAndNonHttpsAreExcluded()
    {
        var html = ResultsHtml(
            "<li><a rel=\"bookmark\" href=\"https://evil.example/accordi/x\">Offsite</a></li>"
            + "<li><a rel=\"bookmark\" href=\"http://www.accordiespartiti.it/accordi/x\">Plain http</a></li>"
            + "<li><a rel=\"bookmark\" href=\"/artists/some-artist\">Outside /accordi/</a></li>"
            + "<li><a rel=\"bookmark\" href=\"/accordi/canzoni/good\">Good</a></li>"
            + "<li><a rel=\"bookmark\" href=\"/accordi/canzoni/good#frag\">Dupe</a></li>"
            + "<li><a rel=\"bookmark\" href=\"https://www.accordiespartiti.it:8443/accordi/x\">Odd port</a></li>"
            + "<li><a rel=\"bookmark\" href=\"javascript:alert(1)\">Script</a></li>");
        var fetcher = new StubFetcher { Fn = _ => new FetchedPage(End, html) };
        var results = await new AccordiESpartitiSearch(fetcher).SearchAsync("x");
        Assert.Single(results);
        Assert.Equal("Good", results[0].Title);
    }

    [Fact]
    public async Task RedirectToAnotherHostIsRefusedBeforeParsing()
    {
        var html = ResultsHtml("<li><a rel=\"bookmark\" href=\"/accordi/x\">X</a></li>");
        var fetcher = new StubFetcher
        {
            Fn = _ => new FetchedPage(new Uri("https://evil.example/?s=x"), html),
        };
        await Assert.ThrowsAsync<SheetFetchException>(
            () => new AccordiESpartitiSearch(fetcher).SearchAsync("x"));
    }

    [Fact]
    public async Task ResultCapKeepsServerOrder()
    {
        var items = string.Concat(Enumerable.Range(1, 20).Select(i =>
            $"<li><a rel=\"bookmark\" href=\"/accordi/canzoni/song-{i}\">Song {i}</a></li>"));
        var fetcher = new StubFetcher { Fn = _ => new FetchedPage(End, ResultsHtml(items)) };
        var results = await new AccordiESpartitiSearch(fetcher).SearchAsync("song");
        Assert.Equal(12, results.Count);
        Assert.Equal("Song 1", results[0].Title);
        Assert.Equal("Song 12", results[11].Title);
    }

    [Fact]
    public async Task ComposerRegistersTheSearchProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHtmlSheetFetcher>(new StubFetcher());
        services.AddAccordiESpartitiImporter();
        var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<ISheetSourceSearch>());
    }
}
