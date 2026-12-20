using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

/// <summary>Ergebnis des Tauschens; Hinweise z. B. zu abweichendem Dateiformat.</summary>
public record ImageReplaceResult(bool Success, string? Error, int VariantsRemoved, bool OriginalReplaced, List<string> Notes);

public class ImageReplacementService
{
    private readonly ImageDeletionService _deletion;
    private readonly ILogger<ImageReplacementService> _logger;

    public ImageReplacementService(ImageDeletionService deletion, ILogger<ImageReplacementService> logger)
    {
        _deletion = deletion;
        _logger = logger;
    }

    /// <summary>
    /// Überschreibt die Bilddatei unter gleichem Namen – Beiträge zeigen danach ohne Änderung das neue Bild.
    /// Ghost erzeugt die Größenvarianten (size/w600/…) aus dem unverkleinerten Original "name_o.ext" und legt sie
    /// auf der Platte ab: Das Original wird daher mit ersetzt und die Varianten gelöscht, damit Ghost sie neu erzeugt.
    /// Von Haupt- und Originaldatei bleibt je eine Sicherung ".backup".
    /// </summary>
    public async Task<ImageReplaceResult> ReplaceImageAsync(GhostImage oldImage, byte[] newImage, string newFileName)
    {
        _logger.LogInformation("Ersetze Bild {OldFile} durch {NewFile}", oldImage.FileName, newFileName);
        var notes = new List<string>();

        if (!File.Exists(oldImage.FilePath))
        {
            _logger.LogError("Alte Bilddatei nicht gefunden: {Path}", oldImage.FilePath);
            return new(false, $"Bilddatei nicht gefunden: {oldImage.FilePath}", 0, false, notes);
        }

        var newFormat = DetectFormat(newImage);
        if (newFormat == null)
            return new(false, "Die gewählte Datei ist kein unterstütztes Bild (JPEG, PNG, GIF, WebP, SVG).", 0, false, notes);

        var oldFormat = FormatOfExtension(Path.GetExtension(oldImage.FilePath));
        if (oldFormat != null && oldFormat != newFormat)
            notes.Add($"Das neue Bild ist {newFormat}, die Datei heißt aber weiter „{oldImage.FileName}“ ({oldFormat}). Browser zeigen es trotzdem an.");

        var originalPath = OriginalPathOf(oldImage.FilePath);
        var replaceOriginal = originalPath != null && File.Exists(originalPath);

        try
        {
            await WriteWithBackupAsync(oldImage.FilePath, newImage);
            if (replaceOriginal)
                await WriteWithBackupAsync(originalPath!, newImage);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler beim Ersetzen des Bildes {File}", oldImage.FileName);
            var reason = ex is UnauthorizedAccessException
                ? "keine Schreibrechte im Bildordner (Rechte des Dienstes prüfen)"
                : ex.Message;
            return new(false, $"Bild konnte nicht ersetzt werden: {reason}", 0, false, notes);
        }

        var removed = _deletion.DeleteSizeVariants(oldImage);
        _logger.LogInformation("Bild ersetzt: {OldFile} durch {NewFile} (Original {Original}, {Variants} Größenvarianten gelöscht)",
            oldImage.FileName, newFileName, replaceOriginal ? "ersetzt" : "nicht vorhanden", removed);
        return new(true, null, removed, replaceOriginal, notes);
    }

    // Erst Sicherung, dann über eine temporäre Datei schreiben – bricht etwas ab, bleibt die alte Datei ganz
    private static async Task WriteWithBackupAsync(string path, byte[] data)
    {
        File.Copy(path, path + ".backup", overwrite: true);
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, data);
        File.Move(temp, path, overwrite: true);
    }

    // "…/bild.jpg" -> "…/bild_o.jpg"; null, wenn es selbst schon das Original ist
    private static string? OriginalPathOf(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.EndsWith("_o", StringComparison.Ordinal)) return null;
        return Path.Combine(Path.GetDirectoryName(path) ?? "", name + "_o" + Path.GetExtension(path));
    }

    private static string? DetectFormat(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "JPEG";
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return "PNG";
        if (data.Length >= 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F') return "GIF";
        if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
            && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P') return "WebP";
        var head = System.Text.Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 512));
        if (head.Contains("<svg", StringComparison.OrdinalIgnoreCase)) return "SVG";
        return null;
    }

    private static string? FormatOfExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "JPEG",
        ".png" => "PNG",
        ".gif" => "GIF",
        ".webp" => "WebP",
        ".svg" => "SVG",
        _ => null
    };

    public bool RestoreBackup(GhostImage image)
    {
        try
        {
            var backupPath = image.FilePath + ".backup";
            if (!File.Exists(backupPath))
                return false;

            File.Copy(backupPath, image.FilePath, overwrite: true);
            var originalPath = OriginalPathOf(image.FilePath);
            if (originalPath != null && File.Exists(originalPath + ".backup"))
                File.Copy(originalPath + ".backup", originalPath, overwrite: true);
            _deletion.DeleteSizeVariants(image);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler beim Wiederherstellen des Backups für {File}", image.FileName);
            return false;
        }
    }
}
