using System.Text.Json;

namespace wp2ghost
{
    // =============================================================================
    // PostFetcher — Posts von WordPress abrufen, verarbeiten
    // =============================================================================
    static class PostFetcher
    {
        private static readonly HttpClient httpClient = new();
        private static HashSet<int> ProcessedPosts = new();
        private static List<GhostPost> GhostPosts = new();
        private static string ProcessedPostsPath = "";
        //private static string MarkdownDir = "";
        private static string GhostPostsDir = "";
        private static string BaseDir = "";

        public static int ProcessedCount => ProcessedPosts.Count;
        public static int PostCount => GhostPosts.Count;
        public static IReadOnlyList<GhostPost> Posts => GhostPosts;

        public static void Init(string baseDir)
        {
            BaseDir = baseDir;
            ProcessedPostsPath = Path.Combine(baseDir, "processed_posts.txt");
            //MarkdownDir = Path.Combine(baseDir, "markdown");
            GhostPostsDir = Path.Combine(baseDir, "ghostPosts");

            ////if (!Directory.Exists(MarkdownDir))
            ////    Directory.CreateDirectory(MarkdownDir);
            if (!Directory.Exists(GhostPostsDir))
                Directory.CreateDirectory(GhostPostsDir);

            LoadProcessedPosts();
        }

