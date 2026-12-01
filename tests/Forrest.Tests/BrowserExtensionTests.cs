using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forrest.Core.Ipc;

namespace Forrest.Tests;

public sealed class BrowserExtensionTests : IDisposable
{
    private readonly string _tempDir;

    public BrowserExtensionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ForrestExtTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static string FindExtensionDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Forrest.Extension");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "manifest.json")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/Forrest.Extension directory from test output path.");
    }

    private static string ComputeChromiumExtensionId(string spkiBase64)
    {
        byte[] derBytes = Convert.FromBase64String(spkiBase64);
        byte[] hash = SHA256.HashData(derBytes);
        var sb = new StringBuilder(32);
        for (int i = 0; i < 16; i++)
        {
            byte b = hash[i];
            sb.Append((char)('a' + ((b >> 4) & 0x0F)));
            sb.Append((char)('a' + (b & 0x0F)));
        }

        return sb.ToString();
    }

    [Fact]
    public void ChromiumAndFirefoxManifests_ParseCleanly_HaveAllReferencedFiles_AndMatchDefaultExtensionId()
    {
        string extDir = FindExtensionDirectory();

        using JsonDocument chromiumDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(extDir, "manifest.json")));
        JsonElement chromium = chromiumDoc.RootElement;

        Assert.Equal(3, chromium.GetProperty("manifest_version").GetInt32());
        Assert.Equal("Forrest Download Manager", chromium.GetProperty("name").GetString());
        Assert.Equal("background.js", chromium.GetProperty("background").GetProperty("service_worker").GetString());
        Assert.Equal("popup.html", chromium.GetProperty("action").GetProperty("default_popup").GetString());

        string? keyBase64 = chromium.GetProperty("key").GetString();
        Assert.False(string.IsNullOrWhiteSpace(keyBase64));
        string computedId = ComputeChromiumExtensionId(keyBase64!);
        Assert.Equal(BrowserHostRegistrationService.DefaultChromiumExtensionId, computedId);

        string[] requiredPermissions =
        [
            "downloads", "cookies", "webRequest", "contextMenus", "storage", "activeTab", "nativeMessaging", "tabs"
        ];
        string[] chromiumPerms = chromium.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()!).ToArray();
        foreach (string perm in requiredPermissions)
        {
            Assert.Contains(perm, chromiumPerms);
        }

        Assert.Contains("<all_urls>", chromium.GetProperty("host_permissions").EnumerateArray().Select(e => e.GetString()!));

        foreach (JsonProperty iconProp in chromium.GetProperty("icons").EnumerateObject())
        {
            string? relPath = iconProp.Value.GetString();
            Assert.False(string.IsNullOrWhiteSpace(relPath));
            Assert.True(File.Exists(Path.Combine(extDir, relPath!)), $"Missing Chromium icon: {relPath}");
        }

        foreach (JsonElement cs in chromium.GetProperty("content_scripts").EnumerateArray())
        {
            foreach (JsonElement js in cs.GetProperty("js").EnumerateArray())
            {
                string? relPath = js.GetString();
                Assert.False(string.IsNullOrWhiteSpace(relPath));
                Assert.True(File.Exists(Path.Combine(extDir, relPath!)), $"Missing content script: {relPath}");
            }
        }

        Assert.True(File.Exists(Path.Combine(extDir, "background.js")));
        Assert.True(File.Exists(Path.Combine(extDir, "popup.html")));
        Assert.True(File.Exists(Path.Combine(extDir, "popup.css")));
        Assert.True(File.Exists(Path.Combine(extDir, "popup.js")));

        // Verify Firefox MV3 manifest
        using JsonDocument firefoxDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(extDir, "manifest.firefox.json")));
        JsonElement firefox = firefoxDoc.RootElement;

        Assert.Equal(3, firefox.GetProperty("manifest_version").GetInt32());
        Assert.Equal("Forrest Download Manager", firefox.GetProperty("name").GetString());
        Assert.Equal(
            BrowserHostRegistrationService.FirefoxExtensionId,
            firefox.GetProperty("browser_specific_settings").GetProperty("gecko").GetProperty("id").GetString());

        string[] bgScripts = firefox.GetProperty("background").GetProperty("scripts").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Contains("background.js", bgScripts);
        foreach (string script in bgScripts)
        {
            Assert.True(File.Exists(Path.Combine(extDir, script)), $"Missing Firefox background script: {script}");
        }

        string[] firefoxPerms = firefox.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()!).ToArray();
        foreach (string perm in requiredPermissions)
        {
            Assert.Contains(perm, firefoxPerms);
        }

        // Verify JS files align to NativeHostBridge host ID & commands
        string backgroundJs = File.ReadAllText(Path.Combine(extDir, "background.js"));
        Assert.Contains(BrowserHostRegistrationService.HostIdentifier, backgroundJs);
        Assert.Contains("\"ping\"", backgroundJs);
        Assert.Contains("\"interceptDownload\"", backgroundJs);
        Assert.Contains("\"addBatchDownloads\"", backgroundJs);
        Assert.Contains("\"downloadMediaStream\"", backgroundJs);
    }

    [Fact]
    public void Register_WithDefaultArguments_IncludesDeterministicDefaultChromiumOrigin()
    {
        string exePath = Path.Combine(_tempDir, "Forrest.NativeHost.exe");
        File.WriteAllText(exePath, string.Empty);

        var store = new InMemoryRegistryStore();
        var service = new BrowserHostRegistrationService(store, Path.Combine(_tempDir, "Manifests"));
        IReadOnlyList<BrowserHostStatus> statuses = service.Register(exePath);

        Assert.All(statuses, s => Assert.True(s.ManifestValid));

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(service.ChromiumManifestPath));
        string[] origins = doc.RootElement
            .GetProperty("allowed_origins")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToArray();

        Assert.Equal([$"chrome-extension://{BrowserHostRegistrationService.DefaultChromiumExtensionId}/"], origins);
    }

    [Fact]
    public void ExtensionJavaScriptFiles_PassNodeSyntaxCheck_WhenNodeIsAvailable()
    {
        string extDir = FindExtensionDirectory();
        string[] jsFiles = ["background.js", "content.js", "popup.js"];

        foreach (string file in jsFiles)
        {
            string fullPath = Path.Combine(extDir, file);
            var psi = new ProcessStartInfo("node", $"--check \"{fullPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            Process? proc = null;
            try
            {
                proc = Process.Start(psi);
            }
            catch
            {
                // Node not installed in environment
                return;
            }

            Assert.NotNull(proc);
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10_000);
            Assert.True(proc.ExitCode == 0, $"node --check failed for {file}: {stderr}");
        }
    }

    private sealed class InMemoryRegistryStore : INativeHostRegistryStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? GetDefaultValue(string subKeyPath) =>
            _values.TryGetValue(subKeyPath, out string? value) ? value : null;

        public void SetDefaultValue(string subKeyPath, string value) =>
            _values[subKeyPath] = value;

        public void DeleteSubKeyTree(string subKeyPath) =>
            _values.Remove(subKeyPath);
    }
}
