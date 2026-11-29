using System.Text;
using Forrest.Core.Grabber;
using Forrest.Tests.Infrastructure;

namespace Forrest.Tests;

public sealed class SiteGrabberTests : IAsyncLifetime
{
    private TestHttpServer _server = null!;

    public Task InitializeAsync()
    {
        _server = new TestHttpServer();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task CrawlToListAsync_RespectsDepthCyclesSameDomainAndExtensionFilters()
    {
        string indexHtml = """
            <html>
              <head>
                <style>.hero { background: url('img/banner.jpg'); }</style>
              </head>
              <body>
                <img src="img/logo.png" />
                <a href="files/archive.zip">Archive</a>
                <a href="sub/page2.html">Page 2</a>
                <a href="http://external-host.invalid/offsite.zip">External</a>
              </body>
            </html>
            """;

        string page2Html = """
            <html>
              <body>
                <a href="../index.html">Back Home (Cycle)</a>
                <a href="../files/manual.pdf">Manual</a>
                <a href="deep/page3.html">Deep Page 3</a>
              </body>
            </html>
            """;

        string page3Html = """
            <html>
              <body>
                <a href="../../files/too-deep.zip">Too Deep Archive</a>
              </body>
            </html>
            """;

        string startUrl = _server.MapRoute("/site/index.html", new TestHttpRoute
        {
            Payload = Encoding.UTF8.GetBytes(indexHtml),
            ContentType = "text/html; charset=utf-8"
        });
        _server.MapRoute("/site/sub/page2.html", new TestHttpRoute
        {
            Payload = Encoding.UTF8.GetBytes(page2Html),
            ContentType = "text/html; charset=utf-8"
        });
        _server.MapRoute("/site/sub/deep/page3.html", new TestHttpRoute
        {
            Payload = Encoding.UTF8.GetBytes(page3Html),
            ContentType = "text/html; charset=utf-8"
        });

        using var grabber = new SiteGrabberService();
        SiteGrabSummary summary = await grabber.CrawlToListAsync(new SiteGrabberOptions
        {
            StartUrl = startUrl,
            MaxDepth = 1,
            SameDomainOnly = true,
            AllowedExtensions = new HashSet<string>(["zip", "png", "jpg", "pdf"], StringComparer.OrdinalIgnoreCase)
        });

        string[] urls = summary.Assets.Select(a => a.Url).ToArray();
        Assert.Contains($"{_server.BaseUrl}/site/img/logo.png", urls);
        Assert.Contains($"{_server.BaseUrl}/site/img/banner.jpg", urls);
        Assert.Contains($"{_server.BaseUrl}/site/files/archive.zip", urls);
        Assert.Contains($"{_server.BaseUrl}/site/files/manual.pdf", urls);

        Assert.DoesNotContain(urls, u => u.Contains("external-host.invalid", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(urls, u => u.EndsWith("too-deep.zip", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, summary.PagesVisited); // index.html + page2.html; cycle didn't loop & page3 skipped at depth 1
    }
}
