namespace ExtendedGhostAdmin.Models;

/// <summary>Ein Ghost-Tier. Preise in Cent (kleinste Währungseinheit), wie Ghost sie liefert.</summary>
public class GhostTier
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public string? Description { get; set; }
    public bool Active { get; set; } = true;
    public string Type { get; set; } = "paid";
    /// <summary>"public" = im Portal wählbar, "none" = verborgen.</summary>
    public string Visibility { get; set; } = "public";
    public string? WelcomePageUrl { get; set; }
    public int? MonthlyPrice { get; set; }
    public int? YearlyPrice { get; set; }
    public string? Currency { get; set; }
    public List<string> Benefits { get; set; } = new();

    public bool IsFree => Type == "free";
}
