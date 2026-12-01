using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Forrest.Installer.Core;

public readonly record struct ExtractionProgress(int CompletedEntries, int TotalEntries, string CurrentEntry);

/// <summary>
/// Verifies embedded or staged offline installer payload archives against SHA-256 digests.
/// </summary>
public static class PayloadVerifier
{
    public static string ComputeSha256Hex(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeSha256Hex(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        using FileStream fs = File.OpenRead(filePath);
        return ComputeSha256Hex(fs);
    }

    public static string ParseExpectedHashText(string rawHashText)
    {
        if (string.IsNullOrWhiteSpace(rawHashText))
        {
            throw new InvalidDataException("Expected SHA-256 checksum text is empty.");
        }

        string token = rawHashText
            .Trim()
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0]
            .Trim();

        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException($"Invalid SHA-256 digest format: '{rawHashText.Trim()}'.");
        }

        return token.ToLowerInvariant();
    }

    public static bool VerifySha256(Stream payloadStream, string expectedSha256, out string actualSha256)
    {
        string normalizedExpected = ParseExpectedHashText(expectedSha256);
        actualSha256 = ComputeSha256Hex(payloadStream);
        return string.Equals(actualSha256, normalizedExpected, StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureValidSha256(Stream payloadStream, string expectedSha256)
    {
        string normalizedExpected = ParseExpectedHashText(expectedSha256);
        if (!VerifySha256(payloadStream, normalizedExpected, out string actualSha256))
        {
            throw new InvalidDataException(
                $"Offline payload integrity check failed. Expected SHA-256 {normalizedExpected}, got {actualSha256}.");
        }
    }
}

/// <summary>
/// Extracts ZIP archives after validating every entry against Zip-Slip path traversal.
/// </summary>
public static class SafeArchiveExtractor
{
    public static void ExtractZipSafely(
        Stream zipStream,
        string targetDirectory,
        IProgress<ExtractionProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        if (zipStream.CanSeek)
        {
            zipStream.Position = 0;
        }

        string normalizedRoot = Path.GetFullPath(targetDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootWithSep = normalizedRoot + Path.DirectorySeparatorChar;

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

        // First validate all entries atomically before touching disk
        var resolvedEntries = new List<(ZipArchiveEntry Entry, string DestinationPath, bool IsDirectory)>(archive.Entries.Count);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            string rawName = entry.FullName;
            if (string.IsNullOrWhiteSpace(rawName))
            {
                throw new InvalidDataException("Archive contains an empty entry path.");
            }

            if (Path.IsPathRooted(rawName) ||
                rawName.StartsWith('/') ||
                rawName.StartsWith('\\') ||
                rawName.Contains(':'))
            {
                throw new InvalidDataException($"Unsafe rooted archive entry blocked (Zip-Slip): '{rawName}'.");
            }

            string relativeOsPath = rawName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);

            bool isDirectory = rawName.EndsWith('/') || rawName.EndsWith('\\');
            string trimmedRelative = relativeOsPath.TrimEnd(Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(trimmedRelative))
            {
                continue;
            }

            string destinationPath = Path.GetFullPath(Path.Combine(normalizedRoot, trimmedRelative));
            bool insideRoot = destinationPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
            if (!insideRoot)
            {
                throw new InvalidDataException($"Unsafe archive path traversal blocked (Zip-Slip): '{rawName}'.");
            }

            resolvedEntries.Add((entry, destinationPath, isDirectory));
        }

        Directory.CreateDirectory(normalizedRoot);

        int total = resolvedEntries.Count;
        int completed = 0;

        foreach ((ZipArchiveEntry entry, string destinationPath, bool isDirectory) in resolvedEntries)
        {
            ct.ThrowIfCancellationRequested();

            if (isDirectory)
            {
                Directory.CreateDirectory(destinationPath);
            }
            else
            {
                string? parentDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                using Stream entryStream = entry.Open();
                using FileStream outStream = new(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                entryStream.CopyTo(outStream);
            }

            completed++;
            progress?.Report(new ExtractionProgress(completed, total, entry.FullName));
        }
    }
}

/// <summary>
/// Prevents installer/uninstaller file operations from touching user databases, settings, or Downloads folders.
/// </summary>
public static class UninstallSafetyGuard
{
    public static string GetLocalUserDataDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "ForrestDM")
            : Path.Combine(localAppData, "ForrestDM");
    }

    public static bool IsProtectedUserDataPath(
        string candidatePath,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return true;
        }

        string fullCandidate = NormalizeDir(candidatePath);

        // Protect drive roots and core Windows/User roots
        string? root = Path.GetPathRoot(fullCandidate);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(fullCandidate, NormalizeDir(root), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var protectedRoots = new List<string>
        {
            GetLocalUserDataDirectory()
        };

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            protectedRoots.Add(userProfile);
            protectedRoots.Add(Path.Combine(userProfile, "Downloads"));
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            protectedRoots.Add(localAppData);
        }

        string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(roamingAppData))
        {
            protectedRoots.Add(roamingAppData);
        }

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windowsDir))
        {
            protectedRoots.Add(windowsDir);
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            protectedRoots.Add(programFiles);
        }

        if (additionalProtectedRoots is not null)
        {
            protectedRoots.AddRange(additionalProtectedRoots.Where(r => !string.IsNullOrWhiteSpace(r)));
        }

        foreach (string protectedRoot in protectedRoots)
        {
            string normalizedProtected = NormalizeDir(protectedRoot);
            if (string.Equals(fullCandidate, normalizedProtected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Anything inside %LocalAppData%\ForrestDM or User Downloads is strictly off-limits
            if (IsSensitiveTree(normalizedProtected) && IsSameOrSubPath(normalizedProtected, fullCandidate))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsSafeInstallDirectory(
        string installDirectory,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return false;
        }

        return !IsProtectedUserDataPath(installDirectory, additionalProtectedRoots);
    }

    public static void AssertSafeToDelete(
        string installDirectory,
        string targetPath,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        if (!IsSafeInstallDirectory(installDirectory, additionalProtectedRoots))
        {
            throw new InvalidOperationException(
                $"Refusing destructive cleanup inside protected install root '{installDirectory}'.");
        }

        if (IsProtectedUserDataPath(targetPath, additionalProtectedRoots))
        {
            throw new InvalidOperationException(
                $"Refusing to delete protected user data path '{targetPath}'.");
        }

        string normalizedInstall = NormalizeDir(installDirectory);
        string normalizedTarget = NormalizeDir(targetPath);

        if (!IsSameOrSubPath(normalizedInstall, normalizedTarget))
        {
            throw new InvalidOperationException(
                $"Target path '{targetPath}' lies outside install directory '{installDirectory}'.");
        }
    }

    private static bool IsSensitiveTree(string normalizedProtectedRoot) =>
        normalizedProtectedRoot.EndsWith($"{Path.DirectorySeparatorChar}ForrestDM", StringComparison.OrdinalIgnoreCase) ||
        normalizedProtectedRoot.EndsWith($"{Path.DirectorySeparatorChar}Downloads", StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrSubPath(string rootDir, string candidatePath) =>
        string.Equals(candidatePath, rootDir, StringComparison.OrdinalIgnoreCase) ||
        candidatePath.StartsWith(rootDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeDir(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}

/// <summary>
/// Determines whether the executable was invoked as the uninstaller.
/// </summary>
public static class InstallerModeDetector
{
    public static bool IsUninstallMode(string? executablePathOrName, IEnumerable<string>? args)
    {
        if (!string.IsNullOrWhiteSpace(executablePathOrName))
        {
            string stem = Path.GetFileNameWithoutExtension(executablePathOrName.Trim());
            if (string.Equals(stem, "Uninstall", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (args is not null)
        {
            foreach (string arg in args)
            {
                if (string.Equals(arg?.Trim(), "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg?.Trim(), "/uninstall", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg?.Trim(), "-u", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
