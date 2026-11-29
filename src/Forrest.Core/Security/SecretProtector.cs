using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Forrest.Core.Security;

/// <summary>
/// Protects sensitive credential payloads stored at rest in local SQLite storage.
/// </summary>
public interface ISecretProtector
{
    string Protect(string plainText);
    string Unprotect(string cipherText);
}

/// <summary>
/// Windows DPAPI secret protector scoped to the current Windows user account.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = "ForrestDM.SiteLogins.v1"u8.ToArray();

    public string Protect(string plainText)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        byte[] bytes = Encoding.UTF8.GetBytes(plainText);
        byte[] protectedBytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(protectedBytes);
    }

    public string Unprotect(string cipherText)
    {
        ArgumentNullException.ThrowIfNull(cipherText);
        if (!cipherText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new FormatException("Ciphertext does not carry the expected DPAPI prefix.");
        }

        byte[] protectedBytes = Convert.FromBase64String(cipherText[Prefix.Length..]);
        byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plainBytes);
    }
}

/// <summary>
/// Cross-platform deterministic AES-GCM fallback protector when DPAPI is unavailable.
/// </summary>
public sealed class AesSecretProtector : ISecretProtector
{
    private const string Prefix = "aes:";
    private readonly byte[] _key;

    public AesSecretProtector(byte[]? key = null)
    {
        if (key is { Length: 32 })
        {
            _key = key;
        }
        else
        {
            string seed = $"{Environment.UserName}@{Environment.MachineName}:ForrestDM";
            _key = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        }
    }

    public string Protect(string plainText)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plainBytes.Length];
        byte[] tag = new byte[16];

        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        byte[] combined = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, combined, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, combined, nonce.Length + tag.Length, cipher.Length);
        return Prefix + Convert.ToBase64String(combined);
    }

    public string Unprotect(string cipherText)
    {
        ArgumentNullException.ThrowIfNull(cipherText);
        if (!cipherText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new FormatException("Ciphertext does not carry the expected AES prefix.");
        }

        byte[] combined = Convert.FromBase64String(cipherText[Prefix.Length..]);
        if (combined.Length < 28)
        {
            throw new FormatException("Ciphertext payload is truncated.");
        }

        ReadOnlySpan<byte> span = combined;
        ReadOnlySpan<byte> nonce = span[..12];
        ReadOnlySpan<byte> tag = span.Slice(12, 16);
        ReadOnlySpan<byte> cipher = span[28..];
        byte[] plain = new byte[cipher.Length];

        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}

public static class SecretProtectorFactory
{
    public static ISecretProtector CreateDefault() =>
        OperatingSystem.IsWindows() ? new DpapiSecretProtector() : new AesSecretProtector();
}
