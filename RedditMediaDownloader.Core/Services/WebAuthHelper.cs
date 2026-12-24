using System.Security.Cryptography;
using System.Text;

namespace RedditMediaDownloader.Core.Services;

/// <summary>
/// Cross-platform PBKDF2-SHA256 password hashing and HMAC-SHA256 stateless session tokens
/// for the embedded and headless Web UI.
/// </summary>
public static class WebAuthHelper
{
    private const string HashPrefix = "pbkdf2";
    private const int Iterations = 210_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;

    public static string GenerateSessionSecret() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return $"{HashPrefix}:{Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(key)}";
    }

    public static bool VerifyPassword(string? password, string? storedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(storedHash))
            return false;

        var parts = storedHash.Split(':');
        if (parts.Length != 4 || !string.Equals(parts[0], HashPrefix, StringComparison.Ordinal))
            return false;

        if (!int.TryParse(parts[1], out var iterations) || iterations < 10_000 || iterations > 2_000_000)
            return false;

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    public static string CreateSessionToken(string username, string secret, DateTimeOffset expiresUtc)
    {
        var payload = $"{username}\n{expiresUtc.ToUnixTimeSeconds()}";
        var payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var sig = ComputeHmac(payloadB64, secret);
        return $"{payloadB64}.{Base64UrlEncode(sig)}";
    }

    public static bool ValidateSessionToken(string? token, string expectedUsername, string secret, out string? username)
    {
        username = null;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(expectedUsername) || string.IsNullOrWhiteSpace(secret))
            return false;

        var dot = token.IndexOf('.');
        if (dot <= 0 || dot >= token.Length - 1)
            return false;

        var payloadB64 = token[..dot];
        var sigB64 = token[(dot + 1)..];

        try
        {
            var providedSig = Base64UrlDecode(sigB64);
            var expectedSig = ComputeHmac(payloadB64, secret);
            if (!CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
                return false;

            var payloadText = Encoding.UTF8.GetString(Base64UrlDecode(payloadB64));
            var lines = payloadText.Split('\n');
            if (lines.Length != 2)
                return false;

            if (!string.Equals(lines[0], expectedUsername, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!long.TryParse(lines[1], out var expUnix))
                return false;

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expUnix)
                return false;

            username = lines[0];
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ComputeHmac(string payloadB64, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(payloadB64));
    }

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}
