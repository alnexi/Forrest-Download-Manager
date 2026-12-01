using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Forrest.Core.Ipc;

/// <summary>
/// Abstraction over per-user Windows Registry storage for Native Messaging Host registrations.
/// </summary>
public interface INativeHostRegistryStore
{
    string? GetDefaultValue(string subKeyPath);
    void SetDefaultValue(string subKeyPath, string value);
    void DeleteSubKeyTree(string subKeyPath);
}

/// <summary>
/// Registry store writing directly to HKCU without administrator privileges.
/// </summary>
public sealed class WindowsRegistryNativeHostStore : INativeHostRegistryStore
{
    public string? GetDefaultValue(string subKeyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subKeyPath);
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
        return key?.GetValue(null) as string;
    }

    public void SetDefaultValue(string subKeyPath, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subKeyPath);
        ArgumentNullException.ThrowIfNull(value);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("HKCU Native Messaging registration requires Windows.");
        }

        using RegistryKey? key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true);
        if (key is null)
        {
            throw new InvalidOperationException($"Failed to create or open HKCU\\{subKeyPath}.");
        }

        key.SetValue(null, value, RegistryValueKind.String);
    }

    public void DeleteSubKeyTree(string subKeyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subKeyPath);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Registry.CurrentUser.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
    }
}

public sealed record BrowserHostStatus(
    string BrowserName,
    string RegistrySubKey,
    string? RegisteredManifestPath,
    bool IsRegistryRegistered,
    bool ManifestExists,
    bool ManifestValid,
    string? TargetExecutablePath,
    bool TargetExecutableExists);

/// <summary>
/// Generates Chromium and Firefox Native Messaging manifests and manages HKCU registry registrations.
/// </summary>
public sealed class BrowserHostRegistrationService
{
    public const string HostIdentifier = "com.alnexi.forrest_dm";
    public const string FirefoxExtensionId = "forrest-dm@alnexi.dev";
    public const string DefaultChromiumExtensionId = "ggjgjlpnjdggafbeefdjphbmnojoachi";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly BrowserTargetSpec[] BrowserTargets =
    [
        new("Google Chrome", $@"Software\Google\Chrome\NativeMessagingHosts\{HostIdentifier}", IsFirefox: false),
        new("Microsoft Edge", $@"Software\Microsoft\Edge\NativeMessagingHosts\{HostIdentifier}", IsFirefox: false),
        new("Brave", $@"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\{HostIdentifier}", IsFirefox: false),
        new("Mozilla Firefox", $@"Software\Mozilla\NativeMessagingHosts\{HostIdentifier}", IsFirefox: true)
    ];

    private readonly INativeHostRegistryStore _registryStore;

    public BrowserHostRegistrationService(
        INativeHostRegistryStore? registryStore = null,
        string? manifestDirectory = null)
    {
        _registryStore = registryStore ?? new WindowsRegistryNativeHostStore();
        ManifestDirectory = string.IsNullOrWhiteSpace(manifestDirectory)
            ? GetDefaultManifestDirectory()
            : Path.GetFullPath(manifestDirectory);
    }

    public string ManifestDirectory { get; }

    public string ChromiumManifestPath => Path.Combine(ManifestDirectory, $"{HostIdentifier}.chromium.json");

    public string FirefoxManifestPath => Path.Combine(ManifestDirectory, $"{HostIdentifier}.firefox.json");

