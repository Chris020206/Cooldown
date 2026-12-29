using System.IO;

namespace Cooldown.Desktop.Services;

public static class UserDataPaths
{
    public static string Directory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CooldownGG");
}
