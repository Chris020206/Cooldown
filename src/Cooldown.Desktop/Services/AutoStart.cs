using Microsoft.Win32;

namespace Cooldown.Desktop.Services;

public interface IAutoStart
{
    bool IsEnabled { get; set; }
}

/// <summary>
/// Starts the app minimized when the user signs in, through the user's Run key.
/// </summary>
public sealed class RegistryAutoStart : IAutoStart
{
    public const string MinimizedSwitch = "--minimized";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Cooldown.gg";

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) != null;
        }

        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
            {
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {MinimizedSwitch}");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
    }
}
