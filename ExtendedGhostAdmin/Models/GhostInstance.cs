using System.Text.Json.Serialization;

namespace ExtendedGhostAdmin.Models;

public class GhostInstance
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string AdminApiKey { get; set; } = "";
    public string ContentApiKey { get; set; } = "";
    public string ImageFolderPath { get; set; } = "";

    /// <summary>Ghost Admin dieser Instanz</summary>
    [JsonIgnore]
    public string AdminUrl => Url.TrimEnd('/') + "/ghost/";
}
