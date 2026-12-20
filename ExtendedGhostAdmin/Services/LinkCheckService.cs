using System.Collections.Concurrent;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using ExtendedGhostAdmin.Models;
using HtmlAgilityPack;

namespace ExtendedGhostAdmin.Services;

public enum LinkState { Ok, Broken, Unsure }

/// <summary>Ein Vorkommen eines Links in einem Beitrag bzw. einer Seite.</summary>
public record LinkOccurrence(string Resource, string PostId, string PostTitle, string? PostUrl, string Text, string RawHref);

/// <summary>Ein Beitrag mit gleichem Slug in einer (anderen) Ghost-Instanz.</summary>
public record GhostLinkMatch(string InstanceName, string Url, string Title, string Status);

/// <summary>Ein geprüfter Link mit allen Stellen, an denen er vorkommt.</summary>
public class LinkCheckEntry
{
    public string Url { get; init; } = "";
    public List<LinkOccurrence> Occurrences { get; } = new();
    public LinkState State { get; set; }
    public int? StatusCode { get; set; }
    public string Reason { get; set; } = "";
    /// <summary>Zeigt der Link auf eine der konfigurierten Ghost-Instanzen?</summary>
    public bool IsGhostLink { get; set; }
    /// <summary>Gleicher Slug in den Ghost-Instanzen (veröffentlicht zuerst).</summary>
    public List<GhostLinkMatch> GhostMatches { get; } = new();
    /// <summary>Neue Adresse, nachdem der Link in Ghost ersetzt wurde.</summary>
    public string? ReplacedWith { get; set; }

    public string Text => Occurrences.Select(o => o.Text).FirstOrDefault(t => t.Length > 0) ?? "";
    public GhostLinkMatch? BestGhostMatch => GhostMatches.FirstOrDefault(m => m.Status == "published" && !SameUrl(m.Url, Url));

