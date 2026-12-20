using wp2ghost;

namespace WpImportCore;

/// <summary>
/// Der WP-Import aus Sicht der Oberfläche. Zwei Umsetzungen: <see cref="LocalWpImport"/> arbeitet im selben
/// Prozess, die Web-App auf dem VPS spricht über den Agenten am PC (dort liegen WP-JSON und Bilder).
/// </summary>
public interface IWpImport
{
    /// <summary>False, solange kein Import erreichbar ist (z. B. Agent am PC nicht verbunden).</summary>
    bool IsAvailable { get; }
    string? UnavailableReason { get; }

    /// <summary>Aktueller Zustand (Einstellungen, laufender Ablauf, offene Rückfrage).</summary>
    ImportState State { get; }

    /// <summary>Protokollzeilen plus die gerade angefangene Zeile.</summary>
    List<string> GetLines(int last = 400);

    /// <summary>Zustand oder Protokoll haben sich geändert (gebündelt).</summary>
    event Action? Changed;

    Task<ImportCommandResult> ExecuteAsync(ImportCommand command, CancellationToken cancellationToken = default);
}

/// <summary>Zustand des Imports – ohne Protokoll und ohne Post-Liste (die werden getrennt geholt).</summary>
public class ImportState
{
    public string DataDir { get; set; } = "";
    public string MachineName { get; set; } = "";
    public bool IsBusy { get; set; }
    public string? CurrentTask { get; set; }
    public string? Prompt { get; set; }
    public LinkQuestionInfo? Link { get; set; }

    public string WpBaseUrl { get; set; } = "";
    /// <summary>Ob ein WordPress-Export-Schlüssel (für geschützte Inhalte) gesetzt ist – der Schlüssel selbst bleibt am PC.</summary>
    public bool HasWpExportKey { get; set; }
    public int MaxPosts { get; set; } = -1;
    public string OutputZipPath { get; set; } = "";
    public List<GhostTargetInfo> GhostTargets { get; set; } = new();
    public int ActiveGhost { get; set; }
    public bool GhostConfigured { get; set; }
    public DateTime? GhostCheckedAt { get; set; }

    /// <summary>Steigt, wenn sich die Post-Liste geändert haben kann – die Oberfläche lädt sie dann neu.</summary>
    public int CatalogVersion { get; set; }

    public string ActiveGhostLabel => ActiveGhost >= 0 && ActiveGhost < GhostTargets.Count ? GhostTargets[ActiveGhost].Label : "Ghost";
}

/// <summary>Eine Ghost-Instanz des Imports. Der API-Schlüssel verlässt den PC nie, nur ob einer gesetzt ist.</summary>
public class GhostTargetInfo
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Label { get; set; } = "";
    public bool HasKey { get; set; }
    /// <summary>Kurzer Fingerabdruck (Hash) des Admin-API-Schlüssels – zum Vergleich mit dem Web-Admin, der Schlüssel selbst bleibt am PC.</summary>
    public string KeyFingerprint { get; set; } = "";
    public bool IsConfigured { get; set; }
}

/// <summary>Offene Rückfrage zu einem toten Link (für den Such-Assistenten).</summary>
public record LinkQuestionInfo(string Text, string Href, string Reason);

/// <summary>Was der Agent an die Web-App schickt: Zustand plus neue Protokollzeilen seit dem letzten Mal.</summary>
public class ImportUpdate
{
    public ImportState State { get; set; } = new();
    public LogDelta Log { get; set; } = new();
}

public class LogDelta
{
    /// <summary>Wechselt beim Leeren des Protokolls.</summary>
    public int Epoch { get; set; }
    /// <summary>Anzahl aller bisher fertigen Zeilen dieser Epoche.</summary>
    public long Total { get; set; }
    /// <summary>True: <see cref="Lines"/> ersetzt das bisherige Protokoll, sonst wird angehängt.</summary>
    public bool Reset { get; set; }
    public List<string> Lines { get; set; } = new();
    /// <summary>Angefangene Zeile (ohne offene Rückfrage), sonst leer.</summary>
    public string Current { get; set; } = "";
}

public static class ImportCommandKind
{
    public const string Fetch = "Fetch";
    public const string Send = "Send";
    public const string Check = "Check";
    public const string Compare = "Compare";
    public const string ResetProcessed = "ResetProcessed";
    public const string Answer = "Answer";
    public const string AnswerMany = "AnswerMany";
    public const string Cancel = "Cancel";
    public const string ClearLog = "ClearLog";
    public const string SwitchGhost = "SwitchGhost";
    public const string SaveSettings = "SaveSettings";
    public const string LoadRows = "LoadRows";
    public const string Archive = "Archive";
    public const string Restore = "Restore";
    public const string LoadRules = "LoadRules";
    public const string SaveRules = "SaveRules";
    public const string SaveLinkDecision = "SaveLinkDecision";
    public const string DeleteLinkDecision = "DeleteLinkDecision";
    public const string SaveSlugAssignment = "SaveSlugAssignment";
    public const string DeleteSlugAssignment = "DeleteSlugAssignment";
    public const string LoadCategories = "LoadCategories";
    public const string SyncGhostTarget = "SyncGhostTarget";
    public const string LoadStatistics = "LoadStatistics";
}

