namespace Cooldown.Blocker.Core;

/// <summary>
/// Processes that must never be terminated, even if a user adds them to the blocked list.
/// The service runs as SYSTEM, so killing one of these could crash or lock the user out of Windows.
/// </summary>
public static class ProtectedProcesses
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cooldown", "Cooldown.Desktop", "Cooldown.Service", "Cooldown.Blocker", "Cooldown.Blocker.Core",
        "System", "Idle", "Registry", "Secure System", "Memory Compression", "smss", "csrss", "wininit",
        "winlogon", "services", "lsass", "lsaiso", "svchost", "dwm", "explorer", "fontdrvhost", "sihost",
        "ctfmon", "conhost", "dllhost", "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost",
        "LogonUI", "userinit", "taskhostw", "spoolsv", "audiodg", "WmiPrvSE", "MsMpEng", "NisSrv",
        "SecurityHealthService", "TrustedInstaller", "msiexec"
    };

    public static bool Contains(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) && Names.Contains(NameNormalizer.NormalizeProcessName(processName));
}
