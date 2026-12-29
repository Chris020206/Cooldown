using Cooldown.Persistence;
using Cooldown.Service.Engine;
using Cooldown.Service.IPC;
using Cooldown.Service.Options;
using Cooldown.Service.State;
using Cooldown.Service.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cooldown.Service;

public static class Program
{
    private const string ConsoleSwitch = "--console";

    /// <summary>
    /// Runs as a Windows service when started by the service control manager, otherwise in the console.
    /// </summary>
    public static Task Main(string[] args) =>
        CreateHostBuilder(args.Where(arg => !string.Equals(arg, ConsoleSwitch, StringComparison.OrdinalIgnoreCase)).ToArray())
            .Build()
            .RunAsync();

    public static IHostBuilder CreateHostBuilder(string[] args)
    {
        var isWindowsService = WindowsServiceHelpers.IsWindowsService();
        return Host.CreateDefaultBuilder(args)
            .UseWindowsService(options => options.ServiceName = "CooldownService")
            .ConfigureLogging((context, logging) =>
            {
                logging.ClearProviders();
                logging.AddConfiguration(context.Configuration.GetSection("Logging"));
                if (isWindowsService && OperatingSystem.IsWindows())
                {
                    logging.AddEventLog(settings => settings.SourceName = "CooldownService");
                }
                else
                {
                    logging.AddConsole();
                }
            })
            .ConfigureServices((context, services) =>
            {
                services.Configure<ServiceOptions>(context.Configuration.GetSection("Service"));

                services.AddSingleton(sp => new SqliteDatabaseInitializer(DatabasePath(sp), sp.GetService<ILogger<SqliteDatabaseInitializer>>()));
                services.AddSingleton<ILockStateRepository>(sp => new SqliteLockStateRepository(DatabasePath(sp), sp.GetService<ILogger<SqliteLockStateRepository>>()));
                services.AddSingleton<ISettingsRepository>(sp => new SqliteSettingsRepository(DatabasePath(sp), sp.GetService<ILogger<SqliteSettingsRepository>>()));

                services.AddSingleton<IRelapseEventRepository>(sp => new SqliteRelapseEventRepository(DatabasePath(sp)));

                services.AddSingleton<IStatsRepository>(sp => new SqliteStatsRepository(DatabasePath(sp)));

                services.AddSingleton<StatsRecorder>();
                services.AddSingleton<EmergencyUnlock>();
                services.AddSingleton<ILockStateManager, SqliteLockStateManager>();
                services.AddSingleton<INamedPipeServer, NamedPipeServer>();
                services.AddSingleton<IBlockingEngine, CoreBlockingEngine>();

                services.AddHostedService<BlockingServiceWorker>();
            });
    }

    private static string DatabasePath(IServiceProvider services)
    {
        var configured = services.GetRequiredService<IOptions<ServiceOptions>>().Value.DatabasePath;
        return string.IsNullOrWhiteSpace(configured) ? PersistencePaths.GetServiceDatabasePath() : configured;
    }
}
