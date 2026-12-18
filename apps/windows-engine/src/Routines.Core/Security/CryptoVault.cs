using System.Security.Cryptography;
using System.Text;

namespace Routines.Core.Security;

/// <summary>
/// Provides strong authenticated encryption (AES-256-GCM + PBKDF2-HMAC-SHA256),
/// Windows DPAPI local secret protection, and non-reversible SHA-256 hashing.
/// </summary>
public static class CryptoVault
{
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 310_000;
    private const string EnvelopePrefix = "enc:v1:";
    private const string DpapiPrefix = "dpapi:v1:";

    public static string GenerateSecureRandomSecret(int bytes = 32)
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static string HashIdentifier(string rawInput, string domain = "routines-device")
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{domain}:{rawInput.Trim().ToLowerInvariant()}"));
        return Convert.ToHexString(bytes[..8]).ToLowerInvariant();
    }

    public static string HashPasswordSalted(string secret)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);
        return $"pbkdf2:v1:{Pbkdf2Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static bool VerifySaltedHash(string secret, string storedHash)
    {
        var parts = storedHash.Split(':');
        if (parts.Length != 5 || parts[0] != "pbkdf2" || parts[1] != "v1") return false;
        if (!int.TryParse(parts[2], out var iters)) return false;

        var salt = Convert.FromBase64String(parts[3]);
        var expected = Convert.FromBase64String(parts[4]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, iters, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static string EncryptWithPassphrase(string plaintext, string passphrase)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipherBytes, tag);
        CryptographicOperations.ZeroMemory(key);

        return $"{EnvelopePrefix}{Convert.ToBase64String(salt)}:{Convert.ToBase64String(nonce)}:{Convert.ToBase64String(tag)}:{Convert.ToBase64String(cipherBytes)}";
    }

    public static string DecryptWithPassphrase(string envelope, string passphrase)
    {
        if (!envelope.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
            throw new CryptographicException("Invalid encrypted envelope prefix.");

        var parts = envelope[EnvelopePrefix.Length..].Split(':');
        if (parts.Length != 4)
            throw new CryptographicException("Malformed AES-GCM envelope.");

        var salt = Convert.FromBase64String(parts[0]);
        var nonce = Convert.FromBase64String(parts[1]);
        var tag = Convert.FromBase64String(parts[2]);
        var cipherBytes = Convert.FromBase64String(parts[3]);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);
        var plainBytes = new byte[cipherBytes.Length];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static string ProtectLocalSecret(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        if (plaintext.StartsWith(DpapiPrefix, StringComparison.Ordinal) || plaintext.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
            return plaintext;

        if (OperatingSystem.IsWindows())
        {
            var protectedBytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plaintext),
                Encoding.UTF8.GetBytes("RoutinesAutomations.LocalVault.v1"),
                DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(protectedBytes);
        }

        return EncryptWithPassphrase(plaintext, Environment.MachineName);
    }

    public static string UnprotectLocalSecret(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal) && OperatingSystem.IsWindows())
        {
            var raw = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
            var plain = ProtectedData.Unprotect(
                raw,
                Encoding.UTF8.GetBytes("RoutinesAutomations.LocalVault.v1"),
                DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        if (stored.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            return DecryptWithPassphrase(stored, Environment.MachineName);
        }
        return stored;
    }
}
