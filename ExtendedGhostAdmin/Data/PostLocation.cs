namespace ExtendedGhostAdmin.Data;

/// <summary>
/// Ein Ort, der zu einem Ghost-Beitrag gehört (ReiseMapGenerator). Vorschläge der KI werden erst nach
/// Bestätigung auf der Reisekarte gezeigt.
/// </summary>
public class PostLocation
{
    public int Id { get; set; }

    // Instanz und Beitrag
    public string GhostInstanceId { get; set; } = "";
    public string PostId { get; set; } = "";
    public string PostSlug { get; set; } = "";
    public string PostTitle { get; set; } = "";
    public string? PostUrl { get; set; }
    public DateTime? PostPublishedAt { get; set; }
    public string? FeatureImage { get; set; }

    // Ort
    public string PlaceName { get; set; } = "";
    public string? Country { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }

    /// <summary>Herkunft der Koordinaten: "OpenStreetMap", "KI (geschätzt)" oder "Manuell".</summary>
    public string Source { get; set; } = "";

    /// <summary>Sicherheit der KI (0–1), bei manuellen Orten leer.</summary>
    public double? Confidence { get; set; }

    /// <summary>Begründung der KI bzw. Hinweise (z. B. Abweichung zwischen KI-Schätzung und OpenStreetMap).</summary>
    public string? Reason { get; set; }

    /// <summary>Nur bestätigte Orte erscheinen auf der Reisekarte.</summary>
    public bool IsConfirmed { get; set; }

    /// <summary>Reihenfolge innerhalb des Beitrags (Hauptort zuerst).</summary>
    public int SortOrder { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
