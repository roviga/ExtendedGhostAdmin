using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ExtendedGhostAdmin.Data;
using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

/// <summary>Sendet fertige Texte an Bluesky und Mastodon. Wird nur vom Knopf auf der Seite „Social Posts“ aufgerufen.</summary>
public partial class SocialPublishService(IHttpClientFactory httpClientFactory, ILogger<SocialPublishService> logger)
{
    public const int BlueskyLimit = 300;
    public const int MastodonLimit = 500;

    // Bluesky nimmt für die Link-Karte Bilder bis 976,56 KB an
    private const int BlueskyMaxImageBytes = 976_560;

    // Mastodon zählt jede Adresse als 23 Zeichen, egal wie lang sie ist
    private const int MastodonUrlLength = 23;

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?<![\p{L}\p{N}_#/])#([\p{L}\p{N}_]*\p{L}[\p{L}\p{N}_]*)")]
    private static partial Regex HashtagRegex();

    /// <summary>Länge wie bei Bluesky gezählt (zusammengesetzte Zeichen wie Emojis zählen einfach).</summary>
    public static int BlueskyLength(string text) => new StringInfo(text).LengthInTextElements;

    public static int MastodonLength(string text) => UrlRegex().Replace(text, new string('x', MastodonUrlLength)).Length;

    /// <summary>Postet auf Bluesky mit Link-Karte zum Beitrag und liefert die Adresse des Posts.</summary>
    public async Task<string> SendToBlueskyAsync(SocialAccount account, SocialDraft draft, CancellationToken cancellationToken = default)
    {
        if (!account.HasBluesky)
            throw new InvalidOperationException("Für diesen Blog ist kein Bluesky-Konto eingetragen.");

        var client = Client();
        string service = NormalizeServer(account.BlueskyService.Length > 0 ? account.BlueskyService : "https://bsky.social");

        var session = await PostJsonAsync(client, $"{service}/xrpc/com.atproto.server.createSession", null,
            new JsonObject { ["identifier"] = account.BlueskyHandle.TrimStart('@'), ["password"] = account.BlueskyAppPassword }, cancellationToken);
        string token = session["accessJwt"]?.GetValue<string>() ?? throw new InvalidOperationException("Bluesky hat keine Sitzung geliefert.");
        string did = session["did"]?.GetValue<string>() ?? throw new InvalidOperationException("Bluesky hat keine Konto-Kennung geliefert.");

        var external = new JsonObject { ["uri"] = draft.PostUrl, ["title"] = draft.PostTitle, ["description"] = draft.Description };
        if (await UploadThumbAsync(client, service, token, draft.FeatureImage, cancellationToken) is { } thumb)
            external["thumb"] = thumb;

        var record = new JsonObject
        {
            ["$type"] = "app.bsky.feed.post",
            ["text"] = draft.BlueskyText,
            ["createdAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["langs"] = new JsonArray("de"),
            ["embed"] = new JsonObject { ["$type"] = "app.bsky.embed.external", ["external"] = external }
        };
        var facets = BuildFacets(draft.BlueskyText);
        if (facets.Count > 0) record["facets"] = facets;

        var created = await PostJsonAsync(client, $"{service}/xrpc/com.atproto.repo.createRecord", token,
            new JsonObject { ["repo"] = did, ["collection"] = "app.bsky.feed.post", ["record"] = record }, cancellationToken);

        // at://did/app.bsky.feed.post/<rkey> → Adresse in der Bluesky-App
        string rkey = (created["uri"]?.GetValue<string>() ?? "").Split('/').Last();
        logger.LogInformation("Bluesky: Post zu \"{Title}\" gesendet", draft.PostTitle);
        return $"https://bsky.app/profile/{did}/post/{rkey}";
    }

    /// <summary>Links und Hashtags muss man Bluesky als Bereiche in UTF-8-Bytes angeben, sonst sind sie nur Text.</summary>
    internal static JsonArray BuildFacets(string text)
    {
        var facets = new JsonArray();
        void Add(int index, int length, JsonObject feature)
        {
            int start = Encoding.UTF8.GetByteCount(text.AsSpan(0, index));
            facets.Add(new JsonObject
            {
                ["index"] = new JsonObject { ["byteStart"] = start, ["byteEnd"] = start + Encoding.UTF8.GetByteCount(text.AsSpan(index, length)) },
                ["features"] = new JsonArray(feature)
            });
        }

        foreach (Match match in UrlRegex().Matches(text))
        {
            // Satzzeichen am Ende gehören nicht zur Adresse
            string url = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')');
            Add(match.Index, url.Length, new JsonObject { ["$type"] = "app.bsky.richtext.facet#link", ["uri"] = url });
        }
        foreach (Match match in HashtagRegex().Matches(text))
            Add(match.Index, match.Length, new JsonObject { ["$type"] = "app.bsky.richtext.facet#tag", ["tag"] = match.Groups[1].Value });
        return facets;
    }

    // Beitragsbild für die Link-Karte; ohne Bild geht der Post trotzdem raus
    private async Task<JsonNode?> UploadThumbAsync(HttpClient client, string service, string token, string? image, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(image)) return null;
        try
        {
            // Ghost liefert verkleinerte Fassungen unter /content/images/size/w1000/...
            string small = image.Contains("/content/images/size/") ? image : image.Replace("/content/images/", "/content/images/size/w1000/");
            foreach (var url in new[] { small, image }.Distinct())
            {
                using var response = await client.GetAsync(url, cancellationToken);
                if (!response.IsSuccessStatusCode) continue;
                string contentType = response.Content.Headers.ContentType?.MediaType ?? "";
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (!contentType.StartsWith("image/") || bytes.Length > BlueskyMaxImageBytes) continue;

                using var request = new HttpRequestMessage(HttpMethod.Post, $"{service}/xrpc/com.atproto.repo.uploadBlob") { Content = new ByteArrayContent(bytes) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var upload = await client.SendAsync(request, cancellationToken);
                var answer = await upload.Content.ReadAsStringAsync(cancellationToken);
                if (!upload.IsSuccessStatusCode) throw new InvalidOperationException($"{(int)upload.StatusCode}: {ErrorText(answer)}");
                return JsonNode.Parse(answer)?["blob"]?.DeepClone();
            }
            logger.LogWarning("Bluesky: Kein passendes Vorschaubild für {Image} (zu groß oder nicht ladbar)", image);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Bluesky: Vorschaubild nicht hochgeladen: {Message}", ex.Message);
        }
        return null;
    }

    /// <summary>Postet öffentlich auf Mastodon und liefert die Adresse des Posts.</summary>
    public async Task<string> SendToMastodonAsync(SocialAccount account, SocialDraft draft, CancellationToken cancellationToken = default)
    {
        if (!account.HasMastodon)
            throw new InvalidOperationException("Für diesen Blog ist kein Mastodon-Konto eingetragen.");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{NormalizeServer(account.MastodonServer)}/api/v1/statuses")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["status"] = draft.MastodonText,
                ["visibility"] = "public",
                ["language"] = "de"
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.MastodonToken);
        // Verhindert einen doppelten Post, falls die Antwort unterwegs verloren geht und nochmals gesendet wird
        request.Headers.Add("Idempotency-Key", $"{draft.GhostInstanceId}-{draft.PostId}");

        using var response = await Client().SendAsync(request, cancellationToken);
        var answer = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Mastodon antwortet mit {(int)response.StatusCode}: {ErrorText(answer)}");

        logger.LogInformation("Mastodon: Post zu \"{Title}\" gesendet", draft.PostTitle);
        return JsonNode.Parse(answer)?["url"]?.GetValue<string>() ?? "";
    }

