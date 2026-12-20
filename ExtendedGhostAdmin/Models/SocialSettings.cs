namespace ExtendedGhostAdmin.Models;

/// <summary>
/// Einstellungen der Social Posts (Datei social-settings.json, nicht in Git – enthält Zugangsdaten).
/// Die KI kommt aus den ReiseMap-Einstellungen.
/// </summary>
public class SocialSettings
{
    /// <summary>Konten je Ghost-Instanz (Schlüssel: Instanz-Id).</summary>
    public Dictionary<string, SocialAccount> Blogs { get; set; } = new();

    /// <summary>Zusätzliche Anweisung an die KI (Tonfall, feste Hashtags ...), optional.</summary>
    public string ExtraInstructions { get; set; } = "";

    /// <summary>Abstand der Prüfung auf neue Beiträge in Minuten.</summary>
    public int CheckMinutes { get; set; } = 15;

    public SocialAccount AccountOf(string instanceId) => Blogs.TryGetValue(instanceId, out var account) ? account : new SocialAccount();
}

public class SocialAccount
{
    /// <summary>Neue Beiträge dieses Blogs automatisch als Entwurf anlegen.</summary>
    public bool Watch { get; set; }

    /// <summary>Beginn der Überwachung: nur danach veröffentlichte Beiträge gelten als neu, nicht der ganze Bestand.</summary>
    public DateTime? WatchSince { get; set; }

    public string BlueskyHandle { get; set; } = "";
    public string BlueskyAppPassword { get; set; } = "";
    public string BlueskyService { get; set; } = "https://bsky.social";

    public string MastodonServer { get; set; } = "";
    public string MastodonToken { get; set; } = "";

    public bool HasBluesky => BlueskyHandle.Length > 0 && BlueskyAppPassword.Length > 0;
    public bool HasMastodon => MastodonServer.Length > 0 && MastodonToken.Length > 0;
}
