using Forrest.Core.Models;
using Forrest.Core.Services;

namespace Forrest.Tests;

public sealed class FileNameAndCategoryTests : IDisposable
{
    private readonly string _tempDir;

    public FileNameAndCategoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ForrestNameTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void ResolveFileName_PrefersRfc5987Utf8OverLegacyFilename()
    {
        string cd = "attachment; filename=\"fallback.zip\"; filename*=UTF-8''Forrest%20Archive%20%E2%9C%93.zip";
        string resolved = FileNameResolver.ResolveFileName("http://example.com/dl?id=1", cd);

        Assert.Equal("Forrest Archive ✓.zip", resolved);
    }

    [Theory]
    [InlineData("../../evil/payload?.exe", "payload_.exe")]
    [InlineData("report:2026*<final>|.pdf", "report_2026__final__.pdf")]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("LPT9.tar.gz", "_LPT9.tar.gz")]
    [InlineData("trailing.dots...", "trailing.dots")]
    public void SanitizeFileName_HandlesIllegalCharsAndWindowsReservedNames(string raw, string expected)
    {
        Assert.Equal(expected, FileNameResolver.SanitizeFileName(raw));
    }

    [Fact]
    public void ResolveUniqueFilePath_AppendsIncrementingNumberOnCollisions()
    {
        string first = FileNameResolver.ResolveUniqueFilePath(_tempDir, "archive.zip");
        Assert.Equal(Path.Combine(_tempDir, "archive.zip"), first);
        File.WriteAllText(first, "existing");

        string second = FileNameResolver.ResolveUniqueFilePath(_tempDir, "archive.zip");
        Assert.Equal(Path.Combine(_tempDir, "archive (1).zip"), second);
        File.WriteAllText(second + ".fdm", "in-progress");

        string third = FileNameResolver.ResolveUniqueFilePath(_tempDir, "archive.zip");
        Assert.Equal(Path.Combine(_tempDir, "archive (2).zip"), third);
    }

    [Theory]
    [InlineData("installer.MSIX", "Programs")]
    [InlineData("movie.mkv", "Video")]
    [InlineData("track.FLAC", "Music")]
    [InlineData("spec.Pdf", "Documents")]
    [InlineData("backup.7z", "Compressed")]
    [InlineData("data.unknownext", "General")]
    [InlineData("README", "General")]
    public void CategoryMatcher_RoutesExtensionsCaseInsensitively(string fileName, string expectedCategory)
    {
        Category[] categories =
        [
            new() { Id = 1, Name = "Compressed", Extensions = "zip;rar;7z", SortOrder = 1 },
            new() { Id = 2, Name = "Documents", Extensions = "pdf;docx;txt", SortOrder = 2 },
            new() { Id = 3, Name = "Music", Extensions = "mp3;flac;wav", SortOrder = 3 },
            new() { Id = 4, Name = "Programs", Extensions = "exe;msi;msix", SortOrder = 4 },
            new() { Id = 5, Name = "Video", Extensions = "mp4;mkv;webm", SortOrder = 5 },
            new() { Id = 6, Name = "General", Extensions = "*", IsDefault = true, SortOrder = 6 }
        ];

        Category matched = CategoryMatcher.Match(fileName, categories);
        Assert.Equal(expectedCategory, matched.Name);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
