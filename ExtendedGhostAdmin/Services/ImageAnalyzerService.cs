using System.Text.RegularExpressions;
using ExtendedGhostAdmin.Data;
using ExtendedGhostAdmin.Models;
using HtmlAgilityPack;

namespace ExtendedGhostAdmin.Services;

public class ImageAnalyzerService
{
    private readonly GhostApiService _ghostApiService;
    private readonly ExifService _exifService;
    private readonly ImageDatabaseService _dbService;
    private readonly ILogger<ImageAnalyzerService> _logger;

    public ImageAnalyzerService(
        GhostApiService ghostApiService,
        ExifService exifService,
        ImageDatabaseService dbService,
        ILogger<ImageAnalyzerService> logger)
    {
        _ghostApiService = ghostApiService;
        _exifService = exifService;
        _dbService = dbService;
        _logger = logger;
    }

    // Hinweis der letzten Synchronisation (z.B. Bildordner passt nicht zur Ghost-Instanz)
    public string? LastWarning { get; private set; }

    // Findet Bildpfade der aktuellen Instanz unterhalb von /content/images/ in HTML, Lexical-JSON und API-Feldern.
    // Wird je Analyse für die Adressen der Instanz gebaut (siehe BuildContentImageRegex).
    private Regex _contentImageRegex = BuildContentImageRegex([]);

