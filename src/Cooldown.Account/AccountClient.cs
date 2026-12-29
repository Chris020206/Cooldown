using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cooldown.Account;

public sealed record AccountStatus(bool Entitled, string Status, DateTimeOffset? AccessEndsAt, DateTimeOffset? RenewsAt, string? Token);

/// <summary>
/// Signs in to the Cooldown server and keeps track of whether this computer may start locks.
/// </summary>
public sealed class AccountClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly IAccountStore _store;
    private readonly ECDsa _publicKey;
    private readonly string _deviceName;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private AccountSession? _session;
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpires;

    /// <param name="http">Its base address is the server.</param>
    /// <param name="publicKey">The server's public key: base64 of SubjectPublicKeyInfo, or PEM.</param>
    public AccountClient(HttpClient http, string publicKey, IAccountStore store, string deviceName, TimeProvider? time = null)
    {
        _http = http;
        _store = store;
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? "Windows PC" : deviceName[..Math.Min(deviceName.Length, 64)];
        _time = time ?? TimeProvider.System;
        _publicKey = ECDsa.Create();
        if (publicKey.StartsWith("-----", StringComparison.Ordinal))
        {
            _publicKey.ImportFromPem(publicKey);
        }
        else
        {
            _publicKey.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        }

        _session = store.Load();
    }

    public string? Email => _session?.Email;

    public bool IsSignedIn => _session != null;

    /// <summary>
    /// The current permission, checked again each time because it expires.
    /// </summary>
    public Entitlement? Entitlement => Account.Entitlement.Read(_session?.Entitlement, _publicKey, _store.DeviceId, _time.GetUtcNow());

    public Task RegisterAsync(string email, string password) =>
        PostAsync("v1/auth/register", new { email, password });

    public Task ResendCodeAsync(string email) => PostAsync("v1/auth/resend-code", new { email });

    public Task VerifyAsync(string email, string password, string code) =>
        PostAsync("v1/auth/verify", new { email, password, code });

    public Task ForgotPasswordAsync(string email) => PostAsync("v1/auth/forgot-password", new { email });

    public Task ResetPasswordAsync(string email, string code, string newPassword) =>
        PostAsync("v1/auth/reset-password", new { email, code, newPassword });

    public async Task<AccountStatus> SignInAsync(string email, string password, Guid? replaceDevice = null)
    {
        var body = new { email, password, deviceId = _store.DeviceId, deviceName = _deviceName, replaceDevice };
        var tokens = await SendAsync<Tokens>(HttpMethod.Post, "v1/auth/login", body);
        UseTokens(email, tokens, entitlement: null);
        return await UpdateAsync();
    }

    /// <summary>
    /// Asks the server for the current permission. Without a connection the last one stays valid until it expires.
    /// </summary>
    public async Task<AccountStatus> UpdateAsync()
    {
        var status = await SendSignedInAsync<AccountStatus>(HttpMethod.Get, "v1/entitlement");
        if (_session is { } session)
        {
            Save(session with { Entitlement = status.Token });
        }

        return status;
    }

    public async Task<Uri> GetCheckoutUrlAsync() => await GetUrlAsync("v1/billing/checkout");

    public async Task<Uri> GetBillingPortalUrlAsync() => await GetUrlAsync("v1/billing/portal");

    /// <summary>
    /// Signs out even without a connection. The server then forgets this computer once its token expires.
    /// </summary>
    public async Task SignOutAsync()
    {
        try
        {
            await SendSignedInAsync<object>(HttpMethod.Post, "v1/auth/logout");
        }
        catch (AccountException)
        {
        }

        Forget();
    }

    public async Task DeleteAccountAsync(string password)
    {
        await SendSignedInAsync<object>(HttpMethod.Post, "v1/me/delete", new { password });
        Forget();
    }

    public void Dispose()
    {
        _http.Dispose();
        _publicKey.Dispose();
        _refreshLock.Dispose();
    }

    private async Task<Uri> GetUrlAsync(string path)
    {
        var result = await SendSignedInAsync<UrlResult>(HttpMethod.Post, path);
        // It is opened with the shell, which would also run a file.
        return Uri.TryCreate(result.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            ? url
            : throw Unexpected();
    }

    private Task PostAsync(string path, object body) => SendAsync<object>(HttpMethod.Post, path, body);

    private async Task<T> SendSignedInAsync<T>(HttpMethod method, string path, object? body = null)
    {
        var token = await GetAccessTokenAsync();
        try
        {
            return await SendAsync<T>(method, path, body, token);
        }
        catch (AccountException ex) when (ex.Code == AccountException.InvalidToken)
        {
            // Another computer signed this one out, or the clock is wrong. A refresh tells which.
            _accessToken = null;
            return await SendAsync<T>(method, path, body, await GetAccessTokenAsync());
        }
    }

    private async Task<string> GetAccessTokenAsync()
    {
        await _refreshLock.WaitAsync();
        try
        {
            if (_session is not { } session)
            {
                throw new AccountException(AccountException.InvalidToken, "Sign in again.");
            }

            if (_accessToken == null || _accessTokenExpires <= _time.GetUtcNow())
            {
                try
                {
                    var tokens = await SendAsync<Tokens>(HttpMethod.Post, "v1/auth/refresh", new { session.RefreshToken });
                    UseTokens(session.Email, tokens, session.Entitlement);
                }
                catch (AccountException ex) when (ex.Code == AccountException.InvalidToken)
                {
                    Forget();
                    throw;
                }
            }

            return _accessToken!;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void UseTokens(string email, Tokens tokens, string? entitlement)
    {
        _accessToken = tokens.AccessToken;
        _accessTokenExpires = _time.GetUtcNow().AddSeconds(tokens.ExpiresIn - 30);
        Save(new AccountSession(email, tokens.RefreshToken, entitlement));
    }

    private void Forget()
    {
        _accessToken = null;
        Save(null);
    }

    private void Save(AccountSession? session)
    {
        _session = session;
        _store.Save(session);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, string? accessToken = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        if (accessToken != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        try
        {
            using var response = await _http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return default!;
            }

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json) ?? throw Unexpected();
            }

            var error = (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))?.Detail;
            throw error?.Code == null
                ? Unexpected()
                : new AccountException(error.Code, error.Message ?? Unexpected().Message, error.Devices);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new AccountException(AccountException.Unreachable, "Cooldown could not reach the server. Check your internet connection and try again.");
        }
        catch (JsonException)
        {
            // For example an error page from a proxy.
            throw Unexpected();
        }
    }

    private static AccountException Unexpected() =>
        new(AccountException.Unreachable, "The server gave an unexpected answer. Try again in a moment.");

    private sealed record Tokens(string AccessToken, string RefreshToken, int ExpiresIn);

    private sealed record UrlResult(string Url);

    private sealed record ErrorBody(ErrorDetail? Detail);

    private sealed record ErrorDetail(string? Code, string? Message, IReadOnlyList<AccountDevice>? Devices);
}
