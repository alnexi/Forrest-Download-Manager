using System.Text.Json;
using Forrest.Core.Ipc;

namespace Forrest.Tests;

public sealed class BrowserHostRegistrationTests : IDisposable
{
    private readonly string _tempDir;

    public BrowserHostRegistrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ForrestRegTest_{Guid.NewGuid():N}");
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
    public void Register_WritesValidChromiumAndFirefoxManifests_AndReportsStatus_ThenUnregistersCleanly()
    {
        string exePath = Path.Combine(_tempDir, "Forrest.NativeHost.exe");
        File.WriteAllText(exePath, string.Empty);

        string manifestDir = Path.Combine(_tempDir, "Manifests");
        var store = new InMemoryRegistryStore();
        var service = new BrowserHostRegistrationService(store, manifestDir);

        IReadOnlyList<BrowserHostStatus> statuses = service.Register(
            exePath,
            ["abcdefghijklmnopabcdefghijklmnop", "chrome-extension://zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz/"]);

        Assert.Equal(4, statuses.Count);
        Assert.All(statuses, s =>
        {
            Assert.True(s.IsRegistryRegistered);
            Assert.True(s.ManifestExists);
            Assert.True(s.ManifestValid);
            Assert.True(s.TargetExecutableExists);
            Assert.Equal(Path.GetFullPath(exePath), s.TargetExecutablePath);
        });

        Assert.Contains(@"Software\Google\Chrome\NativeMessagingHosts\com.alnexi.forrest_dm", store.Values.Keys);
        Assert.Contains(@"Software\Microsoft\Edge\NativeMessagingHosts\com.alnexi.forrest_dm", store.Values.Keys);
        Assert.Contains(@"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.alnexi.forrest_dm", store.Values.Keys);
        Assert.Contains(@"Software\Mozilla\NativeMessagingHosts\com.alnexi.forrest_dm", store.Values.Keys);

        using JsonDocument chromiumDoc = JsonDocument.Parse(File.ReadAllText(service.ChromiumManifestPath));
        JsonElement chromiumRoot = chromiumDoc.RootElement;
        Assert.Equal(BrowserHostRegistrationService.HostIdentifier, chromiumRoot.GetProperty("name").GetString());
        Assert.Equal("stdio", chromiumRoot.GetProperty("type").GetString());
        Assert.Equal(Path.GetFullPath(exePath), chromiumRoot.GetProperty("path").GetString());
        string[] origins = chromiumRoot.GetProperty("allowed_origins")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToArray();
        Assert.Equal(
            [
                "chrome-extension://abcdefghijklmnopabcdefghijklmnop/",
                "chrome-extension://zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz/"
            ],
            origins);

        using JsonDocument firefoxDoc = JsonDocument.Parse(File.ReadAllText(service.FirefoxManifestPath));
        JsonElement firefoxRoot = firefoxDoc.RootElement;
        Assert.Equal(BrowserHostRegistrationService.HostIdentifier, firefoxRoot.GetProperty("name").GetString());
        Assert.Equal("stdio", firefoxRoot.GetProperty("type").GetString());
        string[] allowedExtensions = firefoxRoot.GetProperty("allowed_extensions")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToArray();
        Assert.Equal([BrowserHostRegistrationService.FirefoxExtensionId], allowedExtensions);

        service.Unregister();

        Assert.Empty(store.Values);
        Assert.False(File.Exists(service.ChromiumManifestPath));
        Assert.False(File.Exists(service.FirefoxManifestPath));

        IReadOnlyList<BrowserHostStatus> afterUnregister = service.GetStatus();
        Assert.All(afterUnregister, s =>
        {
            Assert.False(s.IsRegistryRegistered);
            Assert.False(s.ManifestExists);
            Assert.False(s.ManifestValid);
        });
    }

    private sealed class InMemoryRegistryStore : INativeHostRegistryStore
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? GetDefaultValue(string subKeyPath) =>
            Values.TryGetValue(subKeyPath, out string? value) ? value : null;

        public void SetDefaultValue(string subKeyPath, string value) =>
            Values[subKeyPath] = value;

        public void DeleteSubKeyTree(string subKeyPath) =>
            Values.Remove(subKeyPath);
    }
}