/// <summary>Ein Befehl der Oberfläche an den Import.</summary>
public class ImportCommand
{
    public string Kind { get; set; } = "";
    public List<int> WpIds { get; set; } = new();
    public List<string> Texts { get; set; } = new();
    public int Index { get; set; }
    public ImportSettingsUpdate? Settings { get; set; }
    public ImportRules? Rules { get; set; }
    public LinkDecision? LinkDecision { get; set; }
    public SlugAssignmentInfo? SlugAssignment { get; set; }
    /// <summary>Abruf: nur Beiträge dieser WordPress-Kategorien (leer = alle Beiträge und Seiten).</summary>
    public List<WpCategoryEntry> Categories { get; set; } = new();
    /// <summary>Zugangsdaten einer Ghost-Instanz aus dem Web-Admin für einen Platz im WP-Import.</summary>
    public GhostTargetSync? GhostTarget { get; set; }

    public static ImportCommand Of(string kind) => new() { Kind = kind };
    public static ImportCommand Fetch(IEnumerable<WpCategoryEntry> categories) => new() { Kind = ImportCommandKind.Fetch, Categories = categories.ToList() };
    public static ImportCommand ForPosts(string kind, IEnumerable<int> wpIds) => new() { Kind = kind, WpIds = wpIds.ToList() };
    public static ImportCommand Answer(params string[] texts) => new() { Kind = texts.Length == 1 ? ImportCommandKind.Answer : ImportCommandKind.AnswerMany, Texts = texts.ToList() };
    public static ImportCommand SwitchGhost(int index) => new() { Kind = ImportCommandKind.SwitchGhost, Index = index };
    public static ImportCommand SaveSettings(ImportSettingsUpdate settings) => new() { Kind = ImportCommandKind.SaveSettings, Settings = settings };
    public static ImportCommand SaveRules(ImportRules rules) => new() { Kind = ImportCommandKind.SaveRules, Rules = rules };
    public static ImportCommand SyncGhost(GhostTargetSync target) => new() { Kind = ImportCommandKind.SyncGhostTarget, GhostTarget = target };
    public static ImportCommand ForLinkDecision(string kind, LinkDecision decision) => new() { Kind = kind, LinkDecision = decision };
    public static ImportCommand ForSlugAssignment(string kind, SlugAssignmentInfo assignment) => new() { Kind = kind, SlugAssignment = assignment };
}

public class ImportSettingsUpdate
{
    public string WpBaseUrl { get; set; } = "";
    /// <summary>WordPress-Export-Schlüssel; leer = gespeicherten behalten.</summary>
    public string WpExportKey { get; set; } = "";
    public int MaxPosts { get; set; } = -1;
    public string OutputZipPath { get; set; } = "";
    public List<GhostTargetUpdate> GhostTargets { get; set; } = new();
}

public class GhostTargetUpdate
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>Leer = gespeicherten Schlüssel behalten.</summary>
    public string AdminKey { get; set; } = "";
}

public class ImportCommandResult
{
    public bool Accepted { get; set; } = true;
    public string? Error { get; set; }
    public int Count { get; set; }
    public List<PostRow>? Rows { get; set; }
    public ImportRules? Rules { get; set; }
    public List<LinkDecision>? LinkDecisions { get; set; }
    public List<SlugAssignmentInfo>? SlugAssignments { get; set; }
    public List<WpCategoryEntry>? Categories { get; set; }
    public ImportStatisticsResult? Statistics { get; set; }

    public static ImportCommandResult Ok(int count = 0) => new() { Count = count };
    public static ImportCommandResult Fail(string error) => new() { Accepted = false, Error = error };
}

/// <summary>
/// Zuordnung eines Ghost-Posts (Slug) zu einem WordPress-Beitrag – gilt für die aktive Ghost-Instanz.
/// WpId 0 = diesen Ghost-Post beim Abgleich ignorieren.
/// </summary>
public class SlugAssignmentInfo
{
    public string GhostSlug { get; set; } = "";
    public int WpId { get; set; }
    /// <summary>Titel des WordPress-Beitrags, falls er abgerufen ist (nur zur Anzeige).</summary>
    public string? WpTitle { get; set; }
}

/// <summary>Ghost-Zugangsdaten aus dem Web-Admin, die in einen der beiden Plätze des WP-Imports übernommen werden.</summary>
public class GhostTargetSync
{
    /// <summary>Platz im WP-Import (0 = Ghost-Instanz 1, 1 = Ghost-Instanz 2).</summary>
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string AdminApiKey { get; set; } = "";
    public string ContentApiKey { get; set; } = "";
}

/// <summary>Fingerabdruck eines API-Schlüssels: genug zum Vergleichen, ohne den Schlüssel preiszugeben.</summary>
public static class KeyFingerprint
{
    public static string Of(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key.Trim()));
        return Convert.ToHexString(hash)[..12];
    }

    /// <summary>Adressen gleich behandeln, egal ob mit / am Ende oder anderer Groß-/Kleinschreibung.</summary>
    public static bool SameUrl(string? a, string? b) =>
        string.Equals((a ?? "").Trim().TrimEnd('/'), (b ?? "").Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
