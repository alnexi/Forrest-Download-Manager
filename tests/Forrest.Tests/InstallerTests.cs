using System.IO.Compression;
using System.Text;
using Forrest.Installer.Core;

namespace Forrest.Tests;

public sealed class InstallerTests : IDisposable
{
    private readonly string _tempDir;

    public InstallerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ForrestInstallerTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void PayloadVerifier_AcceptsValidSha256_AndRejectsSingleByteTampering()
    {
        using var payload = CreateArchiveStream(
        [
            ("Forrest.App.exe", "MZ-fake-app-binary"),
            ("Forrest.NativeHost.exe", "MZ-fake-native-host"),
            ("Extension/manifest.json", """{"manifest_version":3}""")
        ]);

        string expectedHash = PayloadVerifier.ComputeSha256Hex(payload);
        Assert.Equal(64, expectedHash.Length);

        // Must pass cleanly (including *.sha256 text with filename suffix)
        PayloadVerifier.EnsureValidSha256(payload, $"{expectedHash} *payload.zip\r\n");

        // Flip a single byte cleanly
        byte[] bytes = payload.ToArray();
        bytes[bytes.Length / 2] ^= 0xFF;
        using var tampered = new MemoryStream(bytes);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            PayloadVerifier.EnsureValidSha256(tampered, expectedHash));
        Assert.Contains("integrity check failed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SafeArchiveExtractor_RejectsZipSlipAndAbsolutePaths_BeforeWritingAnythingToDisk()
    {
        string targetRoot = Path.Combine(_tempDir, "InstallTarget");
        string escapedFile = Path.Combine(_tempDir, "evil.txt");

        using var traversalZip = CreateArchiveStream(
        [
            ("Forrest.App.exe", "legit"),
            ("../../evil.txt", "pwned")
        ]);

        InvalidDataException ex1 = Assert.Throws<InvalidDataException>(() =>
            SafeArchiveExtractor.ExtractZipSafely(traversalZip, targetRoot));
        Assert.Contains("Zip-Slip", ex1.Message);
        Assert.False(File.Exists(escapedFile));
        Assert.False(Directory.Exists(targetRoot));

        using var rootedZip = CreateArchiveStream(
        [
            ("Forrest.App.exe", "legit"),
            ("/Windows/System32/bad.dll", "pwned")
        ]);

        InvalidDataException ex2 = Assert.Throws<InvalidDataException>(() =>
            SafeArchiveExtractor.ExtractZipSafely(rootedZip, targetRoot));
        Assert.Contains("Zip-Slip", ex2.Message);
        Assert.False(Directory.Exists(targetRoot));
    }

    [Fact]
    public void SafeArchiveExtractor_ExtractsExpectedLayout_AndSafetyGuardProtectsUserData()
    {
        string installRoot = Path.Combine(_tempDir, "ProgramFiles", "Forrest");
        string fakeLocalData = Path.Combine(_tempDir, "LocalAppData", "ForrestDM");
        string fakeDownloads = Path.Combine(_tempDir, "UserProfile", "Downloads");
        Directory.CreateDirectory(fakeLocalData);
        Directory.CreateDirectory(fakeDownloads);

        using var validZip = CreateArchiveStream(
        [
            ("Forrest.App.exe", "app-bytes"),
            ("Forrest.NativeHost.exe", "host-bytes"),
            ("Assets/Forrest.ico", "ico-bytes"),
            ("Extension/manifest.json", """{"name":"Forrest Download Manager"}""")
        ]);

        var progressUpdates = new List<ExtractionProgress>();
        var progress = new SyncProgress(progressUpdates.Add);

        SafeArchiveExtractor.ExtractZipSafely(validZip, installRoot, progress);

        Assert.Equal(4, progressUpdates.Count);
        Assert.True(File.Exists(Path.Combine(installRoot, "Forrest.App.exe")));
        Assert.True(File.Exists(Path.Combine(installRoot, "Forrest.NativeHost.exe")));
        Assert.True(File.Exists(Path.Combine(installRoot, "Assets", "Forrest.ico")));
        Assert.True(File.Exists(Path.Combine(installRoot, "Extension", "manifest.json")));

        Assert.True(UninstallSafetyGuard.IsSafeInstallDirectory(installRoot, [fakeLocalData, fakeDownloads]));
        Assert.True(UninstallSafetyGuard.IsProtectedUserDataPath(fakeLocalData, [fakeLocalData, fakeDownloads]));
        Assert.True(UninstallSafetyGuard.IsProtectedUserDataPath(
            Path.Combine(fakeLocalData, "forrest.db"),
            [fakeLocalData, fakeDownloads]));
        Assert.True(UninstallSafetyGuard.IsProtectedUserDataPath(fakeDownloads, [fakeLocalData, fakeDownloads]));
        Assert.True(UninstallSafetyGuard.IsProtectedUserDataPath(
            Path.Combine(fakeDownloads, "movie.mp4"),
            [fakeLocalData, fakeDownloads]));

        // Local real user data must always be protected even without overrides
        Assert.True(UninstallSafetyGuard.IsProtectedUserDataPath(
            Path.Combine(UninstallSafetyGuard.GetLocalUserDataDirectory(), "forrest.db")));

        // Safety guard blocks deleting outside installRoot or inside protected user paths
        Assert.Throws<InvalidOperationException>(() =>
            UninstallSafetyGuard.AssertSafeToDelete(installRoot, Path.Combine(fakeLocalData, "forrest.db"), [fakeLocalData]));
        Assert.Throws<InvalidOperationException>(() =>
            UninstallSafetyGuard.AssertSafeToDelete(fakeLocalData, Path.Combine(fakeLocalData, "forrest.db"), [fakeLocalData]));

        UninstallSafetyGuard.AssertSafeToDelete(installRoot, Path.Combine(installRoot, "Forrest.App.exe"), [fakeLocalData]);
    }

    [Fact]
    public void InstallerModeDetector_DetectsUninstallExecutableNameAndCliFlags()
    {
        Assert.False(InstallerModeDetector.IsUninstallMode(@"D:\Builds\Forrest-Setup-x64.exe", []));
        Assert.True(InstallerModeDetector.IsUninstallMode(@"C:\Program Files\Forrest\Uninstall.exe", []));
        Assert.True(InstallerModeDetector.IsUninstallMode(@"c:\program files\forrest\uninstall.EXE", []));
        Assert.True(InstallerModeDetector.IsUninstallMode(@"D:\Builds\Forrest-Setup-x64.exe", ["--uninstall"]));
        Assert.True(InstallerModeDetector.IsUninstallMode(@"D:\Builds\Forrest-Setup-x64.exe", ["/UNINSTALL"]));
    }

    private static MemoryStream CreateArchiveStream(IEnumerable<(string EntryPath, string Content)> entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entryPath, string content) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(entryPath);
                using Stream es = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                es.Write(bytes, 0, bytes.Length);
            }
        }

        ms.Position = 0;
        return ms;
    }

    private sealed class SyncProgress(Action<ExtractionProgress> callback) : IProgress<ExtractionProgress>
    {
        public void Report(ExtractionProgress value) => callback(value);
    }
}
