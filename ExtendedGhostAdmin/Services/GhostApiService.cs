using System.Text;
using System.Text.Json;
using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

public class GhostApiService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<GhostApiService> _logger;

    public GhostApiService(HttpClient httpClient, ILogger<GhostApiService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// Lädt alle Einträge einer Ressource ("posts" oder "pages") – seitenweise, bis nichts mehr kommt.
    /// </summary>
    public async Task<List<GhostPost>> GetPostsAsync(GhostInstance instance, string filter = "", int limit = 50, string resource = "posts", int maxPages = int.MaxValue)
    {
        _logger.LogInformation("Hole {Resource} von {Url} (Filter: {Filter}, Limit: {Limit})", resource, instance.Url, filter, limit);
        var posts = new List<GhostPost>();

        for (var page = 1; ; page++)
        {
            var endpoint = $"{resource}/?limit={limit}&page={page}&filter={Uri.EscapeDataString(filter)}&formats=html,lexical" +
                           "&fields=id,title,slug,url,feature_image,og_image,twitter_image,codeinjection_head,codeinjection_foot,html,lexical,created_at,updated_at,published_at,status,visibility";

            var request = CreateRequest(HttpMethod.Get, instance, endpoint);
            var response = await _httpClient.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync();
                _logger.LogError("Ghost API Fehler beim Laden von {Resource}: {StatusCode} - {Error}", resource, response.StatusCode, errorContent);
                response.EnsureSuccessStatusCode();
            }

            var json = await response.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty(resource, out var postsElement) || postsElement.GetArrayLength() == 0)
                break;

            foreach (var post in postsElement.EnumerateArray())
            {
                posts.Add(new GhostPost
                {
                    Id = GetString(post, "id"),
                    Title = GetString(post, "title"),
                    Slug = GetString(post, "slug"),
                    Html = GetString(post, "html"),
                    Lexical = GetString(post, "lexical"),
                    OtherImageFields = string.Join("\n",
                        GetString(post, "og_image"),
                        GetString(post, "twitter_image"),
                        GetString(post, "codeinjection_head"),
                        GetString(post, "codeinjection_foot")),
                    FeatureImage = GetString(post, "feature_image"),
                    CreatedAt = GetDateTime(post, "created_at"),
                    UpdatedAt = GetDateTime(post, "updated_at"),
                    PublishedAt = GetDateTime(post, "published_at"),
                    Url = GetString(post, "url"),
                    Status = GetString(post, "status"),
                    Visibility = GetString(post, "visibility")
                });
            }

            var totalPages = 1;
            if (doc.RootElement.TryGetProperty("meta", out var meta) &&
                meta.TryGetProperty("pagination", out var pagination) &&
                pagination.TryGetProperty("pages", out var pagesElement))
                totalPages = pagesElement.GetInt32();

            if (page >= totalPages || page >= maxPages)
                break;
        }

        _logger.LogInformation("{Count} {Resource} von Ghost geladen", posts.Count, resource);
        return posts;
    }

    /// <summary>
    /// Bildquellen außerhalb von Posts/Seiten: Tags, Benutzer und Website-Einstellungen (Logo, Icon, Cover ...).
    /// Liefert je Quelle Typ, Bezeichnung und das rohe JSON, in dem nach Bild-URLs gesucht wird.
    /// </summary>
    public async Task<List<(string Type, string Label, string Json)>> GetOtherImageSourcesAsync(GhostInstance instance)
    {
        var sources = new List<(string Type, string Label, string Json)>();

        foreach (var (resource, type) in new[] { ("tags", "Tag"), ("users", "Benutzer") })
        {
            var doc = await GetJsonAsync(instance, $"{resource}/?limit=all");
            if (doc != null && doc.RootElement.TryGetProperty(resource, out var items))
            {
                foreach (var item in items.EnumerateArray())
                    sources.Add((type, GetString(item, "name"), item.GetRawText()));
            }
        }

        var settings = await GetJsonAsync(instance, "settings/");
        if (settings != null)
            sources.Add(("Website", "Website-Einstellungen", settings.RootElement.GetRawText()));

        return sources;
    }

    public async Task<List<GhostTag>> GetTagsAsync(GhostInstance instance)
    {
        _logger.LogInformation("Hole Tags von {Url}", instance.Url);
        var doc = await GetJsonAsync(instance, "tags/?limit=all&include=count.posts&order=name%20asc");
        var tags = new List<GhostTag>();

        if (doc != null && doc.RootElement.TryGetProperty("tags", out var items))
        {
            foreach (var item in items.EnumerateArray())
                tags.Add(ParseTag(item));
        }

        _logger.LogInformation("{Count} Tags von Ghost geladen", tags.Count);
        return tags;
    }

    public async Task<GhostTag?> UpdateTagAsync(GhostInstance instance, GhostTag tag)
    {
        _logger.LogInformation("Aktualisiere Tag {TagId} ({Name}) in Ghost", tag.Id, tag.Name);

        var request = CreateRequest(HttpMethod.Put, instance, $"tags/{tag.Id}/");
        var body = new
        {
            tags = new[]
            {
                new
                {
                    name = tag.Name,
                    description = NullIfEmpty(tag.Description),
                    feature_image = NullIfEmpty(tag.FeatureImage),
                    meta_title = NullIfEmpty(tag.MetaTitle),
                    meta_description = NullIfEmpty(tag.MetaDescription)
                }
            }
        };

        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await _httpClient.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Ghost API Fehler beim Aktualisieren von Tag {TagId}: {StatusCode} - {Error}", tag.Id, response.StatusCode, json);
            return null;
        }

        _logger.LogInformation("Tag {TagId} erfolgreich aktualisiert", tag.Id);
        var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("tags", out var tags) && tags.GetArrayLength() > 0
            ? ParseTag(tags[0])
            : tag;
    }

    /// <summary>Alle Beiträge mit ihren Themen in Reihenfolge (das erste ist das Hauptthema) – für den Themen-Plan.</summary>
    public async Task<List<GhostPostTags>> GetPostTagsAsync(GhostInstance instance)
    {
        var result = new List<GhostPostTags>();
        for (var page = 1; ; page++)
        {
            var doc = await GetJsonOrThrowAsync(instance, $"posts/?limit=100&page={page}&include=tags&fields=id,slug,title,updated_at,published_at");
            if (!doc.RootElement.TryGetProperty("posts", out var posts) || posts.GetArrayLength() == 0)
                break;

            foreach (var post in posts.EnumerateArray())
            {
                var item = new GhostPostTags(GetString(post, "id"), GetString(post, "slug"), GetString(post, "title"), GetString(post, "updated_at"), new List<GhostTag>(), GetString(post, "published_at"));
                if (post.TryGetProperty("tags", out var tags))
                    foreach (var tag in tags.EnumerateArray())
                        item.Tags.Add(ParseTag(tag));
                result.Add(item);
            }

            if (!doc.RootElement.TryGetProperty("meta", out var meta) || !meta.TryGetProperty("pagination", out var pagination) ||
                !pagination.TryGetProperty("pages", out var pages) || page >= pages.GetInt32())
                break;
        }
        _logger.LogInformation("{Count} Beiträge mit Themen von {Url} geladen", result.Count, instance.Url);
        return result;
    }

    /// <summary>Benennt ein Thema um. Nur der Name ändert sich – Slug und Adresse /tag/…/ bleiben gleich.</summary>
    public async Task RenameTagAsync(GhostInstance instance, string tagId, string newName)
    {
        _logger.LogInformation("Benenne Thema {TagId} um in {Name}", tagId, newName);
        var request = CreateRequest(HttpMethod.Put, instance, $"tags/{tagId}/");
        request.Content = new StringContent(JsonSerializer.Serialize(new { tags = new[] { new { name = newName } } }), Encoding.UTF8, "application/json");
        await SendOrThrowAsync(request, $"Thema „{newName}“ umbenennen");
    }

    /// <summary>
    /// Ersetzt die Themen eines Beitrags (Reihenfolge = Reihenfolge in Ghost, das erste ist das Hauptthema).
    /// Bestehende Themen per Id, neue per Name – Ghost legt sie dann an. updated_at schützt vor gleichzeitigen Änderungen.
    /// </summary>
    public async Task SetPostTagsAsync(GhostInstance instance, string postId, string updatedAt, IEnumerable<(string? Id, string Name)> tags)
    {
        var tagRefs = tags.Select(t => t.Id != null ? (object)new { id = t.Id } : new { name = t.Name }).ToList();
        var request = CreateRequest(HttpMethod.Put, instance, $"posts/{postId}/");
        request.Content = new StringContent(JsonSerializer.Serialize(new { posts = new[] { new { tags = tagRefs, updated_at = updatedAt } } }), Encoding.UTF8, "application/json");
        await SendOrThrowAsync(request, "Themen des Beitrags setzen");
    }

    /// <summary>Löscht ein Thema endgültig. Nur für Themen gedacht, die keinem Beitrag mehr zugeordnet sind.</summary>
    public async Task DeleteTagAsync(GhostInstance instance, string tagId)
    {
        _logger.LogInformation("Lösche Thema {TagId}", tagId);
        await SendOrThrowAsync(CreateRequest(HttpMethod.Delete, instance, $"tags/{tagId}/"), "Thema löschen");
    }

    // ----- Mitglieder -----

    /// <summary>Eine Seite Mitglieder, neueste zuerst. search durchsucht Name und E-Mail, status: free/paid/comped oder leer.</summary>
    public async Task<GhostMemberPage> GetMembersAsync(GhostInstance instance, string? search, string? status, int page = 1, int limit = 50)
    {
        var endpoint = $"members/?limit={limit}&page={page}&order=created_at%20desc&include=labels,tiers";
        if (!string.IsNullOrWhiteSpace(search)) endpoint += "&search=" + Uri.EscapeDataString(search.Trim());
        if (status is "free" or "paid" or "comped") endpoint += "&filter=" + Uri.EscapeDataString($"status:{status}");
        using var doc = await GetJsonOrThrowAsync(instance, endpoint);
        var members = doc.RootElement.GetProperty("members").EnumerateArray().Select(ParseMember).ToList();
        int pages = 1, total = members.Count;
        if (doc.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("pagination", out var pg))
        {
            pages = GetInt(pg, "pages") ?? 1;
            total = GetInt(pg, "total") ?? total;
        }
        return new GhostMemberPage(members, page, Math.Max(pages, 1), total);
    }

    /// <summary>Ein Mitglied mit aktuellen Tiers und Abos.</summary>
    public async Task<GhostMember> GetMemberAsync(GhostInstance instance, string memberId)
    {
        using var doc = await GetJsonOrThrowAsync(instance, $"members/{memberId}/?include=labels,tiers");
        return ParseMember(doc.RootElement.GetProperty("members")[0]);
    }

    /// <summary>
    /// Legt ein Mitglied an. Tiers werden gratis vergeben (complimentary). sendEmail schickt Ghosts Anmelde-E-Mail mit Link.
    /// </summary>
    public async Task<GhostMember> CreateMemberAsync(GhostInstance instance, string email, string? name, string? note, IEnumerable<string> labels, IEnumerable<string> tierIds, bool sendEmail)
    {
        _logger.LogInformation("Lege Mitglied an ({Instance}), Anmelde-E-Mail: {Send}", instance.Name, sendEmail);
        var endpoint = sendEmail ? "members/?send_email=true&email_type=signup" : "members/";
        var body = new { members = new[] { new { email = email.Trim(), name = NullIfEmpty(name), note = NullIfEmpty(note), labels = labels.Select(l => new { name = l }).ToList() } } };
        using var created = await SendRawAsync(instance, HttpMethod.Post, endpoint, body);
        var member = ParseMember(created.RootElement.GetProperty("members")[0]);
        var tiers = tierIds.ToList();
        return tiers.Count == 0 ? member : await UpdateMemberAsync(instance, member.Id, null, null, null, tiers);
    }

    /// <summary>
    /// Ändert ein Mitglied. Nur gesetzte Felder werden geschickt. tierIds ist die vollständige neue Liste: neue Tiers vergibt
    /// Ghost gratis, fehlende nimmt es weg (Stripe-Abos lehnt Ghost dabei ab).
    /// </summary>
    public async Task<GhostMember> UpdateMemberAsync(GhostInstance instance, string memberId, string? name, string? note, IEnumerable<string>? labels, IEnumerable<string>? tierIds)
    {
        var fields = new Dictionary<string, object?>();
        if (name != null) fields["name"] = name.Trim();
        if (note != null) fields["note"] = note.Trim();
        if (labels != null) fields["labels"] = labels.Select(l => new { name = l }).ToList();
        if (tierIds != null) fields["tiers"] = tierIds.Distinct().Select(id => new { id }).ToList();
        _logger.LogInformation("Ändere Mitglied {MemberId} ({Instance}): {Fields}", memberId, instance.Name, string.Join(", ", fields.Keys));
        using var doc = await SendRawAsync(instance, HttpMethod.Put, $"members/{memberId}/", new { members = new[] { fields } });
        return ParseMember(doc.RootElement.GetProperty("members")[0]);
    }

    /// <summary>
    /// Anmeldelink für ein Mitglied (wie „Impersonate“ im Ghost-Admin). Wer den Link öffnet, ist als dieses Mitglied angemeldet.
    /// </summary>
    public async Task<string> GetMemberSignInUrlAsync(GhostInstance instance, string memberId)
    {
        _logger.LogInformation("Erzeuge Anmeldelink für Mitglied {MemberId} ({Instance})", memberId, instance.Name);
        using var doc = await GetJsonOrThrowAsync(instance, $"members/{memberId}/signin_urls/");
        return GetString(doc.RootElement.GetProperty("member_signin_urls")[0], "url");
    }

    private static GhostMember ParseMember(JsonElement item)
    {
        var member = new GhostMember
        {
            Id = GetString(item, "id"),
            Email = GetString(item, "email"),
            Name = GetString(item, "name"),
            Note = GetString(item, "note"),
            Status = GetString(item, "status") is { Length: > 0 } s ? s : "free",
            CreatedAt = GetDateTime(item, "created_at")
        };
        if (item.TryGetProperty("tiers", out var tiers) && tiers.ValueKind == JsonValueKind.Array)
            member.Tiers = tiers.EnumerateArray().Select(t => new GhostMemberTier(GetString(t, "id"), GetString(t, "name"))).ToList();
        if (item.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array)
            member.Labels = labels.EnumerateArray().Select(l => GetString(l, "name")).Where(n => n.Length > 0).ToList();
        if (item.TryGetProperty("subscriptions", out var subs) && subs.ValueKind == JsonValueKind.Array)
            foreach (var sub in subs.EnumerateArray())
            {
                var paid = GetString(sub, "id").StartsWith("sub_") && GetString(sub, "status") is "active" or "trialing" or "past_due" or "unpaid";
                if (paid && sub.TryGetProperty("tier", out var tier) && tier.ValueKind == JsonValueKind.Object)
                    member.PaidTierIds.Add(GetString(tier, "id"));
            }
        return member;
    }

    private async Task<JsonDocument> GetJsonOrThrowAsync(GhostInstance instance, string endpoint)
    {
        var response = await _httpClient.SendAsync(CreateRequest(HttpMethod.Get, instance, endpoint));
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Ghost API Fehler bei {Endpoint}: {StatusCode} - {Error}", endpoint, response.StatusCode, json);
            throw new InvalidOperationException($"Ghost hat nicht geantwortet ({(int)response.StatusCode}): {GhostErrorMessage(json)}");
        }
        return JsonDocument.Parse(json);
    }

    private async Task SendOrThrowAsync(HttpRequestMessage request, string action)
    {
        var response = await _httpClient.SendAsync(request);
        if (response.IsSuccessStatusCode) return;
        var json = await response.Content.ReadAsStringAsync();
        _logger.LogError("Ghost API Fehler: {Action}: {StatusCode} - {Error}", action, response.StatusCode, json);
        throw new InvalidOperationException($"{action}: Ghost meldet {(int)response.StatusCode} – {GhostErrorMessage(json)}");
    }

    private static GhostTag ParseTag(JsonElement item)
    {
        var tag = new GhostTag
        {
            Id = GetString(item, "id"),
            Name = GetString(item, "name"),
            Slug = GetString(item, "slug"),
            Description = GetString(item, "description"),
            FeatureImage = GetString(item, "feature_image"),
            MetaTitle = GetString(item, "meta_title"),
            MetaDescription = GetString(item, "meta_description"),
            Visibility = GetString(item, "visibility"),
            Url = GetString(item, "url")
        };

        if (item.TryGetProperty("count", out var count) && count.TryGetProperty("posts", out var posts) && posts.ValueKind == JsonValueKind.Number)
            tag.PostCount = posts.GetInt32();

        return tag;
    }

    /// <summary>Alle Tiers (aktive und archivierte) mit Preisen und Vorteilen.</summary>
    public async Task<List<GhostTier>> GetTiersAsync(GhostInstance instance)
    {
        _logger.LogInformation("Hole Tiers von {Url}", instance.Url);
        var request = CreateRequest(HttpMethod.Get, instance, "tiers/?limit=all&include=monthly_price,yearly_price,benefits");
        var response = await _httpClient.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Ghost API Fehler beim Laden der Tiers: {StatusCode} - {Error}", response.StatusCode, json);
            throw new InvalidOperationException($"Ghost hat die Tiers nicht geliefert ({(int)response.StatusCode}): {GhostErrorMessage(json)}");
        }

        var tiers = new List<GhostTier>();
        if (JsonDocument.Parse(json).RootElement.TryGetProperty("tiers", out var items))
        {
            foreach (var item in items.EnumerateArray())
                tiers.Add(ParseTier(item));
        }

        _logger.LogInformation("{Count} Tiers von Ghost geladen", tiers.Count);
        return tiers;
    }

    /// <summary>
    /// Legt ein Tier an (ohne Id) oder ändert ein bestehendes. Ghost kennt kein Löschen — archiviert wird
    /// mit Active = false. Preise werden nur bei bezahlten Tiers gesendet. Wirft mit Ghosts Fehlermeldung.
    /// </summary>
    public async Task<GhostTier> SaveTierAsync(GhostInstance instance, GhostTier tier)
    {
        var isNew = string.IsNullOrEmpty(tier.Id);
        _logger.LogInformation("{Action} Tier {Name} in Ghost", isNew ? "Lege an:" : "Aktualisiere", tier.Name);

        var fields = new Dictionary<string, object?>
        {
            ["name"] = tier.Name,
            ["description"] = NullIfEmpty(tier.Description),
            ["welcome_page_url"] = NullIfEmpty(tier.WelcomePageUrl),
            ["visibility"] = tier.Visibility,
            ["benefits"] = tier.Benefits,
            ["active"] = tier.Active
        };
        if (!tier.IsFree)
        {
            fields["type"] = "paid";
            fields["currency"] = tier.Currency;
            fields["monthly_price"] = tier.MonthlyPrice;
            fields["yearly_price"] = tier.YearlyPrice;
        }

        var request = isNew
            ? CreateRequest(HttpMethod.Post, instance, "tiers/")
            : CreateRequest(HttpMethod.Put, instance, $"tiers/{tier.Id}/");
        request.Content = new StringContent(JsonSerializer.Serialize(new { tiers = new[] { fields } }), Encoding.UTF8, "application/json");

        var response = await _httpClient.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Ghost API Fehler beim Speichern von Tier {Name}: {StatusCode} - {Error}", tier.Name, response.StatusCode, json);
            throw new InvalidOperationException($"Ghost hat das Tier nicht gespeichert ({(int)response.StatusCode}): {GhostErrorMessage(json)}");
        }

        var saved = ParseTier(JsonDocument.Parse(json).RootElement.GetProperty("tiers")[0]);
        _logger.LogInformation("Tier {Name} gespeichert", saved.Name);
        return saved;
    }

    private static GhostTier ParseTier(JsonElement item)
    {
        var tier = new GhostTier
        {
            Id = GetString(item, "id"),
            Name = GetString(item, "name"),
            Slug = GetString(item, "slug"),
            Description = GetString(item, "description"),
            Active = !item.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.False,
            Type = GetString(item, "type"),
            Visibility = GetString(item, "visibility"),
            WelcomePageUrl = GetString(item, "welcome_page_url"),
            Currency = GetString(item, "currency") is { Length: > 0 } currency ? currency.ToUpperInvariant() : null,
            MonthlyPrice = GetInt(item, "monthly_price"),
            YearlyPrice = GetInt(item, "yearly_price")
        };

        if (item.TryGetProperty("benefits", out var benefits) && benefits.ValueKind == JsonValueKind.Array)
        {
            // Je nach Ghost-Version Strings oder Objekte mit "name"
            foreach (var benefit in benefits.EnumerateArray())
            {
                var text = benefit.ValueKind == JsonValueKind.String ? benefit.GetString() : GetString(benefit, "name");
                if (!string.IsNullOrWhiteSpace(text)) tier.Benefits.Add(text);
            }
        }

        return tier;
    }

    private static int? GetInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.Number ? prop.GetInt32() : null;

    // Ghost meldet Fehler als {"errors":[{"message":"...","context":"..."}]}
    private static string GhostErrorMessage(string json)
    {
        try
        {
            var error = JsonDocument.Parse(json).RootElement.GetProperty("errors")[0];
            var message = GetString(error, "message");
            var context = error.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
            return context.Length > 0 ? $"{message} ({context})" : message;
        }
        catch
        {
            return json[..Math.Min(json.Length, 300)];
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<JsonDocument?> GetJsonAsync(GhostInstance instance, string endpoint)
    {
        var request = CreateRequest(HttpMethod.Get, instance, endpoint);
        var response = await _httpClient.SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Ghost API: {Endpoint} nicht lesbar ({StatusCode}) – Bilder daraus werden nicht als verwendet erkannt", endpoint, response.StatusCode);
            return null;
        }

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    public async Task<GhostPost?> GetPostAsync(GhostInstance instance, string postId)
    {
        _logger.LogInformation("Lade Post {PostId} von {Url}", postId, instance.Url);

        var request = CreateRequest(HttpMethod.Get, instance, $"posts/{postId}/?fields=id,title,slug,url,feature_image,html,created_at,updated_at,published_at,status,visibility&formats=html");
        var response = await _httpClient.SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogError("Ghost API Fehler beim Laden von Post {PostId}: {StatusCode} - {Error}", postId, response.StatusCode, errorContent);
            return null;
        }

        var json = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(json);

        if (doc.RootElement.TryGetProperty("posts", out var posts) && posts.GetArrayLength() > 0)
        {
            var post = posts[0];
            return new GhostPost
            {
                Id = GetString(post, "id"),
                Title = GetString(post, "title"),
                Slug = GetString(post, "slug"),
                Html = GetString(post, "html"),
                FeatureImage = GetString(post, "feature_image"),
                CreatedAt = GetDateTime(post, "created_at"),
                UpdatedAt = GetDateTime(post, "updated_at"),
                PublishedAt = GetDateTime(post, "published_at"),
                Url = GetString(post, "url"),
                Status = GetString(post, "status"),
                Visibility = GetString(post, "visibility")
            };
        }

        return null;
    }

    public async Task<bool> UpdatePostAsync(GhostInstance instance, GhostPost post)
    {
        _logger.LogInformation("Aktualisiere Post {PostId} ({Title}) in Ghost", post.Id, post.Title);

        var request = CreateRequest(HttpMethod.Put, instance, $"posts/{post.Id}/?source=html");
        var body = new
        {
            posts = new[]
            {
                new
                {
                    id = post.Id,
                    title = post.Title,
                    html = post.Html,
                    status = post.Status,
                    feature_image = post.FeatureImage,
                    updated_at = post.UpdatedAt?.ToString("o")
                }
            }
        };

        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await _httpClient.SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogError("Ghost API Fehler beim Aktualisieren von Post {PostId}: {StatusCode} - {Error}", post.Id, response.StatusCode, errorContent);
            return false;
        }

        _logger.LogInformation("Post {PostId} erfolgreich aktualisiert", post.Id);
        return true;
    }

    public async Task<List<GhostUser>> GetUsersAsync(GhostInstance instance)
    {
        _logger.LogInformation("Hole Benutzer von {Url}", instance.Url);

        var request = CreateRequest(HttpMethod.Get, instance, "users/?limit=100&fields=id,name,slug,email,profile_image");
        var response = await _httpClient.SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogError("Ghost API Fehler beim Laden der Benutzer: {StatusCode} - {Error}", response.StatusCode, errorContent);
            return new List<GhostUser>();
        }

        var json = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(json);
        var users = new List<GhostUser>();

        if (doc.RootElement.TryGetProperty("users", out var usersElement))
        {
            foreach (var user in usersElement.EnumerateArray())
            {
                users.Add(new GhostUser
                {
                    Id = GetString(user, "id"),
                    Name = GetString(user, "name"),
                    Slug = GetString(user, "slug"),
                    Email = GetString(user, "email"),
                    ProfileImage = GetString(user, "profile_image")
                });
            }
        }

        _logger.LogInformation("{Count} Benutzer von Ghost geladen", users.Count);
        return users;
    }

    public async Task<string?> UploadImageAsync(GhostInstance instance, Stream fileStream, string fileName, string? reference = null)
    {
        _logger.LogInformation("Lade Bild {FileName} zu Ghost hoch", fileName);

        var token = JwtTokenService.GenerateToken(instance.AdminApiKey);
        var request = new HttpRequestMessage(HttpMethod.Post, $"{instance.Url.TrimEnd('/')}/ghost/api/admin/images/upload/");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Ghost", token);
        request.Headers.Add("Accept-Version", "v5.0");

        var content = new MultipartFormDataContent();
        var streamContent = new StreamContent(fileStream);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var mimeType = ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream"
        };
        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mimeType);
        content.Add(streamContent, "file", fileName);

        if (!string.IsNullOrEmpty(reference))
            content.Add(new StringContent(reference), "ref");

        request.Content = content;
        var response = await _httpClient.SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogError("Ghost API Fehler beim Hochladen von {FileName}: {StatusCode} - {Error}", fileName, response.StatusCode, errorContent);
            return null;
        }

        var json = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("images", out var images) && images.GetArrayLength() > 0)
        {
            var url = GetString(images[0], "url");
            _logger.LogInformation("Bild {FileName} hochgeladen: {Url}", fileName, url);
            return url;
        }

        _logger.LogWarning("Keine URL im Upload-Response für {FileName} gefunden", fileName);
        return null;
    }

    /// <summary>Eine Ghost-Seite (page) per Slug – oder null, wenn es sie noch nicht gibt.</summary>
    public async Task<GhostPageInfo?> FindPageBySlugAsync(GhostInstance instance, string slug)
    {
        var doc = await GetJsonAsync(instance, $"pages/?filter={Uri.EscapeDataString($"slug:{slug}")}&fields=id,slug,url,status,updated_at&limit=1");
        if (doc == null || !doc.RootElement.TryGetProperty("pages", out var pages) || pages.GetArrayLength() == 0)
            return null;
        return ParsePageInfo(pages[0]);
    }

    /// <summary>
    /// Legt eine Ghost-Seite mit HTML-Inhalt an (existing null) oder aktualisiert sie. Neue Seiten entstehen als Entwurf,
    /// bestehende behalten ihren Status. Ghost wandelt das HTML in Lexical um (HTML-Karten bleiben erhalten).
    /// </summary>
    public async Task<GhostPageInfo> SavePageAsync(GhostInstance instance, GhostPageInfo? existing, string title, string slug, string html)
    {
        object page = existing == null
            ? new { title, slug, html, status = "draft" }
            : new { title, html, updated_at = existing.UpdatedAt };

        var request = existing == null
            ? CreateRequest(HttpMethod.Post, instance, "pages/?source=html")
            : CreateRequest(HttpMethod.Put, instance, $"pages/{existing.Id}/?source=html");
        request.Content = new StringContent(JsonSerializer.Serialize(new { pages = new[] { page } }), Encoding.UTF8, "application/json");

        var response = await _httpClient.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Ghost API Fehler beim Speichern der Seite {Slug}: {StatusCode} - {Error}", slug, response.StatusCode, json);
            throw new InvalidOperationException($"Ghost hat die Seite nicht gespeichert ({(int)response.StatusCode}): {json[..Math.Min(json.Length, 300)]}");
        }

        var saved = ParsePageInfo(JsonDocument.Parse(json).RootElement.GetProperty("pages")[0]);
        _logger.LogInformation("Ghost-Seite {Slug} {Action} ({Status})", slug, existing == null ? "angelegt" : "aktualisiert", saved.Status);
        return saved;
    }

    /// <summary>Die in Ghost eingestellte Website-Adresse (kann von der konfigurierten Admin-Adresse abweichen); null, wenn nicht lesbar.</summary>
    public async Task<string?> GetSiteUrlAsync(GhostInstance instance)
    {
        try
        {
            var doc = await GetJsonAsync(instance, "site/");
            return doc != null && doc.RootElement.TryGetProperty("site", out var site) ? NullIfEmpty(GetString(site, "url")) : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Website-Adresse von {Url} nicht lesbar", instance.Url);
            return null;
        }
    }

    // ----- Rohzugriff für die Übertragung zwischen Instanzen (PostTransferService) -----

    /// <summary>GET auf die Admin-API; wirft mit Ghosts Fehlermeldung.</summary>
    public async Task<JsonDocument> GetRawAsync(GhostInstance instance, string endpoint)
    {
        var response = await _httpClient.SendAsync(CreateRequest(HttpMethod.Get, instance, endpoint));
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ghost ({instance.Name}) {endpoint}: {(int)response.StatusCode} – {GhostErrorMessage(json)}");
        return JsonDocument.Parse(json);
    }

    /// <summary>POST oder PUT mit JSON-Körper; liefert die Antwort, wirft mit Ghosts Fehlermeldung.</summary>
    public async Task<JsonDocument> SendRawAsync(GhostInstance instance, HttpMethod method, string endpoint, object body)
    {
        var request = CreateRequest(method, instance, endpoint);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await _httpClient.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Ghost API Fehler {Method} {Endpoint} ({Instance}): {StatusCode} - {Error}", method, endpoint, instance.Name, response.StatusCode, json);
            throw new InvalidOperationException($"Ghost ({instance.Name}) hat abgelehnt ({(int)response.StatusCode}): {GhostErrorMessage(json)}");
        }
        return JsonDocument.Parse(json);
    }

    /// <summary>Löscht einen Beitrag bzw. eine Seite endgültig (Ghost antwortet mit 204).</summary>
    public async Task DeleteRawAsync(GhostInstance instance, string resource, string id)
    {
        var response = await _httpClient.SendAsync(CreateRequest(HttpMethod.Delete, instance, $"{resource}/{id}/"));
        if (!response.IsSuccessStatusCode)
        {
            var json = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Ghost ({instance.Name}) hat das Löschen abgelehnt ({(int)response.StatusCode}): {GhostErrorMessage(json)}");
        }
        _logger.LogInformation("{Resource}/{Id} in {Instance} gelöscht", resource, id, instance.Name);
    }

    /// <summary>
    /// Lädt eine Datei hoch: kind "images" → images/upload, "media" → media/upload (Video/Audio), "files" → files/upload.
    /// Liefert die neue URL; wirft bei Fehlern.
    /// </summary>
    public async Task<string> UploadAssetAsync(GhostInstance instance, string kind, byte[] data, string fileName, string? contentType, string? reference = null)
    {
        var request = CreateRequest(HttpMethod.Post, instance, $"{kind}/upload/");
        var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(data);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
            string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType);
        content.Add(fileContent, "file", fileName);
        if (!string.IsNullOrEmpty(reference))
            content.Add(new StringContent(reference), "ref");
        request.Content = content;

        var response = await _httpClient.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Hochladen von {fileName} nach {instance.Name} fehlgeschlagen ({(int)response.StatusCode}): {GhostErrorMessage(json)}");

        var root = JsonDocument.Parse(json).RootElement;
        if (root.TryGetProperty(kind, out var items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0)
        {
            var url = GetString(items[0], "url");
            if (url.Length > 0) return url;
        }
        throw new InvalidOperationException($"Ghost hat für {fileName} keine URL geliefert");
    }

    /// <summary>Lädt eine öffentliche Datei (z. B. ein Bild der Quell-Instanz) herunter.</summary>
    public async Task<(byte[] Data, string? ContentType)> DownloadAsync(string url)
    {
        using var response = await _httpClient.GetAsync(url);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{url} nicht abrufbar ({(int)response.StatusCode})");
        return (await response.Content.ReadAsByteArrayAsync(), response.Content.Headers.ContentType?.MediaType);
    }

    private static GhostPageInfo ParsePageInfo(JsonElement page) => new(
        GetString(page, "id"), GetString(page, "slug"), GetString(page, "url"), GetString(page, "status"), GetString(page, "updated_at"));

    private HttpRequestMessage CreateRequest(HttpMethod method, GhostInstance instance, string endpoint)
    {
        var token = JwtTokenService.GenerateToken(instance.AdminApiKey);
        var request = new HttpRequestMessage(method, $"{instance.Url.TrimEnd('/')}/ghost/api/admin/{endpoint}");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Ghost", token);
        request.Headers.Add("Accept-Version", "v5.0");
        return request;
    }

    private static string GetString(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out var prop) && prop.ValueKind != JsonValueKind.Null)
            return prop.GetString() ?? "";
        return "";
    }

    private static DateTime? GetDateTime(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out var prop) && prop.ValueKind != JsonValueKind.Null)
            if (DateTime.TryParse(prop.GetString(), out var dt))
                return dt;
        return null;
    }
}