    public static string GetDefaultManifestDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, "ForrestDM", "NativeHost");
    }

    public IReadOnlyList<BrowserHostStatus> Register(
        string nativeHostExePath,
        IEnumerable<string>? chromiumExtensionIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeHostExePath);

        string resolvedExePath = Path.GetFullPath(nativeHostExePath);
        Directory.CreateDirectory(ManifestDirectory);

        string[] normalizedOrigins = NormalizeChromiumOrigins(chromiumExtensionIds);

        var chromiumManifest = new ChromiumNativeHostManifest
        {
            Name = HostIdentifier,
            Description = "Forrest Download Manager Native Messaging Host",
            Path = resolvedExePath,
            Type = "stdio",
            AllowedOrigins = normalizedOrigins
        };

        var firefoxManifest = new FirefoxNativeHostManifest
        {
            Name = HostIdentifier,
            Description = "Forrest Download Manager Native Messaging Host",
            Path = resolvedExePath,
            Type = "stdio",
            AllowedExtensions = [FirefoxExtensionId]
        };

        File.WriteAllText(
            ChromiumManifestPath,
            JsonSerializer.Serialize(chromiumManifest, ManifestJsonOptions));

        File.WriteAllText(
            FirefoxManifestPath,
            JsonSerializer.Serialize(firefoxManifest, ManifestJsonOptions));

        foreach (BrowserTargetSpec target in BrowserTargets)
        {
            string manifestPath = target.IsFirefox ? FirefoxManifestPath : ChromiumManifestPath;
            _registryStore.SetDefaultValue(target.RegistrySubKey, manifestPath);
        }

        return GetStatus();
    }

    public void Unregister()
    {
        foreach (BrowserTargetSpec target in BrowserTargets)
        {
            _registryStore.DeleteSubKeyTree(target.RegistrySubKey);
        }

        TryDeleteFile(ChromiumManifestPath);
        TryDeleteFile(FirefoxManifestPath);
    }

    public IReadOnlyList<BrowserHostStatus> GetStatus()
    {
        var statuses = new List<BrowserHostStatus>(BrowserTargets.Length);
        foreach (BrowserTargetSpec target in BrowserTargets)
        {
            string? registeredPath = _registryStore.GetDefaultValue(target.RegistrySubKey);
            bool isRegistered = !string.IsNullOrWhiteSpace(registeredPath);
            bool manifestExists = isRegistered && File.Exists(registeredPath);

            (bool valid, string? exePath) = manifestExists
                ? ValidateManifestFile(registeredPath!, target.IsFirefox)
                : (false, null);

            bool exeExists = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);

            statuses.Add(new BrowserHostStatus(
                target.BrowserName,
                target.RegistrySubKey,
                registeredPath,
                isRegistered,
                manifestExists,
                valid,
                exePath,
                exeExists));
        }

        return statuses;
    }

    private static string[] NormalizeChromiumOrigins(IEnumerable<string>? extensionIds)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var origins = new List<string>();
        const string prefix = "chrome-extension://";

        if (extensionIds is not null)
        {
            foreach (string raw in extensionIds)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string id = raw.Trim();
                if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    id = id[prefix.Length..];
                }

                id = id.Trim('/');
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                string origin = $"{prefix}{id}/";
                if (seen.Add(origin))
                {
                    origins.Add(origin);
                }
            }
        }

        if (origins.Count == 0)
        {
            origins.Add($"{prefix}{DefaultChromiumExtensionId}/");
        }

        return [.. origins];
    }

    private static (bool IsValid, string? TargetExePath) ValidateManifestFile(string manifestPath, bool expectFirefox)
    {
        try
        {
            string json = File.ReadAllText(manifestPath);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (false, null);
            }

            string? name = root.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString()
                : null;
            string? type = root.TryGetProperty("type", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString()
                : null;
            string? path = root.TryGetProperty("path", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String
                ? pEl.GetString()
                : null;

            bool baseValid = string.Equals(name, HostIdentifier, StringComparison.Ordinal)
                && string.Equals(type, "stdio", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(path);

            if (!baseValid)
            {
                return (false, path);
            }

            if (expectFirefox)
            {
                bool hasFirefoxId = root.TryGetProperty("allowed_extensions", out JsonElement extEl)
                    && extEl.ValueKind == JsonValueKind.Array
                    && extEl.EnumerateArray().Any(e =>
                        e.ValueKind == JsonValueKind.String &&
                        string.Equals(e.GetString(), FirefoxExtensionId, StringComparison.Ordinal));
                return (hasFirefoxId, path);
            }

            bool hasChromiumOrigins = root.TryGetProperty("allowed_origins", out JsonElement origEl)
                && origEl.ValueKind == JsonValueKind.Array
                && origEl.EnumerateArray().All(e =>
                    e.ValueKind == JsonValueKind.String &&
                    (e.GetString()?.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ?? false));
            return (hasChromiumOrigins, path);
        }
        catch
        {
            return (false, null);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    private sealed record BrowserTargetSpec(string BrowserName, string RegistrySubKey, bool IsFirefox);

    private sealed class ChromiumNativeHostManifest
    {
        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("description")]
        public required string Description { get; init; }

        [JsonPropertyName("path")]
        public required string Path { get; init; }

        [JsonPropertyName("type")]
        public required string Type { get; init; }

        [JsonPropertyName("allowed_origins")]
        public required string[] AllowedOrigins { get; init; }
    }

    private sealed class FirefoxNativeHostManifest
    {
        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("description")]
        public required string Description { get; init; }

        [JsonPropertyName("path")]
        public required string Path { get; init; }

        [JsonPropertyName("type")]
        public required string Type { get; init; }

        [JsonPropertyName("allowed_extensions")]
        public required string[] AllowedExtensions { get; init; }
    }
}
