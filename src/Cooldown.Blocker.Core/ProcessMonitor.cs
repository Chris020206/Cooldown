using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Cooldown.Blocker.Core;

public sealed class ProcessMonitor
{
    private readonly object _namesLock = new();
    private HashSet<string> _blockedNames;
    private int _checkIntervalMs;
    private readonly Microsoft.Extensions.Logging.ILogger _logger;

    public ProcessMonitor(IEnumerable<string> blockedProcessNames, int checkIntervalMs, Microsoft.Extensions.Logging.ILogger logger)
    {
        _blockedNames = CreateNameSet(blockedProcessNames);
        _checkIntervalMs = checkIntervalMs;
        _logger = logger;
    }

    public event EventHandler<ProcessDetectedEventArgs>? ProcessDetected;

    public void UpdateTargets(IEnumerable<string> blockedProcessNames)
    {
        lock (_namesLock)
        {
            _blockedNames = CreateNameSet(blockedProcessNames);
        }
    }

    public void UpdateCheckInterval(int checkIntervalMs)
    {
        _checkIntervalMs = checkIntervalMs;
    }

    public async Task StartMonitoringAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                ScanProcesses();
                await Task.Delay(_checkIntervalMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Swallow exceptions from process scanning to keep the monitor alive.
            }
        }
    }

    private void ScanProcesses()
    {
        var processes = Process.GetProcesses();
        HashSet<string> blockedSnapshot;
        lock (_namesLock)
        {
            blockedSnapshot = _blockedNames;
        }

        foreach (var proc in processes)
        {
            try
            {
                // Reported on every scan while the process runs, so a failed termination is retried.
                var name = proc.ProcessName;
                if (blockedSnapshot.Contains(name) && !ProtectedProcesses.Contains(name))
                {
                    ProcessDetected?.Invoke(this, new ProcessDetectedEventArgs
                    {
                        ProcessId = proc.Id,
                        ProcessName = name
                    });
                }
            }
            catch
            {
                // Process may have exited between enumeration and inspection.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private static HashSet<string> CreateNameSet(IEnumerable<string> names)
    {
        return new HashSet<string>(names.Select(NormalizeName), StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }
}
