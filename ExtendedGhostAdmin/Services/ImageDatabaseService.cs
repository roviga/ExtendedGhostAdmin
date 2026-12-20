using System.Text.Encodings.Web;
using System.Text.Json;
using ExtendedGhostAdmin.Data;
using ExtendedGhostAdmin.Models;
using Microsoft.EntityFrameworkCore;

namespace ExtendedGhostAdmin.Services;

public class ImageDatabaseService
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<ImageDatabaseService> _logger;

    public ImageDatabaseService(AppDbContext dbContext, ILogger<ImageDatabaseService> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task<ManagedImage?> GetByUrlAsync(string ghostImageUrl, string instanceId)
    {
        return await _dbContext.ManagedImages
            .FirstOrDefaultAsync(m => m.GhostImageUrl == ghostImageUrl && m.GhostInstanceId == instanceId);
    }

    public async Task UpdateAuthorAsync(int id, string? authorId, string? authorName)
    {
        var image = await _dbContext.ManagedImages.FindAsync(id);
        if (image == null) return;

        image.AuthorId = authorId;
        image.AuthorName = authorName;
        image.LastUpdated = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();
        _logger.LogInformation("Autor für {FileName} aktualisiert: {AuthorName}", image.FileName, authorName);
    }

    public async Task UpdateThemeAsync(int id, string? theme)
    {
        var image = await _dbContext.ManagedImages.FindAsync(id);
        if (image == null) return;

        image.Theme = theme;
        image.LastUpdated = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();
        _logger.LogInformation("Thema für {FileName} aktualisiert: {Theme}", image.FileName, theme);
    }

    public async Task UpdateCaptureDateAsync(int id, DateTime? captureDate)
    {
        var image = await _dbContext.ManagedImages.FindAsync(id);
        if (image == null) return;

        image.CaptureDate = captureDate;
        image.LastUpdated = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();
        _logger.LogInformation("Aufnahmedatum für {FileName} aktualisiert: {CaptureDate}", image.FileName, captureDate);
    }

    public async Task DeleteAsync(int id)
    {
        var image = await _dbContext.ManagedImages.FindAsync(id);
        if (image == null) return;

        _dbContext.ManagedImages.Remove(image);
        await _dbContext.SaveChangesAsync();
        _logger.LogInformation("ManagedImage gelöscht: {FileName}", image.FileName);
    }

    private static readonly JsonSerializerOptions UsagesOptions = new()
    {
        // Umlaute und Sonderzeichen im Post-Titel nicht als \uXXXX speichern, damit die Titelsuche greift
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Ersetzt den Bestand einer Instanz durch den Stand der Synchronisation.
    // Zeilen, deren Bild nicht mehr vorhanden oder referenziert ist, werden entfernt.
    // Manuell gepflegte Felder (Autor, Thema, Aufnahmedatum, Kategorie) bleiben bei vorhandenen Zeilen erhalten.
    public async Task<int> ReplaceInstanceImagesAsync(string instanceId, IReadOnlyList<ManagedImage> current)
    {
        var existing = await _dbContext.ManagedImages
            .Where(m => m.GhostInstanceId == instanceId)
            .ToListAsync();

        var byUrl = new Dictionary<string, ManagedImage>(StringComparer.Ordinal);
        foreach (var row in existing)
            byUrl.TryAdd(row.GhostImageUrl, row);

        var now = DateTime.UtcNow;
        var keep = new HashSet<ManagedImage>(ReferenceEqualityComparer.Instance);
        foreach (var c in current)
        {
            if (!byUrl.TryGetValue(c.GhostImageUrl, out var row))
            {
                row = new ManagedImage { GhostImageUrl = c.GhostImageUrl, GhostInstanceId = instanceId, FirstSeen = now };
                _dbContext.ManagedImages.Add(row);
                byUrl[c.GhostImageUrl] = row;
            }
            keep.Add(row);

            row.RelativePath = c.RelativePath;
            row.FileName = c.FileName;
            row.FilePath = c.FilePath;
            row.FileSize = c.FileSize;
            row.Width = c.Width;
            row.Height = c.Height;
            row.FileModifiedDate = c.FileModifiedDate;
            row.IsOrphaned = c.IsOrphaned;
            row.IsOriginal = c.IsOriginal;
            row.OriginalOf = c.OriginalOf;
            row.IsExternal = c.IsExternal;
            row.IsMissing = c.IsMissing;
            row.HasFeatureUse = c.HasFeatureUse;
            row.HasContentUse = c.HasContentUse;
            row.HasTagUse = c.HasTagUse;
            row.UsagesJson = c.UsagesJson;
            row.LastUpdated = now;

            // EXIF nur übernehmen, wenn vorhanden
            if (!string.IsNullOrEmpty(c.CameraMake)) row.CameraMake = c.CameraMake;
            if (!string.IsNullOrEmpty(c.CameraModel)) row.CameraModel = c.CameraModel;
            if (!string.IsNullOrEmpty(c.Lens)) row.Lens = c.Lens;
            if (!string.IsNullOrEmpty(c.Aperture)) row.Aperture = c.Aperture;
            if (!string.IsNullOrEmpty(c.ShutterSpeed)) row.ShutterSpeed = c.ShutterSpeed;
            if (!string.IsNullOrEmpty(c.Iso)) row.Iso = c.Iso;
            if (!string.IsNullOrEmpty(c.FocalLength)) row.FocalLength = c.FocalLength;
            if (c.CaptureDate.HasValue) row.CaptureDate = c.CaptureDate;
        }

        var stale = existing.Where(r => !keep.Contains(r)).ToList();
        _dbContext.ManagedImages.RemoveRange(stale);

        await _dbContext.SaveChangesAsync();
        // Nach einer Synchronisation nicht den gesamten Bestand im Change Tracker halten
        _dbContext.ChangeTracker.Clear();
        _logger.LogInformation("Synchronisation gespeichert: {Count} Bilder, {Stale} entfernt", current.Count, stale.Count);
        return current.Count;
    }

    // Aktualisiert die Datei-Metadaten einer einzelnen Zeile (nach dem Tauschen eines Bildes)
    public async Task UpdateFileInfoAsync(string instanceId, string url, long size, int width, int height, DateTime modified, ExifData? exif)
    {
        var row = await _dbContext.ManagedImages
            .FirstOrDefaultAsync(m => m.GhostInstanceId == instanceId && m.GhostImageUrl == url);
        if (row == null) return;

        row.FileSize = size;
        row.Width = width;
        row.Height = height;
        row.FileModifiedDate = modified;
        row.LastUpdated = DateTime.UtcNow;
        if (exif != null)
        {
            row.CameraMake = exif.CameraMake;
            row.CameraModel = exif.CameraModel;
            row.Lens = exif.Lens;
            row.Aperture = exif.Aperture;
            row.ShutterSpeed = exif.ShutterSpeed;
            row.Iso = exif.Iso;
            row.FocalLength = exif.FocalLength;
            if (exif.CaptureDate.HasValue) row.CaptureDate = exif.CaptureDate;
        }
        await _dbContext.SaveChangesAsync();
    }

    // Ob für die Instanz noch nie synchronisiert wurde (Zeilen aus der Zeit vor der Seitenabfrage)
    public Task<bool> NeedsSyncAsync(string instanceId) =>
        _dbContext.ManagedImages.AnyAsync(m => m.GhostInstanceId == instanceId && m.FilePath == null);

    public static string SerializeUsages(List<PostReference> usages) =>
        JsonSerializer.Serialize(usages, UsagesOptions);

    public static GhostImage ToGhostImage(ManagedImage m) => new()
    {
        ManagedImageId = m.Id,
        Url = m.GhostImageUrl,
        FileName = m.FileName,
        RelativePath = m.RelativePath,
        FilePath = m.FilePath ?? "",
        FileSize = m.FileSize,
        LastModified = m.FileModifiedDate,
        Width = m.Width,
        Height = m.Height,
        IsOrphaned = m.IsOrphaned,
        IsOriginal = m.IsOriginal,
        OriginalOf = m.OriginalOf,
        IsExternal = m.IsExternal,
        IsMissing = m.IsMissing,
        UsedInPosts = string.IsNullOrEmpty(m.UsagesJson)
            ? new List<PostReference>()
            : JsonSerializer.Deserialize<List<PostReference>>(m.UsagesJson) ?? new List<PostReference>(),
        AuthorId = m.AuthorId,
        AuthorName = m.AuthorName,
        Theme = m.Theme,
        Category = m.Category,
        CaptureDate = m.CaptureDate,
        CameraMake = m.CameraMake,
        CameraModel = m.CameraModel,
        Lens = m.Lens,
        Aperture = m.Aperture,
        ShutterSpeed = m.ShutterSpeed,
        Iso = m.Iso,
        FocalLength = m.FocalLength
    };

    private IQueryable<ManagedImage> BuildQuery(ImageQuery q)
    {
        var query = _dbContext.ManagedImages.Where(m => m.GhostInstanceId == q.InstanceId);

        query = q.Kind switch
        {
            ImageKind.Orphaned => query.Where(m => m.IsOrphaned),
            ImageKind.Feature => query.Where(m => m.HasFeatureUse),
            ImageKind.Content => query.Where(m => m.HasContentUse),
            ImageKind.Original => query.Where(m => m.IsOriginal),
            ImageKind.Tag => query.Where(m => m.HasTagUse),
            ImageKind.Category => query.Where(m => m.Category != null && m.Category != ""),
            _ => query
        };

        if (!string.IsNullOrWhiteSpace(q.NameSearch))
        {
            var name = q.NameSearch.Trim();
            query = query.Where(m => EF.Functions.Like(m.FileName, $"%{name}%") || EF.Functions.Like(m.RelativePath, $"%{name}%"));
        }

        if (!string.IsNullOrWhiteSpace(q.TitleSearch))
        {
            var title = q.TitleSearch.Trim();
            query = query.Where(m => m.UsagesJson != null && EF.Functions.Like(m.UsagesJson, $"%{title}%"));
        }

        if (!string.IsNullOrWhiteSpace(q.AuthorId))
            query = query.Where(m => m.AuthorId == q.AuthorId);

        if (!string.IsNullOrWhiteSpace(q.Theme))
            query = query.Where(m => m.Theme == q.Theme);

        if (!string.IsNullOrWhiteSpace(q.Category))
            query = query.Where(m => m.Category == q.Category);

        return query;
    }

    public async Task<ImagePage> GetPageAsync(ImageQuery q, int page, int pageSize)
    {
        var query = BuildQuery(q);
        var total = await query.CountAsync();
        var items = await query
            .OrderBy(m => m.RelativePath)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .AsNoTracking()
            .ToListAsync();
        return new ImagePage(items.Select(ToGhostImage).ToList(), total);
    }

    // Alle Treffer (für Export); lädt die Zeilen, nicht die Dateien
    public async Task<List<GhostImage>> GetAllMatchingAsync(ImageQuery q)
    {
        var items = await BuildQuery(q).OrderBy(m => m.RelativePath).AsNoTracking().ToListAsync();
        return items.Select(ToGhostImage).ToList();
    }

    public Task<List<string>> GetMatchingUrlsAsync(ImageQuery q) =>
        BuildQuery(q).Select(m => m.GhostImageUrl).ToListAsync();

    public async Task<List<GhostImage>> GetByUrlsAsync(string instanceId, IReadOnlyCollection<string> urls)
    {
        if (urls.Count == 0) return new List<GhostImage>();
        var items = await _dbContext.ManagedImages
            .Where(m => m.GhostInstanceId == instanceId && urls.Contains(m.GhostImageUrl))
            .AsNoTracking()
            .ToListAsync();
        return items.Select(ToGhostImage).ToList();
    }

    public async Task<ImageCounts> GetCountsAsync(string instanceId)
    {
        var all = _dbContext.ManagedImages.Where(m => m.GhostInstanceId == instanceId);
        return new ImageCounts(
            Total: await all.CountAsync(),
            Orphaned: await all.CountAsync(m => m.IsOrphaned),
            Feature: await all.CountAsync(m => m.HasFeatureUse),
            Content: await all.CountAsync(m => m.HasContentUse),
            Original: await all.CountAsync(m => m.IsOriginal),
            Tag: await all.CountAsync(m => m.HasTagUse),
            Category: await all.CountAsync(m => m.Category != null && m.Category != ""));
    }

    public async Task<List<(string Id, string Name, int Count)>> GetAuthorsAsync(string instanceId)
    {
        var rows = await _dbContext.ManagedImages
            .Where(m => m.GhostInstanceId == instanceId && m.AuthorId != null && m.AuthorId != "")
            .GroupBy(m => m.AuthorId!)
            .Select(g => new { Id = g.Key, Name = g.Max(x => x.AuthorName), Count = g.Count() })
            .OrderBy(x => x.Name)
            .ToListAsync();
        return rows.Select(r => (r.Id, r.Name ?? "Unbekannt", r.Count)).ToList();
    }

    public async Task<List<(string Name, int Count)>> GetThemeCountsAsync(string instanceId)
    {
        var rows = await _dbContext.ManagedImages
            .Where(m => m.GhostInstanceId == instanceId && m.Theme != null && m.Theme != "")
            .GroupBy(m => m.Theme!)
            .Select(g => new { Name = g.Key, Count = g.Count() })
            .OrderBy(x => x.Name)
            .ToListAsync();
        return rows.Select(r => (r.Name, r.Count)).ToList();
    }

    public async Task<List<(string Name, int Count)>> GetCategoryCountsAsync(string instanceId)
    {
        var rows = await _dbContext.ManagedImages
            .Where(m => m.GhostInstanceId == instanceId && m.Category != null && m.Category != "")
            .GroupBy(m => m.Category!)
            .Select(g => new { Name = g.Key, Count = g.Count() })
            .OrderBy(x => x.Name)
            .ToListAsync();
        return rows.Select(r => (r.Name, r.Count)).ToList();
    }
}
