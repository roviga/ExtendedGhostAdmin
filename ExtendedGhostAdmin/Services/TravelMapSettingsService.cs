using System.Text.Json;
using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

/// <summary>Lädt und speichert die Einstellungen des ReiseMapGenerators (travel-map-settings.json).</summary>
public class TravelMapSettingsService
{
    private readonly string _path;
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public TravelMapSettingsService(IWebHostEnvironment env)
    {
        _path = Path.Combine(env.ContentRootPath, "travel-map-settings.json");
    }

    public TravelMapSettings Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path)) return new TravelMapSettings();
            return JsonSerializer.Deserialize<TravelMapSettings>(File.ReadAllText(_path), Options) ?? new TravelMapSettings();
        }
    }

    public void Save(TravelMapSettings settings)
    {
        lock (_lock)
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(settings, Options));
        }
    }
}
