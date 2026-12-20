using System.Text.Json;
using System.Text.RegularExpressions;
using ExtendedGhostAdmin.Data;
using ExtendedGhostAdmin.Models;
using Microsoft.EntityFrameworkCore;

namespace ExtendedGhostAdmin.Services;

/// <summary>Was tun, wenn es den Slug in der Ziel-Instanz schon gibt?</summary>
public enum TransferConflict
{
    /// <summary>Beitrag nicht übertragen.</summary>
    Skip,
    /// <summary>Den vorhandenen Beitrag im Ziel mit dem Inhalt der Quelle überschreiben.</summary>
    Overwrite,
    /// <summary>Zusätzlich anlegen – Ghost hängt -2, -3 … an den Slug.</summary>
    NewSlug
}

public class TransferOptions
{
    /// <summary>"posts" oder "pages".</summary>
    public string Resource { get; set; } = "posts";
    /// <summary>Nach erfolgreichem Anlegen im Ziel das Original in der Quelle löschen.</summary>
    public bool Move { get; set; }
    public TransferConflict Conflict { get; set; } = TransferConflict.Skip;
    /// <summary>Im Ziel als Entwurf anlegen statt den Status der Quelle zu übernehmen.</summary>
    public bool AsDraft { get; set; }
}

/// <summary>Eintrag der Quell-Liste.</summary>
public record TransferCandidate(string Id, string Title, string Slug, string Status, DateTime? PublishedAt, string? Url, string? FeatureImage)
{
    /// <summary>Gibt es den Slug im Ziel schon?</summary>
    public bool ExistsInTarget { get; set; }
}

public enum TransferOutcome { Copied, Moved, Overwritten, Skipped, Failed }

public class TransferResult
{
    public string Title { get; set; } = "";
    public TransferOutcome Outcome { get; set; }
    public string Message { get; set; } = "";
    public string? TargetUrl { get; set; }
    public string? TargetSlug { get; set; }
    public int AssetsCopied { get; set; }
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Überträgt Beiträge und Seiten zwischen zwei Ghost-Instanzen über die Admin-API: Inhalt (Lexical), Metadaten,
/// Tags (werden im Ziel angelegt), Autoren (per E-Mail zugeordnet), Bilder, Videos und Dateien (heruntergeladen,
/// im Ziel hochgeladen, Adressen umgeschrieben) und die Orte der ReiseMap. Beim Verschieben wird das Original
/// erst gelöscht, wenn der Beitrag im Ziel angelegt ist. Es wird kein Newsletter verschickt.
/// </summary>
public class PostTransferService(GhostApiService ghostApi, AppDbContext db, ILogger<PostTransferService> logger)
{
    // Felder, die 1:1 übernommen werden (nur, wenn die Quelle sie liefert)
    private static readonly string[] CopyFields =
    [
        "title", "slug", "visibility", "featured", "feature_image", "feature_image_alt", "feature_image_caption",
        "custom_excerpt", "published_at", "meta_title", "meta_description", "og_image", "og_title", "og_description",
        "twitter_image", "twitter_title", "twitter_description", "canonical_url", "codeinjection_head",
        "codeinjection_foot", "custom_template", "show_title_and_feature_image"
    ];

    // Felder mit möglichen Datei-Adressen der Quelle
    private static readonly string[] AssetFields =
        ["feature_image", "og_image", "twitter_image", "codeinjection_head", "codeinjection_foot"];

    private static readonly Regex SizePrefix = new(@"^size/[^/]+/(?:format/[^/]+/)?", RegexOptions.Compiled);

