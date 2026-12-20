using System.Text.Json;
using System.Text.Json.Serialization;

namespace wp2ghost
{
    // =============================================================================
    // ImportRules — Regeln für den Import, gespeichert in import_rules.json im Datenordner.
    // Die Standardwerte entsprechen dem bisherigen, fest eingebauten Verhalten; eine fehlende
    // Datei ändert also nichts. Bearbeitet werden sie in der Web-Oberfläche (WP-Import →
    // Importregeln) oder direkt in der Datei.
    // =============================================================================
    public class ImportRules
    {
        public const string StatusDraft = "draft";
        public const string StatusPublished = "published";

        public const string ArchiveAsk = "ask";
        public const string ArchiveAlways = "always";
        public const string ArchiveNever = "never";

        /// <summary>Kategorien, die weder als Tag noch als Schlagwort übernommen werden.</summary>
        [JsonPropertyName("ignored_categories")]
        public List<string> IgnoredCategories { get; set; } = new() { "Allgemein" };

        /// <summary>Status in Ghost: "published" (veröffentlicht, wie bisher) oder "draft" (Entwurf zum Nachbearbeiten).</summary>
        [JsonPropertyName("post_status")]
        public string PostStatus { get; set; } = StatusPublished;

        /// <summary>Bei mehreren Kategorien nach der primären fragen; sonst gilt die erste aus WordPress.</summary>
        [JsonPropertyName("ask_primary_category")]
        public bool AskPrimaryCategory { get; set; } = true;

        /// <summary>Vor jedem Post nach Untertags fragen; sonst gelten <see cref="DefaultSubTags"/>.</summary>
        [JsonPropertyName("ask_sub_tags")]
        public bool AskSubTags { get; set; } = true;

        /// <summary>Untertags ohne Nachfrage (mit Komma getrennt; leer = keine). Nur wenn nicht gefragt wird.</summary>
        [JsonPropertyName("default_sub_tags")]
        public string DefaultSubTags { get; set; } = "";

        /// <summary>WordPress-Kommentare als Block ans Beitragsende hängen.</summary>
        [JsonPropertyName("include_comments")]
        public bool IncludeComments { get; set; } = true;

        /// <summary>WP-Schlagwörter und SEO-Keywords als &lt;meta name="keywords"&gt; setzen.</summary>
        [JsonPropertyName("keywords_as_meta")]
        public bool KeywordsAsMeta { get; set; } = true;

        /// <summary>Links auf eigene WordPress-Beiträge auf die Ghost-Adresse umschreiben.</summary>
        [JsonPropertyName("rewrite_internal_links")]
        public bool RewriteInternalLinks { get; set; } = true;

        /// <summary>Erreichbarkeit der Links prüfen und bei toten Links nachfragen.</summary>
        [JsonPropertyName("check_links")]
        public bool CheckLinks { get; set; } = true;

        /// <summary>Mehrere "?" hintereinander (verlorene Zeichen) im Text melden und nachfragen.</summary>
        [JsonPropertyName("check_question_marks")]
        public bool CheckQuestionMarks { get; set; } = true;

        /// <summary>Erfolgreich gesendete Posts archivieren: "ask", "always" oder "never".</summary>
        [JsonPropertyName("archive_after_send")]
        public string ArchiveAfterSend { get; set; } = ArchiveAsk;

        /// <summary>
        /// Beiträge und Seiten, die es in Ghost schon gibt (gleicher Slug oder Slug-Zuordnung), weder erneut von WordPress
        /// abrufen noch beim Senden überschreiben. Aus: wie früher – abrufen und beim Senden aktualisieren.
        /// </summary>
        [JsonPropertyName("skip_existing_in_ghost")]
        public bool SkipExistingInGhost { get; set; } = true;

        /// <summary>
        /// Tier (Name oder Slug), das passwortgeschützte WordPress-Inhalte sehen darf: Passster-Bereiche kommen ans
        /// Beitragsende hinter die Mitgliedersperre, Beiträge mit WordPress-Kennwort sind ganz nur für dieses Tier.
        /// </summary>
        [JsonPropertyName("protected_tier")]
        public string ProtectedTier { get; set; } = "Family";

        // ---- Laden und Speichern ----

        private static string _path = "";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public static ImportRules Current { get; private set; } = new();

        public static void Init(string baseDir)
        {
            _path = Path.Combine(baseDir, "import_rules.json");
            Current = new ImportRules();
            if (!File.Exists(_path)) return;
            try
            {
                Current = JsonSerializer.Deserialize<ImportRules>(File.ReadAllText(_path)) ?? new ImportRules();
                Current.Normalize();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Fehler beim Laden der Importregeln ({_path}): {ex.Message} – es gelten die Standardregeln.");
            }
        }

        /// <summary>Übernimmt neue Regeln und speichert sie im Datenordner.</summary>
        public static void Apply(ImportRules rules)
        {
            rules.Normalize();
            Current = rules;
            if (_path.Length > 0)
                File.WriteAllText(_path, JsonSerializer.Serialize(rules, JsonOptions));
        }

        private void Normalize()
        {
            IgnoredCategories = (IgnoredCategories ?? new())
                .Select(c => System.Net.WebUtility.HtmlDecode(c ?? "").Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (PostStatus is not (StatusDraft or StatusPublished)) PostStatus = StatusPublished;
            if (ArchiveAfterSend is not (ArchiveAsk or ArchiveAlways or ArchiveNever)) ArchiveAfterSend = ArchiveAsk;
            ProtectedTier = string.IsNullOrWhiteSpace(ProtectedTier) ? "Family" : ProtectedTier.Trim();
            DefaultSubTags = string.Join(", ", (DefaultSubTags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        /// <summary>Status, mit dem ein Post in Ghost angelegt bzw. aktualisiert wird.</summary>
        public string StatusFor(string? fetchedStatus) =>
            PostStatus == StatusDraft ? "draft" : string.IsNullOrWhiteSpace(fetchedStatus) ? "published" : fetchedStatus;
    }
}
