using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cooldown.Account;

namespace Cooldown.Desktop.Tests;

/// <summary>
/// Answers like the backend. Cooldown.Account.Tests checks the client against the real one.
/// </summary>
internal sealed class FakeServer : HttpMessageHandler
{
    public const string Code = "12345678";
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private string _device = string.Empty;

    public string Status { get; set; } = "trial";

    public bool IsFull { get; set; }

    public AccountClient CreateClient(IAccountStore store)
    {
        _device = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(store.DeviceId)));
        return new AccountClient(
            new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://server.test") },
            Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo()),
            store,
            "Test PC");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        return request.RequestUri!.AbsolutePath switch
        {
            "/v1/auth/verify" when !body.Contains(Code) => Refuse(HttpStatusCode.BadRequest, "invalid_code", "The code is wrong or has expired."),
            "/v1/auth/login" when IsFull && body.Contains("\"replace_device\":null") => Refuse(HttpStatusCode.Conflict, "device_limit", "Sign one out first."),
            "/v1/auth/login" or "/v1/auth/refresh" => Ok(new { access_token = "a", refresh_token = "r", expires_in = 900 }),
            "/v1/auth/logout" => new HttpResponseMessage(HttpStatusCode.NoContent),
            "/v1/entitlement" => Ok(new
            {
                entitled = Status != "none",
                status = Status,
                access_ends_at = Status == "trial" ? DateTimeOffset.UtcNow.AddDays(14) : (DateTimeOffset?)null,
                renews_at = Status == "active" ? DateTimeOffset.UtcNow.AddDays(30) : (DateTimeOffset?)null,
                token = Status == "none" ? null : Sign()
            }),
            "/v1/billing/checkout" => Ok(new { url = "https://checkout.stripe.com/test" }),
            _ => Ok(new { message = "ok" })
        };
    }

    private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static HttpResponseMessage Refuse(HttpStatusCode status, string code, string message)
    {
        var devices = new[] { "DESKTOP-GAMING", "LAPTOP", "OLD-PC" }
            .Select((name, i) => new { id = Guid.NewGuid(), name, created_at = DateTimeOffset.UtcNow, last_seen_at = DateTimeOffset.UtcNow.AddDays(-i * 20) });
        return new HttpResponseMessage(status) { Content = JsonContent.Create(new { detail = new { code, message, devices } }) };
    }

    private string Sign()
    {
        static string Encode(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var content = Encode(new { alg = "ES256" }) + "." + Encode(new
        {
            iss = "cooldown",
            aud = "cooldown-app",
            device = _device,
            status = Status,
            exp = DateTimeOffset.UtcNow.AddHours(72).ToUnixTimeSeconds()
        });
        return content + "." + Base64Url.EncodeToString(_key.SignData(Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256));
    }
}
