namespace ExtendedGhostAdmin.Models;

public class GhostPost
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Html { get; set; } = "";
    public string Lexical { get; set; } = "";
    // og_image, twitter_image, Code-Injection – nur für die Suche nach Bild-Referenzen
    public string OtherImageFields { get; set; } = "";
    public string? FeatureImage { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? PublishedAt { get; set; }
    /// <summary>Öffentliche Adresse des Beitrags</summary>
    public string? Url { get; set; }
    public string Status { get; set; } = "";
    /// <summary>public, members, paid oder tiers</summary>
    public string Visibility { get; set; } = "";
}

/// <summary>Kenndaten einer Ghost-Seite (z. B. der Reisekarte).</summary>
public record GhostPageInfo(string Id, string Slug, string Url, string Status, string UpdatedAt);

/// <summary>Ein Beitrag mit seinen Themen in Ghost-Reihenfolge (das erste ist das Hauptthema).</summary>
public record GhostPostTags(string Id, string Slug, string Title, string UpdatedAt, List<GhostTag> Tags, string PublishedAt = "");
