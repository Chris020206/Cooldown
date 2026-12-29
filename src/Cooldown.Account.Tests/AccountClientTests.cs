using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Xunit;

namespace Cooldown.Account.Tests;

/// <summary>
/// Runs against the real backend, so both ends of the contract are tested together. Start it in development mode
/// and set COOLDOWN_TEST_API to its address and COOLDOWN_TEST_API_LOG to its log, where the mailed codes are.
/// </summary>
public sealed class AccountClientTests
{
    private const string Password = "correct horse battery";
    private readonly string _email = $"{Guid.NewGuid():N}@example.com";

    [Fact]
    public async Task NewAccount_GetsATrial_ThatIsRememberedAndExpiresOffline()
    {
        var pc = new Computer();
        await SignUpAsync(pc);
        Assert.Equal("trial", pc.Client.Entitlement!.Status);
        Assert.Equal(_email, pc.Client.Email);

        pc.Restart();
        pc.Network.IsDown = true;
        Assert.True(pc.Client.IsSignedIn);
        Assert.NotNull(pc.Client.Entitlement);
        var error = await Assert.ThrowsAsync<AccountException>(pc.Client.UpdateAsync);
        Assert.Equal(AccountException.Unreachable, error.Code);
        Assert.True(pc.Client.IsSignedIn);

        pc.Time.Offset = TimeSpan.FromHours(71);
        Assert.NotNull(pc.Client.Entitlement);
        pc.Time.Offset = TimeSpan.FromHours(73);
        Assert.Null(pc.Client.Entitlement);

        pc.Network.IsDown = false;
        await pc.Client.UpdateAsync();
        pc.Time.Offset = TimeSpan.Zero;
        Assert.NotNull(pc.Client.Entitlement);
    }

    [Fact]
    public async Task Permission_IsOnlyValid_ForThisComputerAndThisServer()
    {
        var pc = new Computer();
        await SignUpAsync(pc);
        var token = pc.Store.Session!.Entitlement!;
        using var key = ECDsa.Create();
        key.ImportFromPem(Computer.PublicKey);
        var now = DateTimeOffset.UtcNow;
        Assert.NotNull(Entitlement.Read(token, key, pc.Store.DeviceId, now));
        Assert.Null(Entitlement.Read(token, key, "another computer", now));

        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(Entitlement.Read(token, otherKey, pc.Store.DeviceId, now));

        var parts = token.Split('.');
        var changed = parts[1][..10] + (parts[1][10] == 'A' ? 'B' : 'A') + parts[1][11..];
        foreach (var bad in new[] { null, "", "a.b.c", "...", $"{parts[0]}.{changed}.{parts[2]}", $"{parts[0]}.{parts[1]}." })
        {
            Assert.Null(Entitlement.Read(bad, key, pc.Store.DeviceId, now));
        }
    }

    [Fact]
    public async Task FourthComputer_CanReplaceAnother()
    {
        var first = new Computer("First");
        await SignUpAsync(first);
        await new Computer("Second").Client.SignInAsync(_email, Password);
        await new Computer("Third").Client.SignInAsync(_email, Password);

        var fourth = new Computer("Fourth");
        var error = await Assert.ThrowsAsync<AccountException>(() => fourth.Client.SignInAsync(_email, Password));
        Assert.Equal(AccountException.DeviceLimit, error.Code);
        Assert.Equal(["First", "Second", "Third"], error.Devices.Select(d => d.Name).Order());
        Assert.False(fourth.Client.IsSignedIn);

        var replaced = error.Devices.Single(d => d.Name == "First");
        Assert.True((await fourth.Client.SignInAsync(_email, Password, replaced.Id)).Entitled);

        await Assert.ThrowsAsync<AccountException>(first.Client.UpdateAsync);
        Assert.False(first.Client.IsSignedIn);
        Assert.Null(first.Client.Entitlement);
        Assert.Null(first.Store.Session);
    }

