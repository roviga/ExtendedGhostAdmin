namespace ExtendedGhostAdmin.Models;

/// <summary>
/// Einstellungen des ReiseMapGenerators (Datei travel-map-settings.json, nicht in Git – enthält API-Schlüssel).
/// </summary>
public class TravelMapSettings
{
    public const string ProviderClaude = "Claude";
    public const string ProviderOllama = "Ollama";

    /// <summary>KI für die Ortsbestimmung: "Claude" oder "Ollama" (Ollama Cloud).</summary>
    public string Provider { get; set; } = ProviderClaude;

    public string ClaudeApiKey { get; set; } = "";
    public string ClaudeModel { get; set; } = "claude-opus-5-5";

    public string OllamaApiKey { get; set; } = "";
    public string OllamaBaseUrl { get; set; } = "https://ollama.com";
    public string OllamaModel { get; set; } = "";

    /// <summary>Koordinaten der KI-Vorschläge über OpenStreetMap (Nominatim) nachschlagen.</summary>
    public bool UseGeocoding { get; set; } = true;

    /// <summary>Kontakt-Adresse für Nominatim (laut Nutzungsrichtlinie erwünscht), optional.</summary>
    public string GeocodingEmail { get; set; } = "";

    // Ghost-Seite mit der Karte
    public string MapPageTitle { get; set; } = "Reisekarte";
    public string MapPageSlug { get; set; } = "reisekarte";
    public string MapIntro { get; set; } = "";
    public int MapHeight { get; set; } = 600;
}
