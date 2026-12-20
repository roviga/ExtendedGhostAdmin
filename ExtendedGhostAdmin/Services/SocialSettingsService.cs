using System.Text.Json;
using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

/// <summary>Lädt und speichert die Einstellungen der Social Posts (social-settings.json).</summary>
public class SocialSettingsService
{
    private readonly string _path;
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public SocialSettingsService(IWebHostEnvironment env)
    {
        _path = Path.Combine(env.ContentRootPath, "social-settings.json");
    }

    public SocialSettings Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path)) return new SocialSettings();
            return JsonSerializer.Deserialize<SocialSettings>(File.ReadAllText(_path), Options) ?? new SocialSettings();
        }
    }

    public void Save(SocialSettings settings)
    {
        lock (_lock)
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(settings, Options));
        }
    }
}