    /// <summary>Beiträge bzw. Seiten der Quelle, markiert, ob der Slug im Ziel schon vorkommt.</summary>
    public async Task<List<TransferCandidate>> LoadCandidatesAsync(GhostInstance source, GhostInstance? target, string resource)
    {
        var list = new List<TransferCandidate>();
        await foreach (var item in BrowseAsync(source, resource, "id,title,slug,status,published_at,url,feature_image"))
        {
            list.Add(new TransferCandidate(Str(item, "id"), Str(item, "title"), Str(item, "slug"), Str(item, "status"),
                DateTime.TryParse(Str(item, "published_at"), out var published) ? published : null,
                Str(item, "url"), Str(item, "feature_image")));
        }

        if (target != null)
        {
            var targetSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var item in BrowseAsync(target, resource, "slug"))
                targetSlugs.Add(Str(item, "slug"));
            foreach (var candidate in list)
                candidate.ExistsInTarget = targetSlugs.Contains(candidate.Slug);
        }
        return list;
    }

    /// <summary>
    /// Überträgt die gewählten Einträge nacheinander. Ein Fehler bei einem Eintrag bricht die anderen nicht ab;
    /// beim Verschieben bleibt das Original dann erhalten.
    /// </summary>
    public async Task<List<TransferResult>> TransferAsync(GhostInstance source, GhostInstance target, IReadOnlyList<string> ids,
        TransferOptions options, Action<string> log, CancellationToken cancel = default)
    {
        if (source.Id == target.Id)
            throw new InvalidOperationException("Quelle und Ziel sind dieselbe Instanz.");

        var run = new TransferRun(source, target, options);
        run.TargetUsers = await ghostApi.GetUsersAsync(target);
        run.TargetTags = await ghostApi.GetTagsAsync(target);
        try { run.TargetTiers = await ghostApi.GetTiersAsync(target); }
        catch (Exception ex) { logger.LogWarning(ex, "Tiers von {Target} nicht lesbar", target.Name); }

        var results = new List<TransferResult>();
        foreach (var id in ids)
        {
            cancel.ThrowIfCancellationRequested();
            var result = new TransferResult();
            try
            {
                await TransferOneAsync(run, id, result, log);
            }
            catch (Exception ex)
            {
                result.Outcome = TransferOutcome.Failed;
                result.Message = ex.Message;
                logger.LogError(ex, "Übertragung von {Id} ({Title}) fehlgeschlagen", id, result.Title);
                log($"✗ {result.Title}: {ex.Message}");
            }
            results.Add(result);
        }
        return results;
    }

