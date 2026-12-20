using System.Text.Json.Serialization;

namespace ExtendedGhostAdmin.Models;

public class GhostConfig
{
    /// <summary>Höchstens so viele Ghost-Instanzen werden verwaltet.</summary>
    public const int MaxInstances = 3;

    public List<GhostInstance> Instances { get; set; } = new();

    /// <summary>Lesefehler der Datei. Solange gesetzt, wird nicht gespeichert, damit die Datei unverändert bleibt.</summary>
    [JsonIgnore]
    public string? LoadError { get; set; }

    /// <summary>Hinweis, z. B. wenn die Datei mehr Instanzen enthält als erlaubt.</summary>
    [JsonIgnore]
    public string? Warning { get; set; }

    [JsonIgnore]
    public bool IsFull => Instances.Count >= MaxInstances;
}
