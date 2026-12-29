using System.Diagnostics;
using Cooldown.Desktop.IPC;
using Cooldown.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cooldown.Service.Tests;

/// <summary>
/// Runs the real service host and the real desktop pipe client against each other.
/// </summary>
public sealed class ServiceTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private readonly string _directory = Directory.CreateTempSubdirectory("cooldown-tests-").FullName;
    private readonly string _pipeName = "cooldown-test-" + Guid.NewGuid().ToString("N");
    private readonly List<Process> _processes = new();
    private readonly List<NamedPipeClient> _clients = new();
    private IHost? _host;

    private string DatabasePath => Path.Combine(_directory, "service.db");

    public Task InitializeAsync() => StartServiceAsync();

    public async Task DisposeAsync()
    {
        foreach (var client in _clients)
        {
            await client.DisposeAsync();
        }

        await StopServiceAsync();
        foreach (var process in _processes.Where(p => !p.HasExited))
        {
            process.Kill();
            process.WaitForExit();
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Service_ClosesRunningAndRelaunchedApps_WithoutTheDesktopApp()
    {
        var (app, start) = CreateFakeApp();
        var running = start();
        var client = await ConnectAsync();
        Assert.True((await CreateLockAsync(client, "Hard", 3600, app)).Success);
        await client.DisposeAsync();

        await UntilAsync(() => running.HasExited);
        var relaunched = start();
        await UntilAsync(() => relaunched.HasExited);
    }

    [Fact]
    public async Task HardLock_CannotBeCanceledReplacedOrEmptied()
    {
        var (app, start) = CreateFakeApp();
        var client = await ConnectAsync();
        await CreateLockAsync(client, "Hard", 3600, app);

        Assert.Equal("HardLockActive", (await client.CancelLockAsync(new LockCancelRequest())).Error?.Code);
        Assert.Equal("HardLockActive", (await CreateLockAsync(client, "Soft", 60)).Error?.Code);
        Assert.Equal("HardLockActive", (await CreateLockAsync(client, "Hard", 60, app)).Error?.Code);
        var update = await client.UpdateBlockedAppsAsync(new UpdateBlockedAppsRequest { BlockedApps = new[] { "other" } });
        Assert.Equal(new[] { app, "other" }, update.Result!.BlockedApps);

        var state = await client.GetLockStateAsync();
        Assert.Equal("Hard", state.Result!.Lock!.Type);
        Assert.InRange(state.Result.Lock.RemainingSeconds, 3500, 3600);
        await UntilAsync(() => start().WaitForExit(3000));
    }

    [Fact]
    public async Task HardLock_CanBeExtended_AndKeepsItsApps()
    {
        var client = await ConnectAsync();
        await CreateLockAsync(client, "Hard", 600, "one");
        var extended = await CreateLockAsync(client, "Hard", 3600, "two");
        Assert.Equal(new[] { "one", "two" }, extended.Result!.BlockedApps);
    }

    [Fact]
    public async Task SoftLock_CanBeCanceled_AndStopsBlocking()
    {
        var (app, start) = CreateFakeApp();
        var client = await ConnectAsync();
        await CreateLockAsync(client, "Soft", 3600, app);
        Assert.True((await client.CancelLockAsync(new LockCancelRequest())).Result!.Canceled);
        Assert.False((await client.GetLockStateAsync()).Result!.HasActiveLock);

        await Task.Delay(1500);
        Assert.False(start().WaitForExit(2500));
    }

    [Fact]
    public async Task Lock_Expires_AndTheClientIsTold()
    {
        var pipe = NewClient();
        var expired = new TaskCompletionSource();
        pipe.LockStateChanged += e =>
        {
            if (!e.HasActiveLock && e.Reason == "Expired")
            {
                expired.TrySetResult();
            }
        };
        var client = await ConnectAsync(pipe);
        await CreateLockAsync(client, "Hard", 2, "app");
        await expired.Task.WaitAsync(Patience);
        Assert.False((await client.GetLockStateAsync()).Result!.HasActiveLock);
    }

    [Fact]
    public async Task Client_IsToldWhichAppWasClosed()
    {
        var (app, start) = CreateFakeApp();
        var pipe = NewClient();
        var blocked = new TaskCompletionSource<AppBlockedEventPayload>();
        pipe.AppBlocked += e => blocked.TrySetResult(e);
        var client = await ConnectAsync(pipe);
        await CreateLockAsync(client, "Soft", 3600, app);
        start();
        var payload = await blocked.Task.WaitAsync(Patience);
        Assert.Equal(app, payload.ProcessName);
        Assert.True(payload.Terminated);
    }

    [Fact]
    public async Task Lock_SurvivesServiceRestart_AndTheSameClientReconnects()
    {
        var (app, start) = CreateFakeApp();
        var client = await ConnectAsync();
        var created = await CreateLockAsync(client, "Hard", 3600, app);

        await StopServiceAsync();
        Assert.Equal("Unavailable", (await client.GetLockStateAsync()).Error?.Code);
        var launchedWhileStopped = start();
        await StartServiceAsync();

        await UntilAsync(() => launchedWhileStopped.HasExited);
        CommandResponse<LockStateResponse>? state = null;
        await UntilAsync(async () => (state = await client.GetLockStateAsync()).Success);
        Assert.Equal(created.Result!.ExpiresAtUtc, state!.Result!.Lock!.ExpiresAtUtc);
        Assert.Equal("Hard", state.Result.Lock.Type);
    }

    [Fact]
    public async Task NewClient_IsServedPromptly_AfterAnotherDisconnected()
    {
        for (var i = 0; i < 10; i++)
        {
            var client = await ConnectAsync();
            Assert.True((await client.GetLockStateAsync()).Success);
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Client_WithoutService_FailsFast()
    {
        await using var pipe = new NamedPipeClient("cooldown-missing-" + Guid.NewGuid().ToString("N"));
        pipe.Start();
        var watch = Stopwatch.StartNew();
        Assert.Equal("Unavailable", (await new LockIpcClient(pipe).GetLockStateAsync()).Error?.Code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task InvalidLockRequests_AreRejected()
    {
        var client = await ConnectAsync();
        Assert.Equal("InvalidArguments", (await CreateLockAsync(client, "Soft", 0)).Error?.Code);
        Assert.Equal("InvalidArguments", (await CreateLockAsync(client, "Medium", 60)).Error?.Code);
        Assert.Equal("InvalidArguments", (await CreateLockAsync(client, "7", 60)).Error?.Code);
    }

    [Fact]
    public async Task EmergencyUnlock_NeedsWaitAndReason_AndIsLogged()
    {
        const string reason = "My team needs me for a work call";
        var client = await ConnectAsync();
        Assert.Equal("NoActiveLock", (await client.Lock.RequestEmergencyUnlockAsync()).Error?.Code);
        await CreateLockAsync(client, "Hard", 3600, "app");

        Assert.Equal("NotRequested", (await client.Lock.ConfirmEmergencyUnlockAsync(reason)).Error?.Code);
        Assert.Equal(2, (await client.Lock.RequestEmergencyUnlockAsync()).Result!.SecondsLeft);
        Assert.Equal("TooEarly", (await client.Lock.ConfirmEmergencyUnlockAsync(reason)).Error?.Code);
        await Task.Delay(2100);
        Assert.Equal("ReasonRequired", (await client.Lock.ConfirmEmergencyUnlockAsync("  please  ")).Error?.Code);
        Assert.True((await client.GetLockStateAsync()).Result!.HasActiveLock);

        Assert.True((await client.Lock.ConfirmEmergencyUnlockAsync(reason)).Result!.Unlocked);
        Assert.False((await client.GetLockStateAsync()).Result!.HasActiveLock);
        var relapse = Assert.Single(await new SqliteRelapseEventRepository(DatabasePath).GetAllAsync());
        Assert.Equal(reason, relapse.Reason);
        Assert.Equal("Hard", relapse.LockType);
        Assert.InRange(relapse.RemainingSeconds, 3500, 3600);
    }

    [Fact]
    public async Task EmergencyUnlock_RequestDoesNotCarryOver()
    {
        const string reason = "My team needs me for a work call";
        var client = await ConnectAsync();
        await CreateLockAsync(client, "Hard", 600, "app");
        await client.Lock.RequestEmergencyUnlockAsync();
        await CreateLockAsync(client, "Hard", 3600, "app");
        await Task.Delay(2100);
        Assert.Equal("NotRequested", (await client.Lock.ConfirmEmergencyUnlockAsync(reason)).Error?.Code);

        await client.Lock.RequestEmergencyUnlockAsync();
        await client.Lock.AbortEmergencyUnlockAsync();
        await Task.Delay(2100);
        Assert.Equal("NotRequested", (await client.Lock.ConfirmEmergencyUnlockAsync(reason)).Error?.Code);
    }

    [Fact]
    public async Task Stats_CountLocksTimeAndClosedApps_AndSurviveRestart()
    {
        var (app, start) = CreateFakeApp();
        var client = await ConnectAsync();
        Assert.Equal(0, (await client.Lock.GetStatsAsync()).Result!.Total.Locks);

        await CreateLockAsync(client, "Soft", 3600, app);
        start();
        start();
        await UntilAsync(async () => (await client.Lock.GetStatsAsync()).Result!.Total.AppsClosed == 1);
        await CreateLockAsync(client, "Soft", 3600, app);
        await Task.Delay(2100);
        await client.CancelLockAsync(new LockCancelRequest());
        await UntilAsync(() => _processes.All(p => p.HasExited));

        await StopServiceAsync();
        await StartServiceAsync();
        CommandResponse<StatsResponse>? stats = null;
        await UntilAsync(async () => (stats = await client.Lock.GetStatsAsync()).Success);
        Assert.Equal(2, stats!.Result!.Total.Locks);
        Assert.Equal(1, stats.Result.Total.AppsClosed);
        // The canceled locks count only for the time they ran, not for the planned two hours.
        Assert.InRange(stats.Result.Total.LockedSeconds, 2, 60);
    }

    [Fact]
    public async Task Stats_SplitALockAtTheStartOfThePeriod()
    {
        // The service creates the database before it accepts clients.
        await ConnectAsync();
        var repository = new SqliteStatsRepository(DatabasePath);
        var midnight = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
        await repository.AddLockAsync(midnight.AddHours(-1), midnight.AddHours(2));
        await repository.AddLockAsync(midnight.AddHours(3), midnight.AddHours(9));

        Assert.Equal(new Stats(1, 3 * 3600, 0), await repository.GetAsync(midnight, midnight.AddHours(4)));
        Assert.Equal(new Stats(2, 9 * 3600, 0), await repository.GetAsync(DateTimeOffset.UnixEpoch, midnight.AddDays(1)));
    }

    private async Task StartServiceAsync()
    {
        _host = Program.CreateHostBuilder(Array.Empty<string>())
            .ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Service:PipeName"] = _pipeName,
                ["Service:DatabasePath"] = DatabasePath,
                ["Service:EmergencyUnlockWaitSeconds"] = "2"
            }))
            .Build();
        await _host.StartAsync();
    }

    private async Task StopServiceAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            await ((IAsyncDisposable)_host).DisposeAsync();
            _host = null;
        }
    }

    private NamedPipeClient NewClient()
    {
        var client = new NamedPipeClient(_pipeName);
        _clients.Add(client);
        return client;
    }

    private Task<TestClient> ConnectAsync() => ConnectAsync(NewClient());

    private static async Task<TestClient> ConnectAsync(NamedPipeClient pipe)
    {
        pipe.Start();
        await UntilAsync(() => pipe.IsConnected);
        return new TestClient(pipe);
    }

    private static Task<CommandResponse<LockCreateResponse>> CreateLockAsync(TestClient client, string type, int seconds, params string[] apps) =>
        client.CreateLockAsync(new LockCreateRequest { Type = type, DurationSeconds = seconds, BlockedApps = apps });

    /// <summary>
    /// Copies a harmless system program under a unique short name (Linux truncates names at 15 characters).
    /// </summary>
    private (string Name, Func<Process> Start) CreateFakeApp()
    {
        var name = "cd" + Guid.NewGuid().ToString("N")[..8];
        var windows = OperatingSystem.IsWindows();
        var path = Path.Combine(_directory, windows ? name + ".exe" : name);
        File.Copy(windows ? Path.Combine(Environment.SystemDirectory, "PING.EXE") : "/bin/sleep", path);
        return (name, () =>
        {
            var process = Process.Start(new ProcessStartInfo(path, windows ? "-n 60 127.0.0.1" : "60")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            _processes.Add(process);
            return process;
        });
    }

    private static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.Elapsed < Patience, "Condition was not met in time.");
            await Task.Delay(50);
        }
    }

    private sealed class TestClient : IAsyncDisposable
    {
        private readonly NamedPipeClient _pipe;
        private readonly LockIpcClient _lock;

        public TestClient(NamedPipeClient pipe)
        {
            _pipe = pipe;
            _lock = new LockIpcClient(pipe);
        }

        public LockIpcClient Lock => _lock;

        public Task<CommandResponse<LockCreateResponse>> CreateLockAsync(LockCreateRequest request) => _lock.CreateLockAsync(request);

        public Task<CommandResponse<LockCancelResponse>> CancelLockAsync(LockCancelRequest request) => _lock.CancelLockAsync(request);

        public Task<CommandResponse<LockStateResponse>> GetLockStateAsync() => _lock.GetLockStateAsync();

        public Task<CommandResponse<UpdateBlockedAppsResponse>> UpdateBlockedAppsAsync(UpdateBlockedAppsRequest request) => _lock.UpdateBlockedAppsAsync(request);

        public ValueTask DisposeAsync() => _pipe.DisposeAsync();
    }
}
