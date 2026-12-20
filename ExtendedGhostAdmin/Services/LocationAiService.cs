using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using ExtendedGhostAdmin.Models;
using HtmlAgilityPack;

namespace ExtendedGhostAdmin.Services;

/// <summary>Ein von der KI erkannter Ort.</summary>
public record PlaceSuggestion(string Name, string Country, string Query, double Latitude, double Longitude, double Confidence, string Reason);

/// <summary>
/// Ermittelt per KI (Claude oder Ollama Cloud) die Orte, die ein Reisebeitrag beschreibt.
/// Beide Anbieter bekommen dieselbe Anweisung und dasselbe JSON-Schema für die Antwort.
/// </summary>
public class LocationAiService(TravelMapSettingsService settingsService, IHttpClientFactory httpClientFactory, ILogger<LocationAiService> logger)
{
    private const string Instructions = """
        Du hilfst, Beiträge eines deutschsprachigen Reiseblogs auf einer Landkarte zu verorten.
        Lies den Beitrag und bestimme die Orte, die er beschreibt – also wo die Autoren waren oder was sie besucht haben
        (Städte, Dörfer, Sehenswürdigkeiten, Strände, Berge, Wanderziele). Bildunterschriften zählen mit.

        Regeln:
        - Nur Orte, die der Beitrag tatsächlich beschreibt. Keine Orte, die nur zum Vergleich oder nebenbei erwähnt werden
          (z. B. Abflughafen zu Hause, „wie in Rom“).
        - Den wichtigsten Ort (Hauptziel des Beitrags) zuerst, danach in der Reihenfolge, in der sie besucht wurden.
        - Höchstens 10 Orte. Ist kein Ort erkennbar, gib eine leere Liste zurück.
        - name: Ortsname auf Deutsch, wie ihn ein Leser erwartet.
        - country: Land auf Deutsch.
        - query: Suchbegriff für OpenStreetMap, möglichst eindeutig, z. B. „Kourion, Limassol, Zypern“ oder „Caledonia-Wasserfall, Troodos, Cyprus“.
        - latitude/longitude: deine beste Schätzung in Dezimalgrad (WGS84).
        - confidence: 0 bis 1 – wie sicher der Ort aus dem Text hervorgeht.
        - reason: ein kurzer Satz mit dem Textbezug.

        Antworte ausschließlich mit einem JSON-Objekt dieser Form, ohne weiteren Text:
        {"places": [{"name": "…", "country": "…", "query": "…", "latitude": 34.67, "longitude": 32.88, "confidence": 0.9, "reason": "…"}]}
        """;