    /// <summary>
    /// Nur Bilder dieser Instanz: absolute Adressen mit ihrem Host (http/https, mit oder ohne www, auch JSON-escaped
    /// "https:\/\/…"), __GHOST_URL__ und relative Pfade "/content/images/…". Derselbe Pfad auf einer fremden Website
    /// zählt als externes Bild. Größen-Varianten (size/w600/…, size/w600/format/webp/…) werden auf das Ursprungsbild zurückgeführt.
    /// </summary>
    private static Regex BuildContentImageRegex(IEnumerable<string> siteUrls)
    {
        const string slash = @"\\?/";
        var prefixes = new List<string> { "__GHOST_URL__" };
        foreach (var siteUrl in siteUrls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri))
                continue;
            var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
            var subPath = string.Concat(uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => slash + Regex.Escape(p)));
            prefixes.Add($@"(?:https?:)?{slash}{slash}(?:www\.)?{Regex.Escape(host)}(?::\d+)?{subPath}");
        }
        // Relativ: "/content/images/…" ohne vorangehenden Host
        prefixes.Add(@"(?<![\w.\-:/\\])");

        return new Regex(
            $@"(?:{string.Join("|", prefixes)}){slash}content{slash}images{slash}(?:size{slash}w\d+{slash}(?:format{slash}\w+{slash})?)?(?<path>[^""'\s\\()<>?#,]+(?:{slash}[^""'\s\\()<>?#,]+)*)",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Gleicht Ghost (Posts, Seiten, Tags, Benutzer, Website) und den Bildordner ab und schreibt das Ergebnis
    /// in die Datenbank. Die Bildliste wird danach seitenweise aus der Datenbank gelesen.
    /// </summary>
    public async Task<SyncResult> SyncInstanceAsync(GhostInstance instance)
    {
        LastWarning = null;
        _logger.LogInformation("Starte Synchronisation für Instanz {InstanceName} ({Url}), Ordner: {Folder}", instance.Name, instance.Url, instance.ImageFolderPath);

        // Fehlt der Ordner oder darf der Dienst ihn nicht lesen? Dann nichts löschen, sonst gingen alle Zeilen verloren
        if (FolderDiagnostics.Check(instance.ImageFolderPath) is { } folderProblem)
        {
            _logger.LogError("Bildordner nicht erreichbar: {Problem}", folderProblem);
            LastWarning = folderProblem;
            return new SyncResult(0, 0);
        }

        // 1.+2. Bild-Referenzen aus Ghost sammeln
        var imageReferences = await CollectImageReferencesAsync(instance);

        // 3. Lokale Dateien scannen
        var localFiles = ScanLocalImageFiles(instance.ImageFolderPath);
        _logger.LogInformation("{Count} lokale Bilddateien gefunden", localFiles.Count);

        var localPaths = localFiles
            .Select(f => GetRelativePath(instance.ImageFolderPath, f.FullName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var ghostReferenceCount = imageReferences.Keys.Count(k => !IsExternalUrl(k));
        if (ghostReferenceCount > 0 && localFiles.Count > 0 && !imageReferences.Keys.Any(localPaths.Contains))
        {
            LastWarning = $"Keines der {ghostReferenceCount} in Ghost verwendeten Bilder liegt im Ordner {instance.ImageFolderPath}. " +
                          "Der Ordner ist vermutlich nicht (mehr) der content/images-Ordner dieser Ghost-Instanz – alle lokalen Dateien erscheinen deshalb als verwaist.";
            _logger.LogWarning("{Warning}", LastWarning);
        }

        // 4. Zeilen für die Datenbank erstellen
        var rows = new List<ManagedImage>(localFiles.Count + imageReferences.Count);
        foreach (var file in localFiles)
        {
            var absoluteUrl = ConvertLocalPathToUrl(instance, file.FullName);
            var relativePath = GetRelativePath(instance.ImageFolderPath, file.FullName);
            imageReferences.TryGetValue(relativePath, out var refs);

            var image = new GhostImage
            {
                FilePath = file.FullName,
                FileName = file.Name,
                RelativePath = relativePath,
                Url = absoluteUrl,
                FileSize = file.Length,
                LastModified = file.LastWriteTime,
                UsedInPosts = refs ?? new List<PostReference>(),
                IsOrphaned = refs == null
            };

            // "bild_o.jpg" ist Ghosts Originalkopie von "bild.jpg": zählt als verwendet, solange das Bild verwendet wird
            var basePath = GetOriginalBasePath(relativePath);
            if (refs == null && basePath != null && localPaths.Contains(basePath))
            {
                image.IsOriginal = true;
                image.OriginalOf = Path.GetFileName(basePath);
                image.IsOrphaned = !imageReferences.ContainsKey(basePath);
            }

            GetImageDimensions(image);

            ExifData? exifData = null;
            if (!file.Extension.Equals(".svg", StringComparison.OrdinalIgnoreCase))
                exifData = _exifService.ExtractExifData(file.FullName);

            rows.Add(ToManagedImage(instance.Id, image, exifData));
        }

        // Auch URLs aus Posts, die lokal nicht existieren: fremde Bilder (extern) oder eigene Bilder ohne Datei (fehlend)
        foreach (var key in imageReferences.Keys)
        {
            if (localPaths.Contains(key))
                continue;

            var isExternal = IsExternalUrl(key);
            var url = isExternal ? key : $"{instance.Url.TrimEnd('/')}/content/images/{key}";

            var externalImage = new GhostImage
            {
                Url = url,
                FileName = isExternal ? ExternalFileName(url) : Path.GetFileName(key),
                RelativePath = isExternal ? url : key,
                // Externe Bilder haben keine Datei dieser Instanz
                FilePath = isExternal ? "" : ConvertUrlToLocalPath(instance, url),
                UsedInPosts = imageReferences[key],
                IsOrphaned = false,
                IsExternal = isExternal,
                IsMissing = !isExternal
            };

            rows.Add(ToManagedImage(instance.Id, externalImage, null));
        }

        // 5. In die Datenbank schreiben (ersetzt den Bestand der Instanz)
        await _dbService.ReplaceInstanceImagesAsync(instance.Id, rows);

        var orphanedCount = rows.Count(r => r.IsOrphaned);
        _logger.LogInformation("Synchronisation abgeschlossen: {Total} Bilder, {Orphaned} verwaist", rows.Count, orphanedCount);

        return new SyncResult(rows.Count, orphanedCount);
    }

    /// <summary>
    /// Aktualisiert Datei-Metadaten (Größe, Maße, EXIF) eines einzelnen Bildes nach dem Tauschen,
    /// ohne die ganze Instanz neu zu synchronisieren.
    /// </summary>
    public async Task RefreshFileAsync(GhostInstance instance, string filePath)
    {
        var file = new FileInfo(filePath);
        if (!file.Exists)
            return;

        var image = new GhostImage
        {
            FilePath = file.FullName,
            Url = ConvertLocalPathToUrl(instance, file.FullName)
        };
        GetImageDimensions(image);

        ExifData? exifData = null;
        if (!file.Extension.Equals(".svg", StringComparison.OrdinalIgnoreCase))
            exifData = _exifService.ExtractExifData(file.FullName);

        await _dbService.UpdateFileInfoAsync(instance.Id, image.Url, file.Length, image.Width, image.Height, file.LastWriteTime, exifData);
    }

    private static ManagedImage ToManagedImage(string instanceId, GhostImage image, ExifData? exif)
    {
        var row = new ManagedImage
        {
            GhostInstanceId = instanceId,
            GhostImageUrl = image.Url,
            RelativePath = image.RelativePath,
            FileName = image.FileName,
            FilePath = image.FilePath,
            FileSize = image.FileSize,
            Width = image.Width,
            Height = image.Height,
            FileModifiedDate = image.LastModified,
            IsOrphaned = image.IsOrphaned,
            IsOriginal = image.IsOriginal,
            OriginalOf = image.OriginalOf,
            IsExternal = image.IsExternal,
            IsMissing = image.IsMissing,
            HasFeatureUse = image.UsedInPosts.Any(r => r.IsFeatureImage),
            HasContentUse = image.UsedInPosts.Any(r => r.IsInContent),
            HasTagUse = image.UsedInPosts.Any(r => r.SourceType == "Tag"),
            UsagesJson = ImageDatabaseService.SerializeUsages(image.UsedInPosts)
        };

        if (exif != null)
        {
            row.CameraMake = exif.CameraMake;
            row.CameraModel = exif.CameraModel;
            row.Lens = exif.Lens;
            row.Aperture = exif.Aperture;
            row.ShutterSpeed = exif.ShutterSpeed;
            row.Iso = exif.Iso;
            row.FocalLength = exif.FocalLength;
            row.CaptureDate = exif.CaptureDate;
        }

        return row;
    }

    /// <summary>
    /// Sammelt alle Bild-Referenzen aus Ghost. Schlüssel: relativer Pfad unter content/images (Ghost-Bilder)
    /// bzw. die vollständige URL (externe Bilder).
    /// </summary>
    private async Task<Dictionary<string, List<PostReference>>> CollectImageReferencesAsync(GhostInstance instance)
    {
        var imageReferences = new Dictionary<string, List<PostReference>>(StringComparer.OrdinalIgnoreCase);

        // Eigene Bilder an der konfigurierten Adresse und an der in Ghost eingestellten Website-Adresse erkennen
        var siteUrl = await _ghostApiService.GetSiteUrlAsync(instance);
        _contentImageRegex = BuildContentImageRegex(new[] { instance.Url, siteUrl ?? "" }.Where(u => u.Length > 0));

        PostReference GetReference(string key, string sourceType, string id, string title, string slug)
        {
            if (!imageReferences.TryGetValue(key, out var list))
                imageReferences[key] = list = new List<PostReference>();

            var reference = list.FirstOrDefault(r => r.PostId == id && r.SourceType == sourceType);
            if (reference == null)
            {
                reference = new PostReference { PostId = id, Title = title, Slug = slug, SourceType = sourceType };
                list.Add(reference);
            }
            return reference;
        }

        // Immer ALLE Posts und Seiten abrufen – sonst gelten Bilder aus nicht geladenen Posts als verwaist
        var posts = (await _ghostApiService.GetPostsAsync(instance)).Select(p => (Type: "Post", Post: p)).ToList();
        posts.AddRange((await _ghostApiService.GetPostsAsync(instance, resource: "pages")).Select(p => (Type: "Seite", Post: p)));
        _logger.LogInformation("{Count} Posts/Seiten geladen, extrahiere Bild-Referenzen", posts.Count);

        foreach (var (type, post) in posts)
        {
            // Feature Image
            if (!string.IsNullOrEmpty(post.FeatureImage))
                GetReference(GetReferenceKey(post.FeatureImage), type, post.Id, post.Title, post.Slug).IsFeatureImage = true;

            // Ghost-Bilder im Inhalt: HTML (src, srcset, Hintergrundbilder), Lexical (Galerien, Karten), og/twitter
            foreach (var path in ExtractContentImagePaths($"{post.Html}\n{post.Lexical}\n{post.OtherImageFields}"))
                GetReference(path, type, post.Id, post.Title, post.Slug).IsInContent = true;

            // Externe Bilder im HTML
            foreach (var imgUrl in ExtractImageUrls(post.Html))
            {
                if (!_contentImageRegex.IsMatch(imgUrl))
                    GetReference(imgUrl, type, post.Id, post.Title, post.Slug).IsInContent = true;
            }
        }

        // Tags (Bild, og/twitter-Bild), Benutzer und Website-Einstellungen (Logo, Icon, Cover ...)
        foreach (var (type, label, json) in await _ghostApiService.GetOtherImageSourcesAsync(instance))
        {
            foreach (var path in ExtractContentImagePaths(json))
                GetReference(path, type, $"{type}:{label}", label, "");
        }

        return imageReferences;
    }

    /// <summary>
    /// Bilder zur Auswahl (z.B. für Tag-Bilder): alle in Ghost verwendeten Ghost-Bilder plus lokale Dateien
    /// des Bildordners (ohne _o-Originale). Ohne EXIF-Auswertung und DB-Abgleich, daher schnell.
    /// </summary>
    public async Task<List<GhostImage>> GetSelectableImagesAsync(GhostInstance instance)
    {
        var references = await CollectImageReferencesAsync(instance);
        var baseUrl = $"{instance.Url.TrimEnd('/')}/content/images/";
        var images = new Dictionary<string, GhostImage>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, refs) in references.Where(r => !IsExternalUrl(r.Key)))
        {
            images[key] = new GhostImage
            {
                Url = baseUrl + key,
                FileName = Path.GetFileName(key),
                RelativePath = key,
                UsedInPosts = refs,
                IsOrphaned = false
            };
        }

        if (Directory.Exists(instance.ImageFolderPath))
        {
            foreach (var file in ScanLocalImageFiles(instance.ImageFolderPath))
            {
                var relativePath = GetRelativePath(instance.ImageFolderPath, file.FullName);
                var basePath = GetOriginalBasePath(relativePath);
                if (images.ContainsKey(relativePath) || (basePath != null && File.Exists(Path.Combine(instance.ImageFolderPath, basePath))))
                    continue;

                images[relativePath] = new GhostImage
                {
                    Url = baseUrl + relativePath,
                    FileName = file.Name,
                    RelativePath = relativePath,
                    FilePath = file.FullName,
                    FileSize = file.Length,
                    LastModified = file.LastWriteTime
                };
            }
        }

        return images.Values.OrderByDescending(i => i.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<FileInfo> ScanLocalImageFiles(string folderPath)
    {
        var files = new List<FileInfo>();
        var extensions = new[] { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".svg" };

        if (!Directory.Exists(folderPath))
            return files;

        foreach (var ext in extensions)
        {
            files.AddRange(new DirectoryInfo(folderPath)
                .EnumerateFiles($"*{ext}", SearchOption.AllDirectories));
        }

        var excludedDirs = Path.Combine(folderPath, "size");
        return files.Where(f => f.DirectoryName.StartsWith(excludedDirs) == false).OrderBy(f => f.FullName).ToList();
    }

    private List<string> ExtractImageUrls(string html)
    {
        var urls = new List<string>();
        try
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var imgTags = doc.DocumentNode.SelectNodes("//img[@src]");
            if (imgTags != null)
            {
                foreach (var img in imgTags)
                {
                    var src = img.GetAttributeValue("src", "").Trim();
                    if (!string.IsNullOrEmpty(src))
                        urls.Add(src);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler beim Parsen von HTML nach Bild-URLs");
        }

        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<string> ExtractContentImagePaths(string text)
    {
        return _contentImageRegex.Matches(text)
            .Select(m => Uri.UnescapeDataString(m.Groups["path"].Value.Replace("\\/", "/")))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Ghost-Bild -> relativer Pfad, alles andere -> URL unverändert
    private string GetReferenceKey(string url)
    {
        return ExtractContentImagePaths(url).FirstOrDefault() ?? url;
    }

    private static string ExternalFileName(string url)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return "eingebettetes Bild (data:)";
        return Uri.TryCreate(url.StartsWith("//") ? "https:" + url : url, UriKind.Absolute, out var uri)
            ? Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath)) is { Length: > 0 } name ? name : uri.Host
            : Path.GetFileName(url);
    }

    private static bool IsExternalUrl(string key)
    {
        return key.Contains("://") || key.StartsWith("//") || key.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
    }

    // "2026/09/bild_o.jpg" -> "2026/09/bild.jpg"; null, wenn der Name nicht auf _o endet
    private static string? GetOriginalBasePath(string relativePath)
    {
        var extension = Path.GetExtension(relativePath);
        var withoutExtension = relativePath[..^extension.Length];
        return withoutExtension.EndsWith("_o", StringComparison.OrdinalIgnoreCase)
            ? withoutExtension[..^2] + extension
            : null;
    }

    private string ConvertLocalPathToUrl(GhostInstance instance, string localPath)
    {
        var relativePath = GetRelativePath(instance.ImageFolderPath, localPath);
        return $"{instance.Url.TrimEnd('/')}/content/images/{relativePath.TrimStart('/')}";
    }

    private string ConvertUrlToLocalPath(GhostInstance instance, string url)
    {
        var contentImagesUrl = $"{instance.Url.TrimEnd('/')}/content/images/";
        if (url.StartsWith(contentImagesUrl, StringComparison.OrdinalIgnoreCase))
        {
            var relativePath = url[contentImagesUrl.Length..];
            return Path.Combine(instance.ImageFolderPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        }
        return Path.Combine(instance.ImageFolderPath, Path.GetFileName(url));
    }

    private string GetRelativePath(string basePath, string targetPath)
    {
        if (!basePath.EndsWith(Path.DirectorySeparatorChar) && !basePath.EndsWith(Path.AltDirectorySeparatorChar))
            basePath += Path.DirectorySeparatorChar;

        var baseUri = new Uri(basePath);
        var targetUri = new Uri(targetPath);
        var relativeUri = baseUri.MakeRelativeUri(targetUri);
        return Uri.UnescapeDataString(relativeUri.ToString());
    }

    private void GetImageDimensions(GhostImage image)
    {
        if (image.FilePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            using var fs = File.OpenRead(image.FilePath);
            var (width, height) = ImageDimensionReader.Read(fs);
            image.Width = width;
            image.Height = height;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Konnte Bilddimensionen nicht ermitteln für {File}", image.FilePath);
        }
    }
}
