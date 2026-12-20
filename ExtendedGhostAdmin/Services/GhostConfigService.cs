using System.Runtime.CompilerServices;
using System.Text.Json;
using ExtendedGhostAdmin.Models;

[assembly: InternalsVisibleTo("ExtendedGhostAdmin.Tests")]

namespace ExtendedGhostAdmin.Services;

public class GhostConfigService
{
    private readonly string _configPath;
    private readonly object _lock = new();

    public GhostConfigService(IWebHostEnvironment env)
        : this(Path.Combine(env.ContentRootPath, "ghost-instances.json"))
    {
    }

    internal GhostConfigService(string configPath)
    {
        _configPath = configPath;
    }

    public GhostConfig Load()
    {
        if (!File.Exists(_configPath))
        {
            var empty = new GhostConfig();
            Save(empty);
            return empty;
        }

        try
        {
            var json = File.ReadAllText(_configPath);
            var config = JsonSerializer.Deserialize<GhostConfig>(json, GetOptions()) ?? new GhostConfig();
            if (config.Instances.Count > GhostConfig.MaxInstances)
            {
                config.Warning = $"ghost-instances.json enthält {config.Instances.Count} Instanzen, erlaubt sind {GhostConfig.MaxInstances}. " +
                                 "Alle bleiben erhalten, es können aber keine neuen angelegt werden.";
            }
            return config;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new GhostConfig
            {
                LoadError = $"ghost-instances.json konnte nicht gelesen werden und wurde nicht verändert: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Fügt eine Instanz hinzu und speichert. Liefert false, wenn die Obergrenze erreicht ist
    /// oder die Datei nicht gelesen werden konnte.
    /// </summary>
    public bool TryAddInstance(GhostConfig config, GhostInstance instance)
    {
        if (config.LoadError is not null || config.IsFull) return false;

        config.Instances.Add(instance);
        Save(config);
        return true;
    }

    public void Save(GhostConfig config)
    {
        if (config.LoadError is not null)
            throw new InvalidOperationException(config.LoadError);

        lock (_lock)
        {
            var json = JsonSerializer.Serialize(config, GetOptions());
            File.WriteAllText(_configPath, json);
        }
    }

    private static JsonSerializerOptions GetOptions() => new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}
