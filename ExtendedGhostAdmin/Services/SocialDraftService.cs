using System.Text.Json;
using ExtendedGhostAdmin.Data;
using ExtendedGhostAdmin.Models;
using Microsoft.EntityFrameworkCore;

namespace ExtendedGhostAdmin.Services;

/// <summary>
/// Findet neue Ghost-Beiträge und lässt von der KI der ReiseMap Posts für Bluesky und Mastodon entwerfen.
/// Gesendet wird hier nichts von selbst – nur über <see cref="SendAsync"/>, ausgelöst vom Knopf auf der Seite.
/// </summary>
public class SocialDraftService(
    AppDbContext db,
    GhostApiService ghostApi,
    LocationAiService ai,
    SocialPublishService publisher,
    SocialSettingsService settingsService,
    ILogger<SocialDraftService> logger)
{
    public const string Bluesky = "Bluesky";
    public const string Mastodon = "Mastodon";

    private const string MembersOnly = "<!--members-only-->";

    // Mehr Text braucht die KI für einen kurzen Post nicht
    private const int MaxPromptText = 12000;

    // Obergrenze je Prüfung: Kommen viele Beiträge auf einmal, verteilen sich die KI-Kosten auf mehrere Durchläufe
    private const int MaxDraftsPerCheck = 5;

    // Automatische Prüfung und Knopf „Jetzt prüfen“ dürfen nicht gleichzeitig Entwürfe anlegen
    private static readonly SemaphoreSlim CheckLock = new(1, 1);

    private const string Instructions = """
        Du schreibst für einen Reiseblog kurze Posts, die in sozialen Netzwerken auf einen neuen Blogbeitrag hinweisen.

        Regeln:
        - Schreibe in der Sprache des Beitrags.
        - Nur Inhalte aus dem Beitrag: keine Orte, Erlebnisse, Zahlen oder Bewertungen erfinden.
        - Persönlich und natürlich aus Sicht der Autoren, keine Werbesprache und keine Klickköder. Höchstens ein Emoji.
        - Keine Adresse und kein „Link in der Bio“: Der Link zum Beitrag wird automatisch ergänzt.
        - bluesky: höchstens 240 Zeichen, inklusive 1 bis 2 passender Hashtags am Ende.
        - mastodon: höchstens 420 Zeichen, inklusive 2 bis 4 passender Hashtags am Ende (mehrere Wörter im CamelCase, z. B. #AltesLand).

        Antworte ausschließlich mit einem JSON-Objekt dieser Form, ohne weiteren Text:
        {"bluesky": "…", "mastodon": "…"}
        """;

    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new { bluesky = new { type = "string" }, mastodon = new { type = "string" } }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "bluesky", "mastodon" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false)
    };

    public Task<List<SocialDraft>> GetDraftsAsync(string instanceId) =>
        db.SocialDrafts.AsNoTracking().Where(d => d.GhostInstanceId == instanceId)
            .OrderByDescending(d => d.PostPublishedAt).ThenByDescending(d => d.Id)
            .ToListAsync();

    /// <summary>
    /// Öffentlicher Teil eines Beitrags. Der Teil hinter der Mitgliedersperre darf nie in den Post (und auch nicht zur KI);
    /// ein Beitrag ganz ohne öffentlichen Teil wird gar nicht angekündigt (null).
    /// </summary>
    internal static string? PublicHtml(GhostPost post)
    {
        int paywall = post.Html.IndexOf(MembersOnly, StringComparison.Ordinal);
        if (paywall >= 0) return post.Html[..paywall];
        return post.Visibility == "public" ? post.Html : null;
    }

    /// <summary>Legt für neue Beiträge seit Beginn der Überwachung Entwürfe an und liefert ihre Anzahl.</summary>
    public async Task<int> CheckNewPostsAsync(GhostInstance instance, CancellationToken cancellationToken = default)
    {
        var account = settingsService.Load().AccountOf(instance.Id);
        if (!account.Watch || account.WatchSince is not { } since) return 0;

        await CheckLock.WaitAsync(cancellationToken);
        try
        {
            var posts = await ghostApi.GetPostsAsync(instance, $"status:published+published_at:>'{since:yyyy-MM-dd HH:mm:ss}'");
            var known = await KnownPostIdsAsync(instance.Id);

            int created = 0;
            foreach (var post in posts.Where(p => !known.Contains(p.Id) && PublicHtml(p) != null).OrderBy(p => p.PublishedAt).Take(MaxDraftsPerCheck))
            {
                await CreateDraftAsync(instance, post, cancellationToken);
                created++;
            }
            return created;
        }
        finally
        {
            CheckLock.Release();
        }
    }

    /// <summary>Die letzten öffentlichen Beiträge ohne Entwurf – für Beiträge von vor der Überwachung.</summary>
    public async Task<List<GhostPost>> GetRecentWithoutDraftAsync(GhostInstance instance)
    {
        var posts = await ghostApi.GetPostsAsync(instance, "status:published", limit: 30, maxPages: 1);
        var known = await KnownPostIdsAsync(instance.Id);
        return posts.Where(p => !known.Contains(p.Id) && PublicHtml(p) != null).ToList();
    }

    public async Task<SocialDraft> CreateDraftAsync(GhostInstance instance, GhostPost post, CancellationToken cancellationToken = default)
    {
        string text = LocationAiService.HtmlToText(PublicHtml(post) ?? throw new InvalidOperationException("Dieser Beitrag hat keinen öffentlichen Teil."));
        var (bluesky, mastodon) = await AskAiAsync(post, text, cancellationToken);

        var draft = new SocialDraft
        {
            GhostInstanceId = instance.Id,
            PostId = post.Id,
            PostTitle = post.Title,
            PostUrl = post.Url ?? "",
            PostPublishedAt = post.PublishedAt,
            FeatureImage = string.IsNullOrEmpty(post.FeatureImage) ? null : post.FeatureImage,
            Description = Shorten(text, 200),
            BlueskyText = bluesky,
            MastodonText = WithLink(mastodon, post.Url)
        };
        db.SocialDrafts.Add(draft);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Social Posts: Entwurf für \"{Title}\" angelegt", post.Title);
        return draft;
    }

    /// <summary>Texte neu erzeugen; bereits gesendete bleiben unverändert.</summary>
    public async Task RegenerateAsync(GhostInstance instance, int id, CancellationToken cancellationToken = default)
    {
        var draft = await db.SocialDrafts.FindAsync([id], cancellationToken) ?? throw new InvalidOperationException("Entwurf nicht gefunden.");
        await db.Entry(draft).ReloadAsync(cancellationToken);

        var post = await ghostApi.GetPostAsync(instance, draft.PostId) ?? throw new InvalidOperationException("Der Beitrag ist in Ghost nicht mehr vorhanden.");
        string text = LocationAiService.HtmlToText(PublicHtml(post) ?? throw new InvalidOperationException("Dieser Beitrag hat keinen öffentlichen Teil mehr."));
        var (bluesky, mastodon) = await AskAiAsync(post, text, cancellationToken);

        if (draft.BlueskySentAt == null) draft.BlueskyText = bluesky;
        if (draft.MastodonSentAt == null) draft.MastodonText = WithLink(mastodon, post.Url);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SaveTextAsync(int id, string network, string text)
    {
        var draft = await db.SocialDrafts.FindAsync(id) ?? throw new InvalidOperationException("Entwurf nicht gefunden.");
        if (network == Bluesky) draft.BlueskyText = text;
        else draft.MastodonText = text;
        await db.SaveChangesAsync();
    }

    /// <summary>Sendet den gespeicherten Text an das Netzwerk – nur einmal je Entwurf und Netzwerk.</summary>
    public async Task SendAsync(int id, string network, CancellationToken cancellationToken = default)
    {
        var draft = await db.SocialDrafts.FindAsync([id], cancellationToken) ?? throw new InvalidOperationException("Entwurf nicht gefunden.");
        // Kann in einem zweiten Browserfenster längst gesendet worden sein
        await db.Entry(draft).ReloadAsync(cancellationToken);
        if ((network == Bluesky ? draft.BlueskySentAt : draft.MastodonSentAt) != null)
            throw new InvalidOperationException($"Dieser Post wurde bereits an {network} gesendet.");

        var account = settingsService.Load().AccountOf(draft.GhostInstanceId);
        if (network == Bluesky)
        {
            draft.BlueskyUrl = await publisher.SendToBlueskyAsync(account, draft, cancellationToken);
            draft.BlueskySentAt = DateTime.UtcNow;
        }
        else
        {
            draft.MastodonUrl = await publisher.SendToMastodonAsync(account, draft, cancellationToken);
            draft.MastodonSentAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Für Posts, die im Netzwerk selbst abgeschickt wurden.</summary>
    public async Task MarkSentAsync(int id, string network)
    {
        var draft = await db.SocialDrafts.FindAsync(id) ?? throw new InvalidOperationException("Entwurf nicht gefunden.");
        if (network == Bluesky) draft.BlueskySentAt ??= DateTime.UtcNow;
        else draft.MastodonSentAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task SetDoneAsync(int id, bool done)
    {
        var draft = await db.SocialDrafts.FindAsync(id) ?? throw new InvalidOperationException("Entwurf nicht gefunden.");
        draft.Done = done;
        await db.SaveChangesAsync();
    }

    private async Task<(string Bluesky, string Mastodon)> AskAiAsync(GhostPost post, string text, CancellationToken cancellationToken)
    {
        string extra = settingsService.Load().ExtraInstructions.Trim();
        string instructions = extra.Length > 0 ? $"{Instructions}\n\nZusätzliche Vorgaben des Blogs:\n{extra}" : Instructions;
        string userMessage = $"Titel: {post.Title}\n\nText des Beitrags:\n{Shorten(text, MaxPromptText)}";

        string answer = await ai.AskJsonAsync(instructions, Schema, userMessage, cancellationToken);
        var root = LocationAiService.ReadFirstJsonValue(answer);
        string bluesky = root is { ValueKind: JsonValueKind.Object } r ? LocationAiService.GetText(r, "bluesky") : "";
        string mastodon = root is { ValueKind: JsonValueKind.Object } o ? LocationAiService.GetText(o, "mastodon") : "";
        if (bluesky.Length == 0 || mastodon.Length == 0)
            throw new InvalidOperationException($"Die KI hat keine zwei Texte geliefert. Antwortbeginn: {Shorten(answer, 200)}");
        return (bluesky, mastodon);
    }

    private async Task<HashSet<string>> KnownPostIdsAsync(string instanceId) =>
        (await db.SocialDrafts.AsNoTracking().Where(d => d.GhostInstanceId == instanceId).Select(d => d.PostId).ToListAsync()).ToHashSet();

    // Auf Bluesky steht der Link in der Karte, auf Mastodon im Text (die Vorschaukarte baut Mastodon daraus)
    private static string WithLink(string text, string? url) => string.IsNullOrEmpty(url) ? text : $"{text}\n\n{url}";

    private static string Shorten(string text, int length)
    {
        text = text.Replace('\n', ' ').Trim();
        return text.Length <= length ? text : text[..length].TrimEnd() + " …";
    }
}
