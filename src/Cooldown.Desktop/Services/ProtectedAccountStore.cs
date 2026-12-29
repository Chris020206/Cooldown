using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Cooldown.Account;

namespace Cooldown.Desktop.Services;

/// <summary>
/// Keeps the sign-in encrypted, so that only this Windows user can read it.
/// </summary>
public sealed class ProtectedAccountStore : IAccountStore
{
    private readonly string _sessionPath;

    public ProtectedAccountStore(string? directory = null)
    {
        directory ??= UserDataPaths.Directory;
        Directory.CreateDirectory(directory);
        _sessionPath = Path.Combine(directory, "account.dat");
        var devicePath = Path.Combine(directory, "device-id.txt");
        var id = File.Exists(devicePath) ? File.ReadAllText(devicePath).Trim() : string.Empty;
        if (!Guid.TryParseExact(id, "N", out _))
        {
            id = Guid.NewGuid().ToString("N");
            File.WriteAllText(devicePath, id);
        }

        DeviceId = id;
    }

    public string DeviceId { get; }

    public AccountSession? Load()
    {
        try
        {
            return File.Exists(_sessionPath)
                ? JsonSerializer.Deserialize<AccountSession>(ProtectedData.Unprotect(File.ReadAllBytes(_sessionPath), null, DataProtectionScope.CurrentUser))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            // For example copied from another computer. Signing in again replaces it.
            return null;
        }
    }

    public void Save(AccountSession? session)
    {
        if (session == null)
        {
            File.Delete(_sessionPath);
            return;
        }

        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(session), null, DataProtectionScope.CurrentUser);
        // The refresh token changes on every use, so a half-written file would sign the user out.
        var temporary = _sessionPath + ".tmp";
        File.WriteAllBytes(temporary, data);
        File.Move(temporary, _sessionPath, overwrite: true);
    }
}