        public static void ClearProcessedPosts()
        {
            ProcessedPosts.Clear();
            File.WriteAllText(ProcessedPostsPath, "wp_id,wp_slug,ghost_id" + Environment.NewLine);
            if (Directory.Exists(GhostPostsDir))
            {
                foreach (var file in Directory.GetFiles(GhostPostsDir, "*.json"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            Console.WriteLine("Abgefragte Posts wurden zurückgesetzt.");
        }

        // Warum WordPress den geschützten Inhalt nicht geliefert hat
        private static string ProtectedHint(WpPostResponse post) =>
            post.ProtectedAreas == null && !post.PasswordProtected ? "WordPress-Plugin „RBR Export to Ghost“ bitte auf Version 1.2.0 aktualisieren"
            : Importer.WpExportKey.Length == 0 ? "WordPress-Export-Schlüssel fehlt (Einstellungen, Schlüssel unter WordPress → Werkzeuge → RBR Export)"
            : "WordPress-Export-Schlüssel ist falsch (WordPress → Werkzeuge → RBR Export)";

        public static void ShowInfo()
        {
            if (ProcessedPosts.Count > 0)
            {
                Console.WriteLine($"Letzte abgefragte Objekte: {string.Join(", ", ProcessedPosts.OrderByDescending(x => x).Take(10))}");
            }
        }

        /// <summary>Alle Kategorien des WordPress-Blogs (Plugin-Route custom/v1/categories, ab Plugin-Version 1.1.0).</summary>
        public static async Task<List<WpCategoryEntry>> GetCategoriesAsync(string wpBaseUrl)
        {
            string url = $"{wpBaseUrl.TrimEnd('/')}/wp-json/custom/v1/categories";
            using var response = await httpClient.GetAsync(url);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new InvalidOperationException("Das WordPress-Plugin „RBR Export to Ghost“ kennt die Kategorien noch nicht – bitte auf Version 1.1.0 aktualisieren.");
            response.EnsureSuccessStatusCode();

            var result = JsonSerializer.Deserialize<CategoriesResponse>(await response.Content.ReadAsStringAsync());
            return (result?.Categories ?? new())
                .Select(c => { c.Name = System.Net.WebUtility.HtmlDecode(c.Name); return c; })
                .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Ruft Beiträge (und ohne Kategorie-Filter auch Seiten) von WordPress ab. Mit <paramref name="categories"/> nur
        /// Beiträge dieser Kategorien (inkl. Unterkategorien). Bereits früher abgerufene Beiträge werden nur nach Rückfrage
        /// erneut abgerufen.
        /// </summary>
        public static async Task FetchFromWordPressAsync(string wpBaseUrl, int maxPosts, IReadOnlyCollection<WpCategoryEntry>? categories = null)
        {
            Console.WriteLine();
            Console.WriteLine("Starte Abruf von WordPress...");

            string wpHost = "";
            try { wpHost = new Uri(wpBaseUrl).Host.ToLowerInvariant(); } catch { }

            try
            {
                var allPostIds = new List<int>();
                bool filtered = categories is { Count: > 0 };
                // Seiten haben keine Kategorien – mit Filter werden nur Beiträge abgerufen
                var postTypes = filtered ? new[] { "post" } : new[] { "post", "page" };
                if (filtered)
                    Console.WriteLine($"Nur Kategorien: {string.Join(", ", categories!.Select(c => c.Name))} (inkl. Unterkategorien, nur Beiträge)");

                foreach (var postType in postTypes)
                {
                    Console.WriteLine($"Hole {postType}-IDs von der WordPress-API...");
                    string idsUrl = $"{wpBaseUrl.TrimEnd('/')}/wp-json/custom/v1/posts-ids?post_type={postType}";
                    if (filtered)
                        idsUrl += $"&categories={string.Join(",", categories!.Select(c => c.Id))}";
                    var idsResponse = await httpClient.GetStringAsync(idsUrl);
                    var idsObj = JsonSerializer.Deserialize<IdsResponse>(idsResponse);

                    // Ein älteres Plugin ignoriert den Filter und liefert alle Beiträge – dann lieber abbrechen
                    if (filtered && idsObj?.Categories == null)
                    {
                        Console.WriteLine("[Fehler] Das WordPress-Plugin „RBR Export to Ghost“ kennt den Kategorie-Filter noch nicht – bitte auf Version 1.1.0 aktualisieren. Abruf abgebrochen.");
                        return;
                    }
                    if (idsObj?.Ids != null)
                        allPostIds.AddRange(idsObj.Ids);
                }

                if (allPostIds.Count == 0)
                {
                    Console.WriteLine(filtered ? "In diesen Kategorien gibt es keine veröffentlichten Beiträge." : "Keine Beiträge oder Seiten gefunden.");
                    return;
                }

                ProcessedPosts.Clear();
                LoadProcessedPosts();

                // Duplikate = früher schon abgerufene Beiträge: nur nach Rückfrage erneut abrufen
                var duplicateIds = allPostIds.Where(ProcessedPosts.Contains).ToList();
                var refetchIds = AskForDuplicates(duplicateIds).ToHashSet();
                var pendingIds = allPostIds.Where(id => !ProcessedPosts.Contains(id) || refetchIds.Contains(id)).ToList();
                Console.WriteLine($"Insgesamt gefunden: {allPostIds.Count}, davon neu: {allPostIds.Count - duplicateIds.Count}, " +
                                  $"bereits abgerufen: {duplicateIds.Count} (erneut: {refetchIds.Count}) → zu verarbeiten: {pendingIds.Count}");

                if (pendingIds.Count == 0)
                {
                    Console.WriteLine("Nichts zu tun – alle gefundenen Beiträge wurden bereits abgerufen.");
                    return;
                }

                if (maxPosts > 0)
                    pendingIds = pendingIds.Take(maxPosts).ToList();

                Console.WriteLine($"Es werden {pendingIds.Count} Beiträge/Seiten verarbeitet.");

                // Importregel: schon in Ghost vorhandene Beiträge/Seiten nicht erneut abrufen (Slugs einmal laden)
                var ghostSlugs = await LoadGhostSlugsAsync();
                int skippedInGhost = 0;

                int internalId = 1;
                if (GhostPosts.Count > 0)
                {
                    var lastId = GhostPosts.Select(gp => int.TryParse(gp.Id, out int id) ? id : 0).Max();
                    internalId = lastId + 1;
                }
                int processed = 0;

                foreach (int wpId in pendingIds)
                {
                    Console.WriteLine($"[{++processed}/{pendingIds.Count}] -> Beitrag/Seite ID: {wpId}...");
                    string detailUrl = $"{wpBaseUrl.TrimEnd('/')}/wp-json/custom/v1/post-details/{wpId}";

                    //string postUrl = $"{wpBaseUrl.TrimEnd('/')}/wp-json/wp/v2/posts/{wpId}?_embed";
         
                    try
                    {
                        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, detailUrl);
                        // Export-Schlüssel: nur damit liefert das Plugin (ab 1.2.0) geschützte Inhalte
                        if (Importer.WpExportKey.Length > 0)
                            detailRequest.Headers.Add("X-RBR-Export-Key", Importer.WpExportKey);
                        using var detailResponse = await httpClient.SendAsync(detailRequest);
                        detailResponse.EnsureSuccessStatusCode();
                        var detailJson = await detailResponse.Content.ReadAsStringAsync();
                        var wpPost = JsonSerializer.Deserialize<WpPostResponse>(detailJson);

                        //var postJson = await httpClient.GetStringAsync(postUrl);

                        if (wpPost == null)
                        {
                            Console.WriteLine($"   Übersprungen (null).");
                            MarkProcessed(wpId, null);
                            continue;
                        }

                        // Schon in Ghost (gleicher Slug oder zugeordneter Slug)? Dann nichts herunterladen
                        if (ghostSlugs != null)
                        {
                            string slug = SlugAssignments.GetGhostSlug(wpId) ?? SlugHelper.Clean(wpPost.Slug, $"post-{wpId}");
                            if (ghostSlugs.Contains(slug))
                            {
                                Console.WriteLine($"   Übersprungen – „{System.Net.WebUtility.HtmlDecode(wpPost.Title ?? "")}“ ist bereits in Ghost ({slug}). (Importregel, abschaltbar)");
                                MarkProcessed(wpId, wpPost.Slug);
                                skippedInGhost++;
                                continue;
                            }
                        }

                        string htmlContent = wpPost.Content ?? "";

                        // Geschützte Inhalte: Passster-Formulare entfernen, Inhalt hinter einer Marke anhängen (Bilder werden mitgeladen)
                        int protectedMissing = ProtectedContent.Extract(ref htmlContent, wpPost.ProtectedAreas, out int protectedForms);
                        if (protectedForms > 0)
                            Console.WriteLine(protectedMissing == 0
                                ? $"   [Geschützt] {protectedForms} passwortgeschützte(r) Bereich(e) – kommt in Ghost ans Ende, nur für Tier „{ImportRules.Current.ProtectedTier}“"
                                : $"   [Warnung] {protectedMissing} von {protectedForms} geschützten Bereich(en) ohne Inhalt – {ProtectedHint(wpPost)}. Beitrag wird so nicht gesendet.");
                        bool protectedPost = wpPost.PasswordProtected;
                        if (protectedPost && string.IsNullOrWhiteSpace(htmlContent))
                        {
                            protectedMissing++;
                            Console.WriteLine($"   [Warnung] Beitrag mit WordPress-Kennwort ohne Inhalt – {ProtectedHint(wpPost)}. Beitrag wird so nicht gesendet.");
                        }
                        else if (protectedPost)
                            Console.WriteLine($"   [Geschützt] Beitrag mit WordPress-Kennwort – in Ghost nur für Tier „{ImportRules.Current.ProtectedTier}“");

                        htmlContent = await VideoLinkCleaner.RemoveDeadVideosAsync(htmlContent);
                        // Veröffentlichungsdatum des WordPress-Beitrags: für Ghost in UTC, lokal für Dateinamen
                        string? postDateUtc = DateHelper.FromGmt(wpPost.DateGmt) ?? DateHelper.ToGhostUtc(wpPost.Date);
                        if (postDateUtc == null)
                            Console.WriteLine("   [Warnung] WordPress liefert kein lesbares Datum für diesen Beitrag");
                        var postDate = DateTime.TryParse(wpPost.Date, out var parsedDate) ? parsedDate : DateTime.Now;

                        // Auf WordPress gehostete Videos herunterladen und als Ghost-Video-Karte einbinden
                        var mediaFiles = new List<string>();
                        htmlContent = await MigrateVideosAsync(htmlContent, wpHost, postDate, mediaFiles);

                        // Featured Image: falls von der WP API nicht gesetzt, ersten Bild-URL aus HTML nehmen
                        if (string.IsNullOrEmpty(wpPost.FeaturedImage))
                        {
                            var firstImgMatch = System.Text.RegularExpressions.Regex.Match(ProtectedContent.Split(htmlContent).Public, @"<img\s+[^>]*src=[""']([^""']+)[""'][^>]*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            if (firstImgMatch.Success)
                            {
                                string firstImgUrl = firstImgMatch.Groups[1].Value;
                                if (IsInternalUrl(firstImgUrl, wpHost))
                                {
                                    wpPost.FeaturedImage = firstImgUrl;
                                    Console.WriteLine($"   [Featured Image] Aus HTML extrahiert (da API keine lieferte): {Path.GetFileName(new Uri(firstImgUrl).AbsolutePath)}");
                                }
                            }
                        }

                        // Alle internen Bild-URLs im HTML (src, srcset, data-*, href) — keine externen Links
                        var htmlImageUrls = ExtractImageUrls(htmlContent, wpHost);

                        // Varianten desselben Bildes (Original, -scaled, -1024x683, ?w=...) zusammenfassen:
                        // pro Bild wird genau EINE Datei geladen, auf die alle Varianten umgeschrieben werden.
                        var imageGroups = new Dictionary<string, List<string>>();
                        var mediaUrls = (wpPost.MediaFiles ?? new()).Where(u => IsInternalUrl(u, wpHost)).ToList();
                        if (!string.IsNullOrEmpty(wpPost.FeaturedImage))
                            mediaUrls.Add(wpPost.FeaturedImage);
                        foreach (string url in htmlImageUrls.Concat(mediaUrls))
                        {
                            string key = ImageManager.GetImageKey(url);
                            if (!imageGroups.TryGetValue(key, out var variants))
                                imageGroups[key] = variants = new List<string>();
                            variants.Add(url);
                        }

                        // Im Beitrag verwendet = kommt im HTML vor oder ist das Featured Image
                        var usedKeys = htmlImageUrls.Select(ImageManager.GetImageKey).ToHashSet();
                        if (!string.IsNullOrEmpty(wpPost.FeaturedImage))
                            usedKeys.Add(ImageManager.GetImageKey(wpPost.FeaturedImage));

                        var imageFiles = new List<string>();
                        var ghostPathByKey = new Dictionary<string, string>();
                        foreach (var group in imageGroups)
                        {
                            // Nur angehängte, nicht verwendete Bilder: in den Extra-Ordner, nicht nach Ghost
                            if (!usedKeys.Contains(group.Key))
                            {
                                await ImageManager.DownloadUnusedAsync(group.Value, wpId);
                                continue;
                            }

                            var downloaded = await ImageManager.DownloadBestAsync(group.Value, postDate);
                            if (!downloaded.HasValue) continue;
                            ghostPathByKey[group.Key] = $"__GHOST_URL__/content/images/{downloaded.Value.RelativePath}";
                            if (!imageFiles.Contains(downloaded.Value.RelativePath))
                                imageFiles.Add(downloaded.Value.RelativePath);
                        }

                        // Längste URLs zuerst ersetzen, damit "bild.jpg" nicht in "bild.jpg?w=1024" hineinersetzt
                        foreach (string url in htmlImageUrls.OrderByDescending(u => u.Length))
                        {
                            if (ghostPathByKey.TryGetValue(ImageManager.GetImageKey(url), out string? ghostMediaPath))
                                htmlContent = htmlContent.Replace(url, ghostMediaPath);
                        }

                        // WordPress HTML zu Ghost-kompatibles HTML konvertieren (Galerien, Figures, etc.)
                        htmlContent = HtmlGhostConverter.Convert(htmlContent, ImageManager.TryGetImageSize);

                        // Geschützten Teil wieder abtrennen: er kommt erst beim Senden ans Ende (hinter Kommentare und Sperre)
                        var (publicHtml, protectedHtml) = ProtectedContent.Split(htmlContent);
                        htmlContent = publicHtml;

                        int remainingWpImages = ExtractImageUrls(htmlContent, wpHost).Count;
                        if (remainingWpImages > 0)
                            Console.WriteLine($"   [Warnung] {remainingWpImages} Bild-URL(s) zeigen weiterhin auf WordPress");

                        // WordPress-Kommentare als Block ans Beitragsende hängen
                        int realComments = CommentBlockBuilder.CountRealComments(wpPost.Comments);
                        if (realComments > 0)
                        {
                            htmlContent = CommentBlockBuilder.Append(htmlContent, wpPost.Comments);
                            Console.WriteLine($"   [Kommentare] {realComments} Kommentar(e) angehängt");
                        }

                        // Featured Image (wurde oben mit heruntergeladen)
                        string featureImageGhostPath = "";
                        if (!string.IsNullOrEmpty(wpPost.FeaturedImage)
                            && ghostPathByKey.TryGetValue(ImageManager.GetImageKey(wpPost.FeaturedImage), out string? featPath))
                        {
                            featureImageGhostPath = featPath;
                        }

                        var ghostPost = new GhostPost
                        {
                            Id = internalId.ToString(),
                            Title = wpPost.Title,
                            Slug = SlugHelper.Clean(wpPost.Slug, $"post-{wpId}"),
                            Html = htmlContent,
                            FeatureImage = string.IsNullOrEmpty(featureImageGhostPath) ? null : featureImageGhostPath,
                            Status = "published",
                            CreatedAt = postDateUtc,
                            PublishedAt = postDateUtc
                        };

                        GhostPosts.Add(ghostPost);

                        // JSON-Datei in ghostPosts/ speichern
                        var ghostPostFile = new GhostPostFile
                        {
                            WpId = wpId,
                            WpSlug = wpPost.Slug,
                            GhostId = ghostPost.Id,
                            Title = wpPost.Title,
                            Slug = SlugHelper.Clean(wpPost.Slug, $"post-{wpId}"),
                            Excerpt = wpPost.Excerpt,
                            Status = "published",
                            CreatedAt = postDateUtc,
                            PublishedAt = postDateUtc,
                            FeatureImage = featureImageGhostPath,
                            Categories = wpPost.Categories ?? new(),
                            Tags = wpPost.Tags ?? new(),
                            Keywords = wpPost.Keywords ?? "",
                            Comments = wpPost.Comments ?? new(),
                            ImageFiles = imageFiles,
                            MediaFiles = mediaFiles,
                            Html = htmlContent,
                            ProtectedHtml = protectedHtml,
                            ProtectedMissing = protectedMissing,
                            ProtectedPost = protectedPost
                        };
                        string jsonPath = Path.Combine(GhostPostsDir, $"{ghostPostFile.WpId}.json");
                        File.WriteAllText(jsonPath, JsonSerializer.Serialize(ghostPostFile, new JsonSerializerOptions { WriteIndented = true }));

                        // Cache sofort speichern (nicht erst beim Beenden)
                        ImageManager.SaveCache();

                        InternalLinkManager.Register(wpId, wpPost.Slug, ghostPostFile.Slug ?? "");
                        MarkProcessed(wpId, wpPost.Slug);
                        internalId++;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"   Fehler beim Abrufen von ID {wpId}: {ex.Message}");
                        MarkProcessed(wpId, null);
                    }
                }

                Console.WriteLine();
                Console.WriteLine("=========================================");
                Console.WriteLine($"  Abruf abgeschlossen! {GhostPosts.Count} Beiträge geladen.");
                if (skippedInGhost > 0)
                    Console.WriteLine($"  Übersprungen, weil schon in Ghost: {skippedInGhost}");
                Console.WriteLine($"  Abgefragte Posts insgesamt: {ProcessedPosts.Count}");
                Console.WriteLine("  Nutze Option 2 um die Ghost ZIP zu erstellen.");
                Console.WriteLine("=========================================");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\nFehler beim Abruf: {ex.Message}");
                Console.WriteLine($"Stack Trace: {ex.StackTrace}");
            }
        }

        //public static void SaveAllMarkdownFiles()
        //{
        //    foreach (var post in GhostPosts)
        //    {
        //        if (string.IsNullOrEmpty(post.Slug)) continue;
        //        string mdPath = Path.Combine(MarkdownDir, $"{post.Slug}.md");
        //        if (!string.IsNullOrEmpty(post.Markdown))
        //            File.WriteAllText(mdPath, post.Markdown);
        //    }
        //    Console.WriteLine($"Markdown-Dateien gespeichert: {GhostPosts.Count} Dateien unter {MarkdownDir}");
        //}

        // Bild-URL irgendwo im HTML: src, srcset, data-orig-file, data-large-file, href ...
        // inkl. Query (?w=1024), damit beim Ersetzen nichts davon stehen bleibt.
        private static readonly System.Text.RegularExpressions.Regex ImageUrlRegex = new(
            @"https?://[^\s""'<>()]+?\.(?:jpe?g|png|gif|webp|svg|bmp|tiff?)(?:\?[^\s""'<>]*)?(?=[\s""'<>,)&\\]|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private static List<string> ExtractImageUrls(string html, string wpHost)
        {
            var urls = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in ImageUrlRegex.Matches(html))
            {
                string url = m.Value;
                if (IsInternalUrl(url, wpHost) && !urls.Contains(url))
                    urls.Add(url);
            }
            return urls;
        }

        /// <summary>
        /// Ersetzt jedes auf WordPress gehostete &lt;video&gt; durch eine Ghost-Video-Karte, deren Quelle
        /// auf die heruntergeladene Datei zeigt (__GHOST_URL__/content/media/...).
        /// </summary>
        private static async Task<string> MigrateVideosAsync(string html, string wpHost, DateTime postDate, List<string> mediaFiles)
        {
            if (!html.Contains("<video", StringComparison.OrdinalIgnoreCase)) return html;

            var doc = new HtmlAgilityPack.HtmlDocument();
            doc.LoadHtml(html);
            var videos = doc.DocumentNode.SelectNodes("//video");
            if (videos == null) return html;

            bool changed = false;
            foreach (var video in videos.ToList())
            {
                string url = video.GetAttributeValue("src", "");
                if (url.Length == 0)
                    url = video.SelectSingleNode("./source[@src]")?.GetAttributeValue("src", "") ?? "";
                url = HtmlAgilityPack.HtmlEntity.DeEntitize(url).Trim();
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || !IsInternalUrl(url, wpHost)) continue;

                var downloaded = await MediaManager.DownloadAsync(url, postDate);
                if (!downloaded.HasValue) continue;
                if (!mediaFiles.Contains(downloaded.Value.RelativePath))
                    mediaFiles.Add(downloaded.Value.RelativePath);

                // Die umschließende Figure (wp-block-video) wird mit ersetzt, ihre Unterschrift übernommen
                var figure = video.Ancestors("figure").FirstOrDefault();
                bool figureOnlyHoldsVideo = figure != null && figure.SelectSingleNode(".//img") == null && figure.SelectNodes(".//video")?.Count == 1;
                string caption = figureOnlyHoldsVideo ? figure!.SelectSingleNode(".//figcaption")?.InnerHtml.Trim() ?? "" : "";

                var card = doc.CreateElement("figure");
                card.SetAttributeValue("class", "kg-card kg-video-card kg-width-regular" + (caption.Length > 0 ? " kg-card-hascaption" : ""));
                var container = doc.CreateElement("div");
                container.SetAttributeValue("class", "kg-video-container");
                var newVideo = doc.CreateElement("video");
                newVideo.SetAttributeValue("src", MediaManager.GhostMediaPrefix + downloaded.Value.RelativePath);
                newVideo.SetAttributeValue("playsinline", "");
                newVideo.SetAttributeValue("preload", "metadata");
                container.AppendChild(newVideo);

                // Ghost braucht Bildgröße und Dauer für die Darstellung der Karte
                var info = MediaManager.ProbeMp4(downloaded.Value.LocalPath);
                if (info.HasValue)
                {
                    newVideo.SetAttributeValue("width", info.Value.Width.ToString());
                    newVideo.SetAttributeValue("height", info.Value.Height.ToString());
                    int seconds = (int)Math.Round(info.Value.DurationSeconds);
                    var duration = doc.CreateElement("div");
                    duration.SetAttributeValue("class", "kg-video-duration");
                    duration.InnerHtml = $"{seconds / 60}:{seconds % 60:00}";
                    container.AppendChild(duration);
                }
                else
                {
                    Console.WriteLine($"   [Warnung] Bildgröße/Dauer von {Path.GetFileName(downloaded.Value.LocalPath)} nicht lesbar");
                }
                card.AppendChild(container);

                if (caption.Length > 0)
                {
                    var figcaption = doc.CreateElement("figcaption");
                    figcaption.InnerHtml = caption;
                    card.AppendChild(figcaption);
                }

                var target = figureOnlyHoldsVideo ? figure! : video;
                target.ParentNode!.ReplaceChild(card, target);
                changed = true;
            }

            return changed ? doc.DocumentNode.OuterHtml : html;
        }

        internal static bool IsInternalUrl(string url, string wpHost)
        {
            if (string.IsNullOrEmpty(wpHost)) return true;
            try
            {
                var uri = new Uri(url);
                return uri.Host.ToLowerInvariant().EndsWith(wpHost) || wpHost.EndsWith(uri.Host.ToLowerInvariant());
            }
            catch
            {
                return url.StartsWith("/") || url.StartsWith("wp-content");
            }
        }

        /// <summary>
        /// Fragt, welche der früher schon abgerufenen Beiträge erneut abgerufen werden sollen (die lokale Datei wird dabei
        /// überschrieben). Ohne Antwortmöglichkeit (Eingabe geschlossen) wird keiner erneut abgerufen.
        /// </summary>
        private static List<int> AskForDuplicates(List<int> duplicateIds)
        {
            var result = new List<int>();
            if (duplicateIds.Count == 0) return result;

            Console.WriteLine();
            Console.WriteLine($"  {duplicateIds.Count} Beitrag/Beiträge wurden schon früher abgerufen:");
            foreach (int id in duplicateIds.Take(25))
                Console.WriteLine($"    {id}: {DescribeLocal(id)}");
            if (duplicateIds.Count > 25)
                Console.WriteLine($"    … und {duplicateIds.Count - 25} weitere");

            Console.Write("  Erneut abrufen? Die lokale Datei wird dabei überschrieben (a = alle erneut abrufen / e = einzeln fragen / n = keine): ");
            switch (Console.ReadLine()?.Trim().ToLowerInvariant())
            {
                case "a":
                    result.AddRange(duplicateIds);
                    break;
                case "e":
                    foreach (int id in duplicateIds)
                    {
                        Console.Write($"  {id}: {DescribeLocal(id)} – erneut abrufen? (j/n): ");
                        string? answer = Console.ReadLine();
                        if (answer == null) break;
                        if (answer.Trim().Equals("j", StringComparison.OrdinalIgnoreCase)) result.Add(id);
                    }
                    break;
            }
            return result;
        }

        // Titel und Ablageort eines früher abgerufenen Beitrags
        private static string DescribeLocal(int wpId)
        {
            foreach (var (path, state) in new[] { (Path.Combine(GhostPostsDir, $"{wpId}.json"), "offen"), (Path.Combine(GhostPostsDir, "archiv", $"{wpId}.json"), "archiviert") })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    string title = doc.RootElement.TryGetProperty("title", out var t) ? System.Net.WebUtility.HtmlDecode(t.GetString() ?? "") : "";
                    return $"{title} ({state})";
                }
                catch
                {
                    return $"({state}, Datei nicht lesbar)";
                }
            }
            return "(keine lokale Datei – schon in Ghost, früher fehlgeschlagen oder zurückgesetzt)";
        }

