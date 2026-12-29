namespace Cooldown.Account;

public sealed record AccountDevice(Guid Id, string Name, DateTimeOffset LastSeenAt);

/// <summary>
/// The server refused a request. The message can be shown as it is.
/// </summary>
public sealed class AccountException(string code, string message, IReadOnlyList<AccountDevice>? devices = null) : Exception(message)
{
    public const string Unreachable = "unreachable";
    public const string InvalidToken = "invalid_token";
    public const string EmailNotVerified = "email_not_verified";
    public const string DeviceLimit = "device_limit";

    public string Code { get; } = code;

    /// <summary>
    /// The computers to choose from when the account has no room for another one.
    /// </summary>
    public IReadOnlyList<AccountDevice> Devices { get; } = devices ?? [];
}
