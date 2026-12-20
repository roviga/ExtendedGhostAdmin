namespace ExtendedGhostAdmin.Models;

/// <summary>Ein Ghost-Mitglied (Admin API members/). Mitglieder haben in Ghost kein Passwort – sie melden sich per E-Mail-Link an.</summary>
public class GhostMember
{
    public string Id { get; set; } = "";
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>"free", "paid" (Stripe-Abo), "comped" (Tier gratis vergeben) oder "gift" (Geschenk-Abo).</summary>
    public string Status { get; set; } = "free";
    public List<GhostMemberTier> Tiers { get; set; } = new();
    public List<string> Labels { get; set; } = new();
    /// <summary>Tiers mit laufendem Stripe-Abo – die kann man hier nicht entfernen.</summary>
    public HashSet<string> PaidTierIds { get; set; } = new();
    public DateTime? CreatedAt { get; set; }
}

public record GhostMemberTier(string Id, string Name);

public record GhostMemberPage(List<GhostMember> Members, int Page, int Pages, int Total);