        /// <summary>
        /// Slugs aller Beiträge und Seiten der aktiven Ghost-Instanz – nur wenn die Importregel es verlangt und Ghost
        /// eingerichtet ist. null = nicht prüfen (dann wird wie früher alles abgerufen).
        /// </summary>
        private static async Task<HashSet<string>?> LoadGhostSlugsAsync()
        {
            if (!ImportRules.Current.SkipExistingInGhost) return null;
            if (!GhostApi.IsConfigured())
            {
                Console.WriteLine("[Warnung] Ghost ist nicht eingerichtet – bereits importierte Beiträge können nicht erkannt werden, es wird alles abgerufen.");
                return null;
            }
            try
            {
                var slugs = await GhostApi.BrowseAllSlugsAsync();
                Console.WriteLine($"In Ghost vorhanden: {slugs.Count} Beiträge/Seiten – diese werden übersprungen (Importregel, abschaltbar).");
                return slugs;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Warnung] Ghost-Inhalte konnten nicht geladen werden ({ex.Message}) – es wird alles abgerufen.");
                return null;
            }
        }

        private static void MarkProcessed(int wpId, string? wpSlug = null)
        {
            ProcessedPosts.Add(wpId);
            SaveProcessedPosts(wpId, wpSlug);
        }

        private static void LoadProcessedPosts()
        {
            if (!File.Exists(ProcessedPostsPath)) return;
            try
            {
                var lines = File.ReadAllLines(ProcessedPostsPath);
                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith("wp_id")) continue;
                    var parts = line.Split(',');
                    if (parts.Length >= 1 && int.TryParse(parts[0].Trim(), out int postId))
                        ProcessedPosts.Add(postId);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Fehler beim Laden der abgefragten Posts: {ex.Message}");
            }
        }

        /// <summary>WordPress-ID → WordPress-Slug aus der Liste der abgefragten Beiträge (für die Statistik).</summary>
        public static Dictionary<int, string> GetProcessedSlugs()
        {
            var result = new Dictionary<int, string>();
            if (!File.Exists(ProcessedPostsPath)) return result;
            foreach (var line in File.ReadAllLines(ProcessedPostsPath))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("wp_id")) continue;
                var parts = line.Split(',');
                // Spätere Einträge (erneut abgerufen) überschreiben frühere; ein leerer Slug ersetzt keinen bekannten
                if (int.TryParse(parts[0].Trim(), out int id) && (parts.Length > 1 && parts[1].Trim().Length > 0 || !result.ContainsKey(id)))
                    result[id] = parts.Length > 1 ? parts[1].Trim() : "";
            }
            return result;
        }

        private static void SaveProcessedPosts(int wpId, string? wpSlug)
        {
            string entry = $"{wpId},{wpSlug ?? ""}";
            using var writer = File.AppendText(ProcessedPostsPath);
            writer.WriteLine(entry);
        }
    }
}