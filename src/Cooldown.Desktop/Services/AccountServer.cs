using System.Net.Http;
using System.Reflection;
using Cooldown.Account;

namespace Cooldown.Desktop.Services;

/// <summary>
/// The server this build signs in to. It is chosen when building, with COOLDOWN_API_URL and COOLDOWN_API_PUBLIC_KEY.
/// </summary>
public static class AccountServer
{
    /// <summary>
    /// Returns null in builds without a server. Accounts are then hidden and locks need no subscription.
    /// </summary>
    public static AccountClient? CreateClient()
    {
        var metadata = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(a => a.Key, a => a.Value);
        return metadata.GetValueOrDefault("ApiUrl") is { Length: > 0 } url
            ? new AccountClient(
                new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(20) },
                metadata["ApiPublicKey"]!,
                new ProtectedAccountStore(),
                Environment.MachineName)
            : null;
    }
}
