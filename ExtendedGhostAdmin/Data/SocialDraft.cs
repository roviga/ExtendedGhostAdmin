namespace ExtendedGhostAdmin.Data;

/// <summary>
/// Entwurf der Social-Media-Posts zu einem Ghost-Beitrag. Die KI erzeugt die Texte, gesendet wird nur auf Knopfdruck.
/// Pro Beitrag gibt es genau einen Entwurf – so wird kein Beitrag zweimal angekündigt.
/// </summary>
public class SocialDraft
{
    public int Id { get; set; }

    // Instanz und Beitrag
    public string GhostInstanceId { get; set; } = "";
    public string PostId { get; set; } = "";
    public string PostTitle { get; set; } = "";
    public string PostUrl { get; set; } = "";
    public DateTime? PostPublishedAt { get; set; }
    public string? FeatureImage { get; set; }

    /// <summary>Anfang des öffentlichen Beitragstextes für die Link-Karte auf Bluesky.</summary>
    public string Description { get; set; } = "";

    // Texte
    public string BlueskyText { get; set; } = "";
    public string MastodonText { get; set; } = "";

    // Gesendet (Adresse nur beim Senden aus der App, nicht bei „als gesendet markieren“)
    public DateTime? BlueskySentAt { get; set; }
    public string? BlueskyUrl { get; set; }
    public DateTime? MastodonSentAt { get; set; }
    public string? MastodonUrl { get; set; }

    /// <summary>Von Hand als erledigt markiert – etwa wenn nur in einem der beiden Netzwerke gepostet wird.</summary>
    public bool Done { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public bool IsOpen => !Done && (BlueskySentAt == null || MastodonSentAt == null);
}