    private async Task TransferOneAsync(TransferRun run, string id, TransferResult result, Action<string> log)
    {
        var resource = run.Options.Resource;
        var singular = resource == "pages" ? "page" : "post";

        // 1. Vollständig aus der Quelle lesen
        using var sourceDoc = await ghostApi.GetRawAsync(run.Source, $"{resource}/{id}/?formats=lexical,html&include=tags,authors,tiers");
        var post = sourceDoc.RootElement.GetProperty(resource)[0];
        var slug = Str(post, "slug");
        result.Title = Str(post, "title");
        log($"→ {result.Title} ({slug})");

        // 2. Gibt es den Slug im Ziel schon? (vor dem Hochladen der Dateien prüfen)
        string? existingId = null, existingUpdatedAt = null;
        using (var existing = await ghostApi.GetRawAsync(run.Target, $"{resource}/?filter={Uri.EscapeDataString($"slug:{slug}")}&fields=id,updated_at&limit=1"))
        {
            var found = existing.RootElement.GetProperty(resource);
            if (found.GetArrayLength() > 0)
            {
                if (run.Options.Conflict == TransferConflict.Skip)
                {
                    result.Outcome = TransferOutcome.Skipped;
                    result.Message = $"„{slug}“ gibt es in {run.Target.Name} schon – übersprungen.";
                    log($"  übersprungen: Slug existiert im Ziel");
                    return;
                }
                if (run.Options.Conflict == TransferConflict.Overwrite)
                {
                    existingId = Str(found[0], "id");
                    existingUpdatedAt = Str(found[0], "updated_at");
                }
            }
        }

        // 3. Felder übernehmen
        var body = new Dictionary<string, object?>();
        foreach (var field in CopyFields)
        {
            if (post.TryGetProperty(field, out var value))
                body[field] = value.Clone();
        }

        var status = Str(post, "status");
        body["status"] = run.Options.AsDraft ? "draft" : status switch
        {
            "sent" => "published", // nur per E-Mail verschickt – im Ziel als normaler Beitrag
            _ => status
        };
        if (status == "sent" && !run.Options.AsDraft)
            result.Warnings.Add("War in der Quelle nur per E-Mail verschickt – im Ziel als veröffentlichter Beitrag angelegt.");

        // Inhalt: Lexical bevorzugen; ältere Beiträge (Mobiledoc) nur als HTML verfügbar
        var lexical = Str(post, "lexical");
        var useHtml = lexical.Length == 0;
        string content = useHtml ? Str(post, "html") : lexical;
        if (useHtml)
            result.Warnings.Add("Kein Lexical-Inhalt (älterer Beitrag) – als HTML übertragen, Ghost wandelt es um.");

        // 4. Dateien kopieren und Adressen umschreiben
        content = await RewriteAssetsAsync(run, content, result, log);
        foreach (var field in AssetFields)
        {
            if (body.TryGetValue(field, out var value) && value is JsonElement { ValueKind: JsonValueKind.String } element)
                body[field] = await RewriteAssetsAsync(run, element.GetString() ?? "", result, log);
        }
        body[useHtml ? "html" : "lexical"] = content;

        // 5. Tags, Autoren, Tiers zuordnen
        body["tags"] = await MapTagsAsync(run, post, result, log);
        var authors = MapAuthors(run, post, result);
        if (authors.Count > 0) body["authors"] = authors;
        MapTiers(run, post, body, result);

        // 6. Im Ziel anlegen oder überschreiben
        var query = useHtml ? "?source=html" : "";
        JsonDocument saved;
        if (existingId != null)
        {
            body["updated_at"] = existingUpdatedAt;
            saved = await ghostApi.SendRawAsync(run.Target, HttpMethod.Put, $"{resource}/{existingId}/{query}", new Dictionary<string, object> { [resource] = new[] { body } });
        }
        else
        {
            saved = await ghostApi.SendRawAsync(run.Target, HttpMethod.Post, $"{resource}/{query}", new Dictionary<string, object> { [resource] = new[] { body } });
        }

        string newId, newSlug, newUrl;
        using (saved)
        {
            var created = saved.RootElement.GetProperty(resource)[0];
            newId = Str(created, "id");
            newSlug = Str(created, "slug");
            newUrl = Str(created, "url");
        }
        result.TargetSlug = newSlug;
        result.TargetUrl = newUrl;
        result.Outcome = existingId != null ? TransferOutcome.Overwritten : TransferOutcome.Copied;
        if (newSlug != slug)
            result.Warnings.Add($"Im Ziel unter dem Slug „{newSlug}“ angelegt.");
        log($"  {(existingId != null ? "überschrieben" : "angelegt")} in {run.Target.Name}: {newSlug} ({result.AssetsCopied} Dateien)");

        // 7. Orte der ReiseMap mitnehmen
        var locations = await db.PostLocations.Where(l => l.GhostInstanceId == run.Source.Id && l.PostId == id).ToListAsync();

        // 8. Verschieben: Original erst jetzt löschen
        if (run.Options.Move)
        {
            try
            {
                await ghostApi.DeleteRawAsync(run.Source, resource, id);
                result.Outcome = TransferOutcome.Moved;
                foreach (var location in locations)
                    Retarget(location, run.Target.Id, newId, newSlug, newUrl);
                if (status is "published" or "sent")
                    result.Warnings.Add($"Die alte Adresse {Str(post, "url")} führt jetzt ins Leere – ggf. eine Weiterleitung in {run.Source.Name} einrichten.");
                log($"  in {run.Source.Name} gelöscht");
            }
            catch (Exception ex)
            {
                // Kopie ist angelegt – das Original bleibt, damit nichts verloren geht
                result.Warnings.Add($"Im Ziel angelegt, aber das Original konnte nicht gelöscht werden: {ex.Message}");
                log($"  ! Original nicht gelöscht: {ex.Message}");
                CopyLocations(locations, run.Target.Id, newId, newSlug, newUrl);
            }
        }
        else
        {
            CopyLocations(locations, run.Target.Id, newId, newSlug, newUrl);
        }

        if (locations.Count > 0)
        {
            await db.SaveChangesAsync();
            log($"  {locations.Count} Ort(e) der ReiseMap {(result.Outcome == TransferOutcome.Moved ? "verschoben" : "kopiert")}");
        }

        result.Message = result.Outcome switch
        {
            TransferOutcome.Moved => $"Nach {run.Target.Name} verschoben.",
            TransferOutcome.Overwritten => $"In {run.Target.Name} überschrieben.",
            _ => $"Nach {run.Target.Name} kopiert."
        };
        logger.LogInformation("{Singular} {Slug}: {Outcome} {Source} → {Target} ({Assets} Dateien)",
            singular, slug, result.Outcome, run.Source.Name, run.Target.Name, result.AssetsCopied);
    }

