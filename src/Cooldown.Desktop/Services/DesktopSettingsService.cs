using System.IO;
using System.Text.Json;

namespace Cooldown.Desktop.Services;

public sealed record DesktopSettings
{
    public bool CloseToTray { get; init; } = true;

    public bool ShowNotifications { get; init; } = true;

    public int DefaultDurationMinutes { get; init; } = 30;

    public bool HasSeenWelcome { get; init; }
}

public sealed class DesktopSettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;

    public DesktopSettingsService(string? directory = null)
    {
        _path = Path.Combine(directory ?? UserDataPaths.Directory, "desktop-settings.json");
    }

    public DesktopSettings Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(_path), SerializerOptions) ?? new DesktopSettings()
                : new DesktopSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new DesktopSettings();
        }
    }

    public void Save(DesktopSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(settings, SerializerOptions));
    }
}