    // JSON-Schema der Antwort (gilt für Claude und Ollama)
    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            places = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        name = new { type = "string" },
                        country = new { type = "string" },
                        query = new { type = "string" },
                        latitude = new { type = "number" },
                        longitude = new { type = "number" },
                        confidence = new { type = "number" },
                        reason = new { type = "string" }
                    },
                    required = new[] { "name", "country", "query", "latitude", "longitude", "confidence", "reason" },
                    additionalProperties = false
                }
            }
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "places" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false)
    };

    /// <param name="hint">Zusatzinfo des Benutzers zur Suche, z. B. „Gemeint ist Paphos auf Zypern, nicht in Griechenland“.</param>
    public async Task<List<PlaceSuggestion>> SuggestAsync(GhostPost post, CancellationToken cancellationToken = default, string? hint = null)
    {
        string text = HtmlToText(post.Html);
        if (text.Length == 0 && post.Title.Length == 0)
            return new();

        var date = (post.PublishedAt ?? post.CreatedAt)?.ToString("dd.MM.yyyy") ?? "unbekannt";
        string userMessage = $"Titel: {post.Title}\nVeröffentlicht: {date}\n\nText des Beitrags:\n{text}";
        if (!string.IsNullOrWhiteSpace(hint))
            userMessage += $"\n\nZusatzinfo des Blog-Autors zu dieser Suche (hat Vorrang vor deiner eigenen Einschätzung):\n{hint.Trim()}";

        var places = ParsePlaces(await AskJsonAsync(Instructions, Schema, userMessage, cancellationToken));
        logger.LogInformation("KI ({Provider}) hat {Count} Ort(e) für \"{Title}\" vorgeschlagen", settingsService.Load().Provider, places.Count, post.Title);
        return places;
    }

    /// <summary>Fragt die in der ReiseMap eingestellte KI (Claude oder Ollama) und liefert deren JSON-Antwort als Text.</summary>
    public Task<string> AskJsonAsync(string instructions, Dictionary<string, JsonElement> schema, string userMessage, CancellationToken cancellationToken = default)
    {
        var settings = settingsService.Load();
        return settings.Provider == TravelMapSettings.ProviderOllama
            ? AskOllamaAsync(settings, instructions, schema, userMessage, cancellationToken)
            : AskClaudeAsync(settings, instructions, schema, userMessage, cancellationToken);
    }

    // ---- Claude (offizielles Anthropic SDK) ----

    private async Task<string> AskClaudeAsync(TravelMapSettings settings, string instructions, Dictionary<string, JsonElement> schema, string userMessage, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.ClaudeApiKey))
            throw new InvalidOperationException("Kein Claude-API-Schlüssel eingetragen (ReiseMap → KI & Karte).");

        AnthropicClient client = new() { ApiKey = settings.ClaudeApiKey };
        string model = string.IsNullOrWhiteSpace(settings.ClaudeModel) ? "claude-opus-5-5" : settings.ClaudeModel.Trim();

        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 16000,
            System = instructions,
            Messages = [new() { Role = Role.User, Content = userMessage }],
            OutputConfig = new BetaOutputConfig { Format = new BetaJsonOutputFormat { Schema = schema } },
            // Lehnt das Modell ab (Sicherheitsfilter), beantwortet ein passendes anderes Modell die Anfrage im selben Aufruf
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default()
        };

        var response = await client.Beta.Messages.Create(parameters, cancellationToken);

        if (response.StopReason == "refusal")
            throw new InvalidOperationException("Claude hat die Anfrage abgelehnt" + (response.StopDetails is { } d ? $": {d.Explanation}" : "."));
        if (response.StopReason == "max_tokens")
            throw new InvalidOperationException("Die Antwort von Claude wurde abgeschnitten (max_tokens).");

        var answer = string.Concat(response.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        if (answer.Length == 0)
            throw new InvalidOperationException("Claude hat keinen Text geliefert.");
        return answer;
    }

    // ---- Ollama Cloud (HTTP-API) ----

    private async Task<string> AskOllamaAsync(TravelMapSettings settings, string instructions, Dictionary<string, JsonElement> schema, string userMessage, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.OllamaModel))
            throw new InvalidOperationException("Kein Ollama-Modell eingetragen (ReiseMap → KI & Karte).");

        var body = new
        {
            model = settings.OllamaModel.Trim(),
            stream = false,
            format = schema,
            options = new { temperature = 0 },
            messages = new[]
            {
                new { role = "system", content = instructions },
                new { role = "user", content = userMessage }
            }
        };

        using var request = CreateOllamaRequest(settings, HttpMethod.Post, "api/chat");
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await OllamaClient().SendAsync(request, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama antwortet mit {(int)response.StatusCode}: {json[..Math.Min(json.Length, 300)]}");

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content)
            ? content.GetString() ?? ""
            : throw new InvalidOperationException("Unerwartete Antwort von Ollama (kein message.content).");
    }

    /// <summary>Modelle, die mit dem Ollama-Schlüssel verfügbar sind (für die Auswahl in den Einstellungen).</summary>
    public async Task<List<string>> GetOllamaModelsAsync(TravelMapSettings settings, CancellationToken cancellationToken = default)
    {
        using var request = CreateOllamaRequest(settings, HttpMethod.Get, "api/tags");
        using var response = await OllamaClient().SendAsync(request, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama antwortet mit {(int)response.StatusCode}: {json[..Math.Min(json.Length, 300)]}");

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("models", out var models)
            ? models.EnumerateArray().Select(m => m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "").Where(n => n.Length > 0).OrderBy(n => n).ToList()
            : new();
    }

    private HttpClient OllamaClient()
    {
        var client = httpClientFactory.CreateClient("ollama");
        client.Timeout = TimeSpan.FromMinutes(5);
        return client;
    }

    private static HttpRequestMessage CreateOllamaRequest(TravelMapSettings settings, HttpMethod method, string path)
    {
        var baseUrl = string.IsNullOrWhiteSpace(settings.OllamaBaseUrl) ? "https://ollama.com" : settings.OllamaBaseUrl.Trim().TrimEnd('/');
        var request = new HttpRequestMessage(method, $"{baseUrl}/{path}");
        // Ollama Cloud braucht den Schlüssel; ein lokales Ollama kommt ohne aus
        if (!string.IsNullOrWhiteSpace(settings.OllamaApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.OllamaApiKey.Trim());
        return request;
    }

    // ---- Hilfen ----

    /// <summary>Lesbarer Text des Beitrags inkl. Bildunterschriften, ohne Skripte und ohne den Block alter WordPress-Kommentare.</summary>
    internal static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        foreach (var node in doc.DocumentNode.SelectNodes("//script|//style|//section[contains(@class,'wp-comments')]")?.ToList() ?? new())
            node.Remove();

        var sb = new StringBuilder();
        foreach (var node in doc.DocumentNode.Descendants().Where(n => n.NodeType == HtmlNodeType.Text))
        {
            var text = HtmlEntity.DeEntitize(node.InnerText).Trim();
            if (text.Length > 0) sb.AppendLine(text);
        }
        return Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n").Trim();
    }

    /// <summary>
    /// Liest die Orte aus der Antwort. Claude liefert dank Structured Output immer {"places":[…]}; Ollama-Modelle halten
    /// sich nicht immer an das Schema. Toleriert werden: ```json-Umrahmung, Text vor/nach dem JSON, eine reine Liste
    /// [ {…}, {…} ], mehrere Objekte ohne Liste {…}, {…}, ein einzelner Ort, ein anderer Listenname („orte“, „locations“ …),
    /// Zahlen als Text („34,7“) und deutsche bzw. kurze Feldnamen (lat/lon, breite/länge).
    /// </summary>
    internal static List<PlaceSuggestion> ParsePlaces(string answer)
    {
        var root = ReadFirstJsonValue(answer)
                   ?? throw new InvalidOperationException($"Die KI hat kein lesbares JSON geliefert. Antwortbeginn: {Snippet(answer)}");

        IEnumerable<JsonElement> items = root.ValueKind switch
        {
            JsonValueKind.Array => root.EnumerateArray(),
            JsonValueKind.Object when FindPlaceList(root) is { } list => list.EnumerateArray(),
            // Ein einzelner Ort – oder mehrere Objekte ohne umschließende Liste: als Liste nachlesen
            JsonValueKind.Object when LooksLikePlace(root) => ReadObjectSequence(answer) ?? new List<JsonElement> { root },
            _ => throw new InvalidOperationException($"Die Antwort der KI enthält keine Ortsliste. Antwortbeginn: {Snippet(answer)}")
        };

        return items
            .Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(ToSuggestion)
            .Where(p => p != null && p.Name.Length > 0 && p.Latitude is >= -90 and <= 90 && p.Longitude is >= -180 and <= 180)
            .Take(10)
            .ToList()!;
    }

    // Erster vollständiger JSON-Wert (Objekt oder Liste) in der Antwort; was danach kommt, wird ignoriert
    internal static JsonElement? ReadFirstJsonValue(string answer)
    {
        for (int i = 0; i < answer.Length; i++)
        {
            if (answer[i] is not ('{' or '[')) continue;
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(answer[i..]), new JsonReaderOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                using var doc = JsonDocument.ParseValue(ref reader);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Kein gültiges JSON ab hier (z. B. eine Klammer im Text) – beim nächsten Kandidaten weitersuchen
            }
        }
        return null;
    }

    // {…}, {…} ohne Liste: von der ersten { bis zur letzten } in [ ] einschließen
    private static List<JsonElement>? ReadObjectSequence(string answer)
    {
        int start = answer.IndexOf('{'), end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse("[" + answer[start..(end + 1)] + "]", new JsonDocumentOptions { AllowTrailingCommas = true });
            return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // "places" oder die erste Liste von Objekten im Objekt (auch eine Ebene tiefer)
    private static JsonElement? FindPlaceList(JsonElement obj)
    {
        foreach (var name in new[] { "places", "orte", "locations", "ort" })
            if (TryGetProperty(obj, out var list, name) && list.ValueKind == JsonValueKind.Array)
                return list;

        foreach (var property in obj.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array && property.Value.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object))
                return property.Value;
            if (property.Value.ValueKind == JsonValueKind.Object && FindPlaceList(property.Value) is { } nested)
                return nested;
        }
        return null;
    }

    private static bool LooksLikePlace(JsonElement obj) =>
        TryGetProperty(obj, out _, "name", "ort") && TryGetProperty(obj, out _, "latitude", "lat", "breite", "breitengrad");

    private static PlaceSuggestion? ToSuggestion(JsonElement e)
    {
        string name = GetText(e, "name", "ort", "place");
        double? lat = GetNumber(e, "latitude", "lat", "breite", "breitengrad");
        double? lon = GetNumber(e, "longitude", "lon", "lng", "länge", "laenge", "längengrad");
        if (name.Length == 0 || lat == null || lon == null) return null;

        string query = GetText(e, "query", "suchbegriff", "search");
        return new PlaceSuggestion(name, GetText(e, "country", "land"), query.Length > 0 ? query : name,
            lat.Value, lon.Value, Math.Clamp(GetNumber(e, "confidence", "sicherheit") ?? 0.5, 0, 1), GetText(e, "reason", "begründung", "grund"));
    }

    private static bool TryGetProperty(JsonElement obj, out JsonElement value, params string[] names)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (names.Any(n => string.Equals(property.Name, n, StringComparison.OrdinalIgnoreCase)))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    internal static string GetText(JsonElement obj, params string[] names) =>
        TryGetProperty(obj, out var v, names) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    private static double? GetNumber(JsonElement obj, params string[] names)
    {
        if (!TryGetProperty(obj, out var v, names)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString()!.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return parsed;
        return null;
    }

    private static string Snippet(string answer)
    {
        var flat = Regex.Replace(answer, @"\s+", " ").Trim();
        return flat.Length <= 200 ? flat : flat[..200] + " …";
    }
}
