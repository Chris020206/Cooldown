using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cooldown.Account;

/// <summary>
/// Permission to start locks. The server signs it, so it can be trusted without a connection until it expires.
/// </summary>
public sealed record Entitlement(string Status, DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// Returns null unless the token is signed by the server, made for this computer and not expired.
    /// </summary>
    public static Entitlement? Read(string? token, ECDsa publicKey, string deviceId, DateTimeOffset now)
    {
        var parts = token?.Split('.');
        if (parts is not { Length: 3 })
        {
            return null;
        }

        try
        {
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "ES256" ||
                !publicKey.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256))
            {
                return null;
            }

            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var claims = payload.RootElement;
            var expires = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64());
            return claims.GetProperty("iss").GetString() == "cooldown" &&
                   claims.GetProperty("aud").GetString() == "cooldown-app" &&
                   claims.GetProperty("device").GetString() == HashDevice(deviceId) &&
                   expires > now
                ? new Entitlement(claims.GetProperty("status").GetString() ?? string.Empty, expires)
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string HashDevice(string deviceId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId)));
}
