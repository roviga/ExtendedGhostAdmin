using System.Text.Json;
using System.Text.Json.Serialization;

namespace wp2ghost
{
    // =============================================================================
    // ImportStatistics — Fortschritt des Imports: was gibt es in WordPress, was ist abgerufen,
    // was ist schon in Ghost (aktive Instanz)? Je WordPress-ID wird der Slug bestimmt
    // (Slug-Zuordnung, sonst aus der abgerufenen Datei, sonst aus der Liste der abgefragten
    // Beiträge) und in Ghost-Beiträgen und -Seiten gesucht.
    // =============================================================================
    public class ImportStatisticsResult
    {
        [JsonPropertyName("wp_posts")] public int WpPosts { get; set; }
        [JsonPropertyName("wp_pages")] public int WpPages { get; set; }
        [JsonPropertyName("imported_posts")] public int ImportedPosts { get; set; }
        [JsonPropertyName("imported_pages")] public int ImportedPages { get; set; }
        /// <summary>Lokal abgerufen und noch offen bzw. archiviert (nur Beiträge/Seiten, die es in WordPress noch gibt).</summary>
        [JsonPropertyName("fetched_open")] public int FetchedOpen { get; set; }
        [JsonPropertyName("fetched_archived")] public int FetchedArchived { get; set; }
        /// <summary>Abgerufen, aber noch nicht in Ghost.</summary>
        [JsonPropertyName("fetched_not_imported")] public int FetchedNotImported { get; set; }
        /// <summary>Weder abgerufen noch in Ghost.</summary>
        [JsonPropertyName("not_fetched")] public int NotFetched { get; set; }
        /// <summary>Alle Beiträge und Seiten der Ghost-Instanz (auch solche, die nicht aus WordPress stammen).</summary>
        [JsonPropertyName("ghost_total")] public int GhostTotal { get; set; }
        [JsonPropertyName("ghost_label")] public string GhostLabel { get; set; } = "";
        /// <summary>False, wenn Ghost nicht eingerichtet/erreichbar war – dann fehlen die Ghost-Zahlen.</summary>
        [JsonPropertyName("ghost_checked")] public bool GhostChecked { get; set; }
        [JsonPropertyName("note")] public string? Note { get; set; }
        [JsonPropertyName("computed_at")] public DateTime ComputedAt { get; set; }

        [JsonIgnore] public int WpTotal => WpPosts + WpPages;
        [JsonIgnore] public int ImportedTotal => ImportedPosts + ImportedPages;
    }

    public static class ImportStatistics
    {
        private static readonly HttpClient httpClient = new();

        public static async Task<ImportStatisticsResult> ComputeAsync()
        {
            var result = new ImportStatisticsResult { ComputedAt = DateTime.Now, GhostLabel = Importer.GhostLabel(Importer.ActiveGhost) };

            // 1. Was gibt es in WordPress?
            var postIds = await GetWordPressIdsAsync("post");
            var pageIds = await GetWordPressIdsAsync("page");
            result.WpPosts = postIds.Count;
            result.WpPages = pageIds.Count;

            // 2. Was ist lokal abgerufen (offen/archiviert) und unter welchem Slug?
            string postsDir = Path.Combine(Importer.BaseDir, "ghostPosts");
            var localSlug = new Dictionary<int, string>();
            var open = new HashSet<int>();
            var archived = new HashSet<int>();
            foreach (var (dir, set) in new[] { (Path.Combine(postsDir, "archiv"), archived), (postsDir, open) })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string file in Directory.GetFiles(dir, "*.json"))
                {
                    try
                    {
                        var post = JsonSerializer.Deserialize<GhostPostFile>(File.ReadAllText(file));
                        if (post == null || post.WpId <= 0) continue;
                        set.Add(post.WpId);
                        localSlug[post.WpId] = SlugHelper.Clean(post.Slug, $"post-{post.WpId}");
                    }
                    catch { /* defekte Datei: nicht zählen */ }
                }
            }
            // Nach dem Archivieren erneut abgerufen: Datei liegt in beiden Ordnern – die offene gilt
            archived.ExceptWith(open);
            var processedSlugs = PostFetcher.GetProcessedSlugs();

            // 3. Was ist schon in Ghost?
            HashSet<string>? ghostSlugs = null;
            if (!GhostApi.IsConfigured())
            {
                result.Note = "Ghost ist im WP-Import nicht eingerichtet – ohne Zugangsdaten lässt sich nicht prüfen, was schon importiert ist.";
            }
            else
            {
                try
                {
                    ghostSlugs = await GhostApi.BrowseAllSlugsAsync();
                    result.GhostChecked = true;
                    result.GhostTotal = ghostSlugs.Count;
                }
                catch (Exception ex)
                {
                    result.Note = $"Ghost war nicht erreichbar ({ex.Message}) – die Zahlen für „importiert“ fehlen.";
                }
            }

            // 4. Je WordPress-ID einordnen
            foreach (var (ids, isPage) in new[] { (postIds, false), (pageIds, true) })
            {
                foreach (int id in ids)
                {
                    bool fetched = open.Contains(id) || archived.Contains(id);
                    if (open.Contains(id)) result.FetchedOpen++;
                    else if (archived.Contains(id)) result.FetchedArchived++;

                    string? slug = SlugAssignments.GetGhostSlug(id)
                                   ?? (localSlug.TryGetValue(id, out var s) ? s : null)
                                   ?? (processedSlugs.TryGetValue(id, out var p) && p.Length > 0 ? SlugHelper.Clean(p, $"post-{id}") : null);
                    bool imported = ghostSlugs != null && slug != null && ghostSlugs.Contains(slug);

                    if (imported)
                    {
                        if (isPage) result.ImportedPages++; else result.ImportedPosts++;
                    }
                    else if (fetched) result.FetchedNotImported++;
                    else result.NotFetched++;
                }
            }
            return result;
        }

        private static async Task<List<int>> GetWordPressIdsAsync(string postType)
        {
            string url = $"{Importer.WpBaseUrl.TrimEnd('/')}/wp-json/custom/v1/posts-ids?post_type={postType}";
            using var response = await httpClient.GetAsync(url);
            // Das Plugin meldet "keine Beiträge" mit 404
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return new();
            response.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<IdsResponse>(await response.Content.ReadAsStringAsync())?.Ids ?? new();
        }
    }
}
