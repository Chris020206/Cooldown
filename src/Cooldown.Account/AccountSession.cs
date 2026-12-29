namespace Cooldown.Account;

/// <summary>
/// What a signed-in computer remembers between starts.
/// </summary>
public sealed record AccountSession(string Email, string RefreshToken, string? Entitlement);

public interface IAccountStore
{
    /// <summary>
    /// A random id for this computer. It stays the same after signing out, so signing in again
    /// does not use up another of the account's computers.
    /// </summary>
    string DeviceId { get; }

    AccountSession? Load();

    void Save(AccountSession? session);
}