    [Fact]
    public async Task ExpiredAccessToken_IsRenewed_OnceForSimultaneousCalls()
    {
        var pc = new Computer();
        await SignUpAsync(pc);
        var before = pc.Store.Session!.RefreshToken;
        pc.Time.Offset = TimeSpan.FromMinutes(20);
        pc.Network.Paths.Clear();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => pc.Client.UpdateAsync()));
        Assert.Single(pc.Network.Paths, p => p == "/v1/auth/refresh");
        Assert.NotEqual(before, pc.Store.Session!.RefreshToken);
    }

    [Fact]
    public async Task ForgottenPassword_CanBeReset()
    {
        var pc = new Computer();
        await SignUpAsync(pc);
        await pc.Client.ForgotPasswordAsync(_email);
        await pc.Client.ResetPasswordAsync(_email, await CodeAsync("reset"), "a brand new password");
        await Assert.ThrowsAsync<AccountException>(pc.Client.UpdateAsync);
        var error = await Assert.ThrowsAsync<AccountException>(() => pc.Client.SignInAsync(_email, Password));
        Assert.Equal("The email or password is wrong.", error.Message);
        Assert.True((await pc.Client.SignInAsync(_email, "a brand new password")).Entitled);
    }

    [Fact]
    public async Task SignOut_WorksOffline_AndDeletingRemovesTheAccount()
    {
        var pc = new Computer();
        await SignUpAsync(pc);
        pc.Network.IsDown = true;
        await pc.Client.SignOutAsync();
        Assert.False(pc.Client.IsSignedIn);
        pc.Network.IsDown = false;

        await pc.Client.SignInAsync(_email, Password);
        var error = await Assert.ThrowsAsync<AccountException>(() => pc.Client.DeleteAccountAsync("wrong password"));
        Assert.Equal("The password is wrong.", error.Message);
        Assert.True(pc.Client.IsSignedIn);
        await pc.Client.DeleteAccountAsync(Password);
        Assert.False(pc.Client.IsSignedIn);
        await Assert.ThrowsAsync<AccountException>(() => pc.Client.SignInAsync(_email, Password));
    }

    [Fact]
    public async Task Checkout_OpensStripe()
    {
        var pc = new Computer();
        await SignUpAsync(pc);
        var error = await Assert.ThrowsAsync<AccountException>(pc.Client.GetBillingPortalUrlAsync);
        Assert.Equal("no_subscription", error.Code);
        Assert.Equal("checkout.stripe.com", (await pc.Client.GetCheckoutUrlAsync()).Host);
        Assert.Equal(Uri.UriSchemeHttps, (await pc.Client.GetBillingPortalUrlAsync()).Scheme);
    }

    private async Task SignUpAsync(Computer pc)
    {
        await pc.Client.RegisterAsync(_email, Password);
        var error = await Assert.ThrowsAsync<AccountException>(() => pc.Client.SignInAsync(_email, Password));
        Assert.Equal(AccountException.EmailNotVerified, error.Code);
        await pc.Client.VerifyAsync(_email, Password, await CodeAsync("Your Cooldown code"));
        Assert.True((await pc.Client.SignInAsync(_email, Password)).Entitled);
    }

    private async Task<string> CodeAsync(string subject)
    {
        var path = Environment.GetEnvironmentVariable("COOLDOWN_TEST_API_LOG")!;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var log = await new StreamReader(file).ReadToEndAsync();
            var mail = Regex.Match(log, $@"To: {_email}\n[^\n]*{subject}[^\n]*\nYour code is (\d+)", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
            if (mail.Success)
            {
                return mail.Groups[1].Value;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"No mail with '{subject}'.");
    }

    private sealed class Computer
    {
        private static readonly Uri Api = new(Environment.GetEnvironmentVariable("COOLDOWN_TEST_API")
            ?? throw new InvalidOperationException("Set COOLDOWN_TEST_API to a running backend."));

        private readonly string _name;

        public Computer(string name = "PC")
        {
            _name = name;
            Restart();
        }

        public static string PublicKey { get; } = GetPublicKey();

        public MemoryStore Store { get; } = new();

        public Network Network { get; private set; } = null!;

        public Clock Time { get; } = new();

        public AccountClient Client { get; private set; } = null!;

        public void Restart()
        {
            Network = new Network();
            Client = new AccountClient(new HttpClient(Network) { BaseAddress = Api }, PublicKey, Store, _name, Time);
        }

        private static string GetPublicKey()
        {
            using var http = new HttpClient();
            return http.GetStringAsync(new Uri(Api, "v1/public-key")).GetAwaiter().GetResult();
        }
    }

    private sealed class MemoryStore : IAccountStore
    {
        public string DeviceId { get; } = Guid.NewGuid().ToString("N");

        public AccountSession? Session { get; private set; }

        public AccountSession? Load() => Session;

        public void Save(AccountSession? session) => Session = session;
    }

    private sealed class Network() : DelegatingHandler(new HttpClientHandler())
    {
        public bool IsDown { get; set; }

        public System.Collections.Concurrent.ConcurrentBag<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return IsDown ? throw new HttpRequestException("down") : base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }
}
