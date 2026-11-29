using Forrest.Core.Batch;
using Forrest.Core.Models;
using Forrest.Core.Transfer;

namespace Forrest.Tests;

public sealed class BatchAndTransferTests
{
    [Fact]
    public void BatchUrlExpander_ExpandsInlineRangesAndWildcards_AndValidatesBounds()
    {
        IReadOnlyList<string> padded = BatchUrlExpander.ExpandInlineRanges("https://cdn.example.com/part_[001-005].zip");
        Assert.Equal(5, padded.Count);
        Assert.Equal("https://cdn.example.com/part_001.zip", padded[0]);
        Assert.Equal("https://cdn.example.com/part_005.zip", padded[4]);

        IReadOnlyList<string> stepped = BatchUrlExpander.ExpandInlineRanges("https://cdn.example.com/img_[02-08:2].png");
        Assert.Equal(
            [
                "https://cdn.example.com/img_02.png",
                "https://cdn.example.com/img_04.png",
                "https://cdn.example.com/img_06.png",
                "https://cdn.example.com/img_08.png"
            ],
            stepped);

        IReadOnlyList<string> alpha = BatchUrlExpander.ExpandPattern(
            "https://cdn.example.com/vol_*.tar",
            new BatchExpansionRule { Mode = BatchPatternMode.Alphabetic, FromChar = 'a', ToChar = 'd' });
        Assert.Equal(
            [
                "https://cdn.example.com/vol_a.tar",
                "https://cdn.example.com/vol_b.tar",
                "https://cdn.example.com/vol_c.tar",
                "https://cdn.example.com/vol_d.tar"
            ],
            alpha);

        Assert.Throws<ArgumentException>(() =>
            BatchUrlExpander.ExpandInlineRanges("https://cdn.example.com/part_[10-05].zip"));

        Assert.Throws<InvalidOperationException>(() =>
            BatchUrlExpander.ExpandPattern(
                "https://cdn.example.com/*.zip",
                new BatchExpansionRule { FromNumber = 1, ToNumber = 20, MaxResults = 10 }));
    }

    [Fact]
    public void UrlListExtractor_ExtractsDeduplicatesAndFiltersClipboardText()
    {
        string clipboard = """
            # Ignored comment
            Download this: https://example.com/files/app.zip, and mirror ftp://files.example.org/pub/app.zip!
            Duplicate: HTTPS://EXAMPLE.COM/files/app.zip
            Docs: (http://example.com/manual.pdf) and image https://example.com/pic.png
            """;

        IReadOnlyList<string> all = UrlListExtractor.ExtractUrls(clipboard);
        Assert.Equal(4, all.Count);
        Assert.Equal("https://example.com/files/app.zip", all[0]);
        Assert.Equal("ftp://files.example.org/pub/app.zip", all[1]);
        Assert.Equal("http://example.com/manual.pdf", all[2]);
        Assert.Equal("https://example.com/pic.png", all[3]);

        IReadOnlyList<string> zipsOnly = UrlListExtractor.ExtractUrls(clipboard, ["zip"]);
        Assert.Equal(2, zipsOnly.Count);
    }

    [Fact]
    public void DownloadListTransferService_RoundTripsEf2TxtAndJson()
    {
        TransferDownloadEntry[] entries =
        [
            new()
            {
                Url = "https://cdn.example.com/release/forrest-1.0.zip",
                Referer = "https://example.com/downloads",
                CookieHeader = "session=xyz123; theme=glass",
                UserAgent = "ForrestTest/1.0",
                Username = "ali",
                Password = "pw",
                Description = "Release build: v1.0",
                FileName = "forrest-1.0.zip"
            },
            new()
            {
                Url = "https://cdn.example.com/docs/guide.pdf",
                Description = "User guide"
            }
        ];

        string ef2 = DownloadListTransferService.SerializeEf2(entries);
        IReadOnlyList<TransferDownloadEntry> parsedEf2 = DownloadListTransferService.ParseEf2(ef2);

        Assert.Equal(2, parsedEf2.Count);
        Assert.Equal(entries[0].Url, parsedEf2[0].Url);
        Assert.Equal(entries[0].Referer, parsedEf2[0].Referer);
        Assert.Equal(entries[0].CookieHeader, parsedEf2[0].CookieHeader);
        Assert.Equal(entries[0].UserAgent, parsedEf2[0].UserAgent);
        Assert.Equal(entries[0].Username, parsedEf2[0].Username);
        Assert.Equal(entries[0].Password, parsedEf2[0].Password);
        Assert.Equal(entries[0].Description, parsedEf2[0].Description);
        Assert.Equal(entries[0].FileName, parsedEf2[0].FileName);
        Assert.Equal(entries[1].Url, parsedEf2[1].Url);

        string txt = DownloadListTransferService.SerializeText(entries);
        IReadOnlyList<TransferDownloadEntry> parsedTxt = DownloadListTransferService.ParseText("# Header comment\n\n" + txt);
        Assert.Equal(2, parsedTxt.Count);
        Assert.Equal(entries[0].Url, parsedTxt[0].Url);

        var package = new ForrestExportPackage
        {
            Categories = [new Category { Id = 1, Name = "Compressed", Extensions = "zip", SaveFolder = "C:\\dl" }],
            Queues = [new DownloadQueue { Id = 1, Name = "Main Download Queue", IsMainQueue = true }],
            Entries = entries
        };

        string json = DownloadListTransferService.SerializeJson(package);
        ForrestExportPackage restored = DownloadListTransferService.ParseJson(json);
        Assert.Single(restored.Categories);
        Assert.Single(restored.Queues);
        Assert.Equal(2, restored.Entries.Count);
        Assert.Equal("forrest-1.0.zip", restored.Entries[0].FileName);
    }
}