    private static void Retarget(PostLocation location, string instanceId, string postId, string slug, string url)
    {
        location.GhostInstanceId = instanceId;
        location.PostId = postId;
        location.PostSlug = slug;
        location.PostUrl = url;
        location.UpdatedAt = DateTime.UtcNow;
    }

    private void CopyLocations(List<PostLocation> locations, string instanceId, string postId, string slug, string url)
    {
        foreach (var source in locations)
        {
            var copy = new PostLocation
            {
                PostTitle = source.PostTitle, PostPublishedAt = source.PostPublishedAt, FeatureImage = source.FeatureImage,
                PlaceName = source.PlaceName, Country = source.Country, Latitude = source.Latitude, Longitude = source.Longitude,
                Source = source.Source, Confidence = source.Confidence, Reason = source.Reason, IsConfirmed = source.IsConfirmed,
                SortOrder = source.SortOrder, CreatedAt = DateTime.UtcNow
            };
            Retarget(copy, instanceId, postId, slug, url);
            db.PostLocations.Add(copy);
        }
    }

    // ----- Dateien -----

    /// <summary>
    /// Sucht Adressen unter /content/images|media|files/ der Quelle, kopiert jede Datei einmal ins Ziel und ersetzt
    /// die Adressen. Größenvarianten (/size/w600/…) werden auf das Original zurückgeführt und im Ziel nachgebildet.
    /// </summary>
    private async Task<string> RewriteAssetsAsync(TransferRun run, string text, TransferResult result, Action<string> log)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // Längste zuerst, damit keine kürzere Adresse innerhalb einer längeren ersetzt wird
        var matches = run.AssetPattern.Matches(text).Select(m => m.Value).Distinct().OrderByDescending(v => v.Length).ToList();
        foreach (var match in matches)
        {
            var m = run.AssetPattern.Match(match);
            var kind = m.Groups["kind"].Value;
            var rest = m.Groups["path"].Value;
            var sizePrefix = SizePrefix.Match(rest);
            var path = rest[sizePrefix.Length..];
            var key = $"{kind}/{path}";

            if (!run.AssetMap.TryGetValue(key, out var newUrl))
            {
                try
                {
                    newUrl = await CopyAssetAsync(run, kind, path);
                    run.AssetMap[key] = newUrl;
                    result.AssetsCopied++;
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Datei {path} nicht kopiert: {ex.Message}");
                    log($"  ! {path}: {ex.Message}");
                    run.AssetMap[key] = null; // nicht erneut versuchen, Adresse bleibt
                    continue;
                }
            }
            if (newUrl == null) continue;

            // Größenvariante im Ziel: /content/images/size/w600/… vor den Datumsordner setzen
            var replacement = newUrl;
            if (sizePrefix.Length > 0)
            {
                var marker = $"/content/{kind}/";
                var at = newUrl.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0)
                    replacement = newUrl[..(at + marker.Length)] + sizePrefix.Value + newUrl[(at + marker.Length)..];
            }
            text = text.Replace(match, replacement);
        }
        return text;
    }

    private async Task<string> CopyAssetAsync(TransferRun run, string kind, string path)
    {
        var sourceBase = $"{run.SourceBase}/content/{kind}/";
        var fileName = Uri.UnescapeDataString(Path.GetFileName(path));
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var isImageFile = extension is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".svg" or ".avif" or ".ico";

        byte[] data;
        string? contentType;
        // Bilder: Ghost legt das unverkleinerte Original als name_o.ext ab – wenn vorhanden, das nehmen
        if (kind == "images" && isImageFile && !Path.GetFileNameWithoutExtension(path).EndsWith("_o", StringComparison.Ordinal))
        {
            var originalPath = path[..^extension.Length] + "_o" + path[^extension.Length..];
            try { (data, contentType) = await ghostApi.DownloadAsync(sourceBase + originalPath); }
            catch { (data, contentType) = await ghostApi.DownloadAsync(sourceBase + path); }
        }
        else
        {
            (data, contentType) = await ghostApi.DownloadAsync(sourceBase + path);
        }

        // Vorschaubilder von Videos liegen unter /content/media/, werden aber als Bild hochgeladen
        var uploadKind = kind == "media" && isImageFile ? "images" : kind;
        // Ghost prüft Endung und Typ – die Endung ist verlässlicher als der Header des Quell-Servers
        var byExtension = MimeFor(extension);
        if (byExtension != "application/octet-stream" || string.IsNullOrEmpty(contentType)) contentType = byExtension;
        return await ghostApi.UploadAssetAsync(run.Target, uploadKind, data, fileName, contentType, fileName);
    }

    private static string MimeFor(string extension) => extension switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".avif" => "image/avif",
        ".ico" => "image/x-icon",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".gpx" => "application/gpx+xml",
        _ => "application/octet-stream"
    };

    // ----- Tags, Autoren, Tiers -----

    private async Task<List<object>> MapTagsAsync(TransferRun run, JsonElement post, TransferResult result, Action<string> log)
    {
        var tags = new List<object>();
        if (!post.TryGetProperty("tags", out var sourceTags) || sourceTags.ValueKind != JsonValueKind.Array)
            return tags;

        foreach (var tag in sourceTags.EnumerateArray())
        {
            var name = Str(tag, "name");
            var slug = Str(tag, "slug");
            var match = run.TargetTags.FirstOrDefault(t => t.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase))
                        ?? run.TargetTags.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                // Mit Beschreibung, Bild und SEO-Feldern anlegen – nicht nur den Namen
                var fields = new Dictionary<string, object?> { ["name"] = name, ["slug"] = slug };
                foreach (var field in new[] { "description", "visibility", "meta_title", "meta_description", "accent_color", "og_title", "og_description", "twitter_title", "twitter_description", "canonical_url" })
                {
                    if (tag.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null)
                        fields[field] = value.Clone();
                }
                foreach (var field in new[] { "feature_image", "og_image", "twitter_image" })
                {
                    var url = Str(tag, field);
                    if (url.Length > 0) fields[field] = await RewriteAssetsAsync(run, url, result, log);
                }

                using var created = await ghostApi.SendRawAsync(run.Target, HttpMethod.Post, "tags/", new { tags = new[] { fields } });
                var item = created.RootElement.GetProperty("tags")[0];
                match = new GhostTag { Id = Str(item, "id"), Name = Str(item, "name"), Slug = Str(item, "slug") };
                run.TargetTags.Add(match);
                log($"  Tag „{name}“ in {run.Target.Name} angelegt");
            }
            tags.Add(new { id = match.Id });
        }
        return tags;
    }

    private static List<object> MapAuthors(TransferRun run, JsonElement post, TransferResult result)
    {
        var authors = new List<object>();
        if (!post.TryGetProperty("authors", out var sourceAuthors) || sourceAuthors.ValueKind != JsonValueKind.Array)
            return authors;

        foreach (var author in sourceAuthors.EnumerateArray())
        {
            var email = Str(author, "email");
            var slug = Str(author, "slug");
            var match = run.TargetUsers.FirstOrDefault(u => email.Length > 0 && u.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
                        ?? run.TargetUsers.FirstOrDefault(u => u.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                authors.Add(new { id = match.Id });
            else
                result.Warnings.Add($"Autor „{Str(author, "name")}“ gibt es in {run.Target.Name} nicht.");
        }
        if (authors.Count == 0 && sourceAuthors.GetArrayLength() > 0)
            result.Warnings.Add($"Kein Autor zugeordnet – Ghost trägt den Eigentümer von {run.Target.Name} ein.");
        return authors;
    }

    private static void MapTiers(TransferRun run, JsonElement post, Dictionary<string, object?> body, TransferResult result)
    {
        if (Str(post, "visibility") != "tiers") return;

        var ids = new List<object>();
        if (post.TryGetProperty("tiers", out var tiers) && tiers.ValueKind == JsonValueKind.Array)
        {
            foreach (var tier in tiers.EnumerateArray())
            {
                var match = run.TargetTiers.FirstOrDefault(t => t.Slug.Equals(Str(tier, "slug"), StringComparison.OrdinalIgnoreCase))
                            ?? run.TargetTiers.FirstOrDefault(t => t.Name.Equals(Str(tier, "name"), StringComparison.OrdinalIgnoreCase));
                if (match != null) ids.Add(new { id = match.Id });
            }
        }

        if (ids.Count > 0)
        {
            body["tiers"] = ids;
        }
        else
        {
            body["visibility"] = "paid";
            result.Warnings.Add($"Die Tiers des Beitrags gibt es in {run.Target.Name} nicht – Sichtbarkeit auf „bezahlte Mitglieder“ gesetzt.");
        }
    }

    // ----- Hilfen -----

    private async IAsyncEnumerable<JsonElement> BrowseAsync(GhostInstance instance, string resource, string fields)
    {
        for (var page = 1; ; page++)
        {
            using var doc = await ghostApi.GetRawAsync(instance, $"{resource}/?limit=100&page={page}&fields={fields}&order=published_at%20desc");
            foreach (var item in doc.RootElement.GetProperty(resource).EnumerateArray())
                yield return item.Clone();

            var pages = doc.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("pagination", out var pagination)
                        && pagination.TryGetProperty("pages", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 1;
            if (page >= pages) yield break;
        }
    }

    private static string Str(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private sealed class TransferRun
    {
        public TransferRun(GhostInstance source, GhostInstance target, TransferOptions options)
        {
            Source = source;
            Target = target;
            Options = options;
            SourceBase = source.Url.TrimEnd('/');

            // https://quelle.tld[/unterordner]/content/…, auch http/https vertauscht, ohne Schema oder als __GHOST_URL__
            var uri = new Uri(SourceBase);
            var hostAndPath = Regex.Escape(uri.Authority + uri.AbsolutePath.TrimEnd('/'));
            AssetPattern = new Regex(
                $@"(?:(?:https?:)?//{hostAndPath}|__GHOST_URL__)/content/(?<kind>images|media|files)/(?<path>[^\s""'<>()\\?#]+)",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        public GhostInstance Source { get; }
        public GhostInstance Target { get; }
        public TransferOptions Options { get; }
        public string SourceBase { get; }
        public Regex AssetPattern { get; }
        /// <summary>Bereits kopierte Dateien: "images/2024/05/x.jpg" → neue URL (null = Kopieren fehlgeschlagen).</summary>
        public Dictionary<string, string?> AssetMap { get; } = new(StringComparer.Ordinal);
        public List<GhostUser> TargetUsers { get; set; } = new();
        public List<GhostTag> TargetTags { get; set; } = new();
        public List<GhostTier> TargetTiers { get; set; } = new();
    }
}
