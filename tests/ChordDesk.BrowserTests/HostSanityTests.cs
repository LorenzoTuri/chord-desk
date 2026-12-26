namespace ChordDesk.BrowserTests;

public class HostSanityTests
{
    [Fact]
    public void Fixture_dir_contains_the_shared_assets()
    {
        var dir = ReaderHost.WriteFixture("<html/>");
        try
        {
            Assert.True(File.Exists(Path.Combine(dir, "reader.js")));
            Assert.True(File.Exists(Path.Combine(dir, "theme.css")));
            Assert.True(File.Exists(Path.Combine(dir, "app.css")));
            Assert.True(File.Exists(Path.Combine(dir, "reader.css")));
            Assert.True(File.Exists(Path.Combine(dir, "index.html")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