    /// <summary>Adresse ohne Schluss-Schrägstrich; „mastodon.social“ reicht als Eingabe.</summary>
    public static string NormalizeServer(string server)
    {
        server = server.Trim().TrimEnd('/');
        return server.Contains("://") ? server : "https://" + server;
    }

    private HttpClient Client()
    {
        var client = httpClientFactory.CreateClient("social");
        client.Timeout = TimeSpan.FromSeconds(60);
        return client;
    }

    private static async Task<JsonNode> PostJsonAsync(HttpClient client, string url, string? token, JsonObject body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request, cancellationToken);
        var answer = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Bluesky antwortet mit {(int)response.StatusCode}: {ErrorText(answer)}");
        return JsonNode.Parse(answer) ?? throw new InvalidOperationException("Bluesky hat eine leere Antwort geliefert.");
    }

    // Fehlertext aus der Antwort: Bluesky nutzt "message", Mastodon "error"
    private static string ErrorText(string answer)
    {
        try
        {
            var json = JsonNode.Parse(answer);
            if (json?["message"]?.GetValue<string>() is { } message) return message;
            if (json?["error"]?.GetValue<string>() is { } error) return error;
        }
        catch (JsonException)
        {
            // Kein JSON (z. B. Fehlerseite eines Proxys) – dann den Anfang der Antwort zeigen
        }
        return answer[..Math.Min(answer.Length, 300)];
    }
}