    internal static bool SameUrl(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

public class LinkCheckProgress
{
    public string Phase { get; set; } = "";
    public int Done { get; set; }
    public int Total { get; set; }
}

/// <summary>
/// Prüft alle Links in Beiträgen und Seiten einer Ghost-Instanz auf Erreichbarkeit. Links auf die eigenen Ghost-Blogs
/// werden zusätzlich per Slug in allen konfigurierten Instanzen gesucht – nach dem Aufteilen der WordPress-Beiträge
/// auf mehrere Blogs zeigt so mancher Link noch auf den falschen. Ersetzt wird im Lexical-Inhalt über die Admin-API.
/// </summary>
public class LinkCheckService(GhostApiService ghostApi, GhostConfigService config, ILogger<LinkCheckService> logger)
{
    private const int Parallel = 6;

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("de,en;q=0.8");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,*/*;q=0.8");
        return client;
    }

    public async Task<List<LinkCheckEntry>> CheckAsync(GhostInstance instance, bool includeExternal, Action<LinkCheckProgress> progress, CancellationToken cancel)
    {
        var state = new LinkCheckProgress { Phase = "Beiträge und Seiten laden" };
        progress(state);

        var items = (await ghostApi.GetPostsAsync(instance)).Select(p => ("posts", p)).ToList();
        items.AddRange((await ghostApi.GetPostsAsync(instance, resource: "pages")).Select(p => ("pages", p)));

        // Alle Ghost-Adressen (konfiguriert und in Ghost eingestellt) und die Slugs aller Instanzen
        state.Phase = "Slugs aller Ghost-Instanzen laden";
        progress(state);
        var ghostIndex = await BuildGhostIndexAsync(cancel);

        // Links sammeln: je Adresse alle Vorkommen
        var baseUri = new Uri(instance.Url.TrimEnd('/') + "/");
        var entries = new Dictionary<string, LinkCheckEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (resource, post) in items)
        {
            foreach (var (href, text) in ExtractLinks(post.Html))
            {
                if (!Uri.TryCreate(baseUri, href, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    continue;
                var url = uri.GetLeftPart(UriPartial.Query); // ohne #Anker
                var isGhost = ghostIndex.IsGhostHost(uri);
                if (!isGhost && !includeExternal) continue;

                if (!entries.TryGetValue(url, out var entry))
                    entries[url] = entry = new LinkCheckEntry { Url = url, IsGhostLink = isGhost };
                if (!entry.Occurrences.Any(o => o.PostId == post.Id && o.RawHref == href))
                    entry.Occurrences.Add(new LinkOccurrence(resource, post.Id, post.Title, post.Url, text, href));
            }
        }

        // Prüfen
        state.Phase = "Links prüfen";
        state.Total = entries.Count;
        state.Done = 0;
        progress(state);

        var queue = new ConcurrentQueue<LinkCheckEntry>(entries.Values);
        var workers = Enumerable.Range(0, Parallel).Select(async _ =>
        {
            while (!cancel.IsCancellationRequested && queue.TryDequeue(out var entry))
            {
                await CheckOneAsync(entry, ghostIndex, cancel);
                lock (state) state.Done++;
                progress(state);
            }
        });
        await Task.WhenAll(workers);
        cancel.ThrowIfCancellationRequested();

        logger.LogInformation("Link-Prüfung {Instance}: {Total} Links, {Broken} tot, {Unsure} unklar",
            instance.Name, entries.Count, entries.Values.Count(e => e.State == LinkState.Broken), entries.Values.Count(e => e.State == LinkState.Unsure));

        return entries.Values
            .OrderBy(e => e.State == LinkState.Broken ? 0 : e.State == LinkState.Unsure ? 1 : 2)
            .ThenBy(e => e.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task CheckOneAsync(LinkCheckEntry entry, GhostIndex ghostIndex, CancellationToken cancel)
    {
        // Ghost-Links: gleicher Slug in allen Instanzen
        if (entry.IsGhostLink && Uri.TryCreate(entry.Url, UriKind.Absolute, out var linkUri))
        {
            var slug = SlugOf(linkUri);
            if (slug != null && ghostIndex.BySlug.TryGetValue(slug, out var matches))
                entry.GhostMatches.AddRange(matches.OrderBy(m => m.Status == "published" ? 0 : 1));
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, entry.Url);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            var code = (int)response.StatusCode;
            entry.StatusCode = code;
            (entry.State, entry.Reason) = code switch
            {
                < 400 => (LinkState.Ok, "erreichbar"),
                404 or 410 => (LinkState.Broken, $"Seite nicht gefunden ({code})"),
                // Viele Seiten sperren automatische Abfragen – das heißt nicht, dass der Link tot ist
                401 or 403 or 405 or 429 or 999 => (LinkState.Unsure, $"Seite verweigert die automatische Prüfung ({code}) – im Browser prüfen"),
                _ => (LinkState.Unsure, $"Server antwortet mit Fehler {code}")
            };

            // Ghost-Seite erreichbar, aber umgeleitet auf eine andere Adresse (z. B. Startseite) – Ghost leitet Unbekanntes nicht um, Hinweis nur
            if (entry.State == LinkState.Ok && entry.IsGhostLink && response.RequestMessage?.RequestUri is { } final
                && !LinkCheckEntry.SameUrl(final.GetLeftPart(UriPartial.Query), entry.Url))
                entry.Reason = $"erreichbar (weitergeleitet auf {final})";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            entry.State = LinkState.Unsure;
            entry.Reason = "keine Antwort (Zeitüberschreitung)";
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound })
        {
            entry.State = LinkState.Broken;
            entry.Reason = "Domain existiert nicht (mehr)";
        }
        catch (Exception ex)
        {
            entry.State = LinkState.Unsure;
            entry.Reason = $"nicht abrufbar: {ex.GetBaseException().Message}";
        }

        // Ghost-Link tot, aber der Beitrag liegt (jetzt) in einem anderen Blog
        if (entry.State == LinkState.Broken && entry.BestGhostMatch is { } match)
            entry.Reason += $" – liegt jetzt in {match.InstanceName}";
    }

    /// <summary>
    /// Ersetzt den Link in allen betroffenen Beiträgen/Seiten der Instanz. Geändert wird der Lexical-Inhalt
    /// (Link-Knoten und HTML-Karten); liefert die Zahl der geänderten Einträge, wirft bei Fehlern.
    /// </summary>
    public async Task<(int Changed, List<string> Problems)> ReplaceAsync(GhostInstance instance, LinkCheckEntry entry, string newUrl)
    {
        var problems = new List<string>();
        var changed = 0;
        foreach (var group in entry.Occurrences.GroupBy(o => (o.Resource, o.PostId)))
        {
            var (resource, id) = group.Key;
            var title = group.First().PostTitle;
            try
            {
                using var doc = await ghostApi.GetRawAsync(instance, $"{resource}/{id}/?formats=lexical");
                var post = doc.RootElement.GetProperty(resource)[0];
                var lexical = post.TryGetProperty("lexical", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
                var updatedAt = post.GetProperty("updated_at").GetString();
                if (lexical.Length == 0)
                {
                    problems.Add($"„{title}“: kein Lexical-Inhalt (älterer Beitrag) – bitte in Ghost von Hand ändern.");
                    continue;
                }

                var replaced = lexical;
                foreach (var href in group.Select(o => o.RawHref).Append(entry.Url).Distinct())
                    replaced = ReplaceInLexical(replaced, href, newUrl);

                if (replaced == lexical)
                {
                    problems.Add($"„{title}“: Link im Inhalt nicht gefunden (evtl. in einer Karte, die Ghost erst beim Anzeigen erzeugt).");
                    continue;
                }

                using var _ = await ghostApi.SendRawAsync(instance, HttpMethod.Put, $"{resource}/{id}/",
                    new Dictionary<string, object> { [resource] = new[] { new { lexical = replaced, updated_at = updatedAt } } });
                changed++;
                logger.LogInformation("Link {Old} → {New} in {Resource}/{Id} ({Title}) ersetzt", entry.Url, newUrl, resource, id, title);
            }
            catch (Exception ex)
            {
                problems.Add($"„{title}“: {ex.Message}");
            }
        }

        if (changed > 0)
            entry.ReplacedWith = newUrl;
        return (changed, problems);
    }

    private static readonly JavaScriptEncoder JsonText = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    // Im Lexical-JSON steht die Adresse als Wert ("url":"…") oder in HTML-Karten als href=\"…\" (JSON-escaped)
    private static string ReplaceInLexical(string lexical, string oldUrl, string newUrl)
    {
        var oldJson = JsonText.Encode(oldUrl);
        var newJson = JsonText.Encode(newUrl);
        var oldHtml = JsonText.Encode(WebUtility.HtmlEncode(oldUrl));
        var newHtml = JsonText.Encode(WebUtility.HtmlEncode(newUrl));
        return lexical
            .Replace($"\"{oldJson}\"", $"\"{newJson}\"")
            .Replace($"\\\"{oldJson}\\\"", $"\\\"{newJson}\\\"")
            .Replace($"\\\"{oldHtml}\\\"", $"\\\"{newHtml}\\\"")
            .Replace($"'{oldJson}'", $"'{newJson}'");
    }

    private static IEnumerable<(string Href, string Text)> ExtractLinks(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) yield break;
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var anchors = doc.DocumentNode.SelectNodes("//a[@href]");
        if (anchors == null) yield break;
        foreach (var a in anchors)
        {
            var href = WebUtility.HtmlDecode(a.GetAttributeValue("href", "")).Trim();
            if (href.Length == 0 || href.StartsWith('#') || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                continue;
            yield return (href, WebUtility.HtmlDecode(a.InnerText).Trim());
        }
    }

    // https://blog.tld/mein-beitrag/ -> "mein-beitrag"; Tag-, Autor- und Startseiten haben keinen Beitrags-Slug
    private static string? SlugOf(Uri uri)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        if (parts[0] is "tag" or "author" or "page" or "rss" or "content" or "ghost" or "p") return null;
        return Uri.UnescapeDataString(parts[^1]).ToLowerInvariant();
    }

    private async Task<GhostIndex> BuildGhostIndexAsync(CancellationToken cancel)
    {
        var index = new GhostIndex();
        foreach (var instance in config.Load().Instances)
        {
            cancel.ThrowIfCancellationRequested();
            index.AddHost(instance.Url);
            var siteUrl = await ghostApi.GetSiteUrlAsync(instance);
            if (siteUrl != null) index.AddHost(siteUrl);

            foreach (var resource in new[] { "posts", "pages" })
            {
                try
                {
                    for (var page = 1; ; page++)
                    {
                        using var doc = await ghostApi.GetRawAsync(instance, $"{resource}/?limit=100&page={page}&fields=slug,url,title,status");
                        foreach (var item in doc.RootElement.GetProperty(resource).EnumerateArray())
                        {
                            var slug = item.GetProperty("slug").GetString() ?? "";
                            if (!index.BySlug.TryGetValue(slug, out var list))
                                index.BySlug[slug] = list = new();
                            list.Add(new GhostLinkMatch(instance.Name, item.GetProperty("url").GetString() ?? "",
                                item.GetProperty("title").GetString() ?? "", item.GetProperty("status").GetString() ?? ""));
                        }
                        var pages = doc.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("pagination", out var p)
                                    && p.TryGetProperty("pages", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 1;
                        if (page >= pages) break;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Slugs von {Instance} ({Resource}) nicht lesbar", instance.Name, resource);
                }
            }
        }
        return index;
    }

    private sealed class GhostIndex
    {
        private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<GhostLinkMatch>> BySlug { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AddHost(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                _hosts.Add(Bare(uri.Host));
        }

        public bool IsGhostHost(Uri uri) => _hosts.Contains(Bare(uri.Host));

        private static string Bare(string host) => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }
}
