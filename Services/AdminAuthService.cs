using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ZaloBotHSCB.Services;

public class AdminAuthService
{
    public const string SessionCookieName = "zb_admin_session";
    private const int MaxFailedAttempts = 10;
    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, List<DateTime>> _failedLogins = new(StringComparer.Ordinal);

    public string GetConfiguredPassword(IConfiguration configuration) =>
        configuration["ZaloBot:AdminPassword"]?.Trim() ?? string.Empty;

    public bool IsPasswordConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(GetConfiguredPassword(configuration));

    public bool VerifyPassword(string? providedPassword, string expectedPassword)
    {
        if (string.IsNullOrEmpty(providedPassword) || string.IsNullOrWhiteSpace(expectedPassword))
            return false;

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedPassword));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedPassword));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
    }

    public bool IsRateLimited(string ip)
    {
        var key = string.IsNullOrWhiteSpace(ip) ? "unknown" : ip.Trim();
        if (!_failedLogins.TryGetValue(key, out var list))
            return false;

        var cutoff = DateTime.UtcNow - RateWindow;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
            return list.Count >= MaxFailedAttempts;
        }
    }

    public void RecordFailedAttempt(string ip)
    {
        var key = string.IsNullOrWhiteSpace(ip) ? "unknown" : ip.Trim();
        var list = _failedLogins.GetOrAdd(key, _ => []);
        var cutoff = DateTime.UtcNow - RateWindow;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
            list.Add(DateTime.UtcNow);
        }
    }

    public void ClearFailedAttempts(string ip)
    {
        var key = string.IsNullOrWhiteSpace(ip) ? "unknown" : ip.Trim();
        _failedLogins.TryRemove(key, out _);
    }

    public string CreateSessionToken(string username, string adminPassword, bool rememberMe)
    {
        var cleanUser = string.IsNullOrWhiteSpace(username)
            ? "admin"
            : username.Trim().Replace("|", string.Empty);

        var ttl = rememberMe ? TimeSpan.FromDays(7) : TimeSpan.FromHours(12);
        var expUnix = DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeSeconds();
        var payload = $"{cleanUser}|{expUnix}";
        var payloadEncoded = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
        var sig = ComputeSignature(payloadEncoded, adminPassword);
        return $"{payloadEncoded}.{Base64UrlEncode(sig)}";
    }

    public bool ValidateSessionToken(string? token, string adminPassword, out string username)
    {
        username = string.Empty;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(adminPassword))
            return false;

        var parts = token.Split('.');
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            return false;

        if (!TryBase64UrlDecode(parts[1], out var providedSig))
            return false;

        var expectedSig = ComputeSignature(parts[0], adminPassword);
        if (!CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            return false;

        if (!TryBase64UrlDecode(parts[0], out var payloadBytes))
            return false;

        var payloadStr = Encoding.UTF8.GetString(payloadBytes);
        var pipeIdx = payloadStr.LastIndexOf('|');
        if (pipeIdx <= 0)
            return false;

        if (!long.TryParse(payloadStr[(pipeIdx + 1)..], out var expUnix))
            return false;

        if (expUnix <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return false;

        username = payloadStr[..pipeIdx];
        return true;
    }

    public bool IsValidBasicAuth(string? authHeader, string expectedPassword)
    {
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var encoded = authHeader["Basic ".Length..].Trim();
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var colonIndex = decoded.IndexOf(':');
            if (colonIndex < 0)
                return false;

            var providedPass = decoded[(colonIndex + 1)..];
            return VerifyPassword(providedPass, expectedPassword);
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ComputeSignature(string payloadEncoded, string adminPassword)
    {
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes("ZaloBotSession:" + adminPassword));
        using var hmac = new HMACSHA256(keyBytes);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(payloadEncoded));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        try
        {
            var padded = input.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
