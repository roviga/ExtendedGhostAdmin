using System.Text;
using System.Text.Json;
using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

/// <summary>Ergebnis der KI: die beiden Listen im Format des Themen-Plans plus Erläuterungen.</summary>
public class TagPlanAiResult
{
    public string Summary { get; set; } = "";
    public string RenameCsv { get; set; } = "";
    public string PostsCsv { get; set; } = "";
    public List<(string OldName, string NewName, string Reason)> Renames { get; } = new();
    public int PostCount { get; set; }
    /// <summary>Was an der Antwort der KI korrigiert oder verworfen wurde.</summary>
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Lässt die KI der ReiseMap (Claude oder Ollama) einen Themen-Plan entwerfen: Umbenennungen und die neuen Themen je
/// Beitrag. Geändert wird hier nichts – das Ergebnis sind dieselben CSV-Listen, die der Themen-Plan auch als Datei liest.
/// </summary>
public class TagPlanAiService(LocationAiService ai, ILogger<TagPlanAiService> logger)
{
    private const string ListSeparator = " | ";

    /// <summary>Ziele und Regeln – gelten für die eingebaute KI und für den Prompt zum Herunterladen.</summary>
    public const string Rules = """
        Du hilfst, die Themen (Tags) eines deutschsprachigen Reiseblogs auf Ghost aufzuräumen.
        Du bekommst alle öffentlichen Themen mit der Zahl ihrer Beiträge und alle Beiträge mit Datum, Titel und ihren Themen
        in der aktuellen Reihenfolge. Das erste Thema eines Beitrags ist sein Hauptthema: Danach richten sich die Anzeige im
        Theme (Kennzeichnung auf Karten, Startseite) und die Reiseserie („Teil 3 von 14 · Zypern 2022“).

        Ziele:
        1. Überflüssige Themen entfernen: Import-Reste ohne Bedeutung (z. B. „1“, „2“, „Allgemein“, „Uncategorized“) und
           Themen, die nur aus Versehen an einzelnen Beiträgen hängen.
        2. Doppelte Themen zusammenführen: dieselbe Bedeutung in anderer Schreibweise (z. B. „Phototrips“ und „Fototrips“),
           Themen, die fast immer gemeinsam vergeben sind, oder Themen ohne klare Abgrenzung (z. B. „Kurzausflüge“ und „Ausflüge“).
        3. Einheitlich benennen: Reisen heißen „Ziel Jahr“ (z. B. „Zypern 2022“, „Triest & Piran 2025“); das Jahr ergibt sich
           aus den Daten der Beiträge. Korrekte deutsche Rechtschreibung (ß, Umlaute, Bindestriche: „52-Wochen-Challenge“).
        4. Einheitliche Reihenfolge je Beitrag: zuerst die Reise („Ziel Jahr“), dann der Ort (Stadt, Region), dann der
           Oberbegriff (z. B. „Unsere Reisen“, „Kurzurlaube“, „Ausflüge“), zuletzt Querschnittsthemen
           (z. B. „Fotografie“, „Camping“, „Lost Places“).

        Regeln:
        - Umbenennen ändert nur den Namen; die Adresse /tag/…/ und alle Zuordnungen bleiben. Benenne nur in einen Namen um,
          den es noch nicht gibt.
        - Zusammenführen ist kein Umbenennen: Ersetze bei den betroffenen Beiträgen das alte Thema durch das bestehende
          Ziel-Thema. Das alte Thema bleibt dann leer zurück und kann danach gelöscht werden.
        - Verwende in den Themen je Beitrag die Namen NACH den Umbenennungen.
        - Nur bestehende Themen verwenden oder solche, die durch eine Umbenennung entstehen. Ein ganz neues Thema nur, wenn
          es eindeutig fehlt (z. B. eine mehrteilige Reise ohne eigenes Thema) – und dann bei allen ihren Beiträgen.
        - Nichts erfinden: Lässt sich ein Beitrag nicht sicher zuordnen, bleiben seine Themen, wie sie sind.
        - Kein Beitrag darf ohne Thema bleiben.
        - Interne Themen (beginnen mit #) bekommst du nicht zu sehen; sie bleiben bei jedem Beitrag automatisch erhalten.
        - Wünsche des Blog-Autors unter „Zusatzwünsche“ haben Vorrang vor diesen Regeln.
        """;

    private const string JsonOutput = """

        Antwort:
        - zusammenfassung: wenige Sätze auf Deutsch – was sich ändert, warum, und offene Fragen an den Blog-Autor.
        - umbenennungen: je Umbenennung alt (genauer bisheriger Name), neu und grund (ein kurzer Satz).
        - beitraege: NUR Beiträge, deren Themen oder deren Reihenfolge sich ändern. slug genau wie geliefert, themen_neu ist
          die vollständige neue Liste in der neuen Reihenfolge.

        Antworte ausschließlich mit einem JSON-Objekt dieser Form, ohne weiteren Text:
        {"zusammenfassung": "…", "umbenennungen": [{"alt": "…", "neu": "…", "grund": "…"}], "beitraege": [{"slug": "…", "themen_neu": ["…", "…"]}]}
        """;

    private const string CsvOutput = """

        Antwort: zuerst eine kurze Zusammenfassung auf Deutsch (was sich ändert, warum, offene Fragen), dann zwei Dateien
        als Codeblöcke. Beide mit Semikolon als Trennzeichen, jedes Feld in Anführungszeichen, erste Zeile genau wie angegeben.
        Mehrere Themen in einem Feld werden mit " | " getrennt (Leerzeichen, senkrechter Strich, Leerzeichen).

        themen-umbenennen.csv – eine Zeile je Umbenennung:
        alt;neu

        themen-aenderungen.csv – NUR Beiträge, deren Themen oder Reihenfolge sich ändern. themen_bisher genau wie geliefert
        (die Werkzeug-Seite erkennt daran, ob der Beitrag inzwischen anders geändert wurde), themen_neu vollständig in der
        neuen Reihenfolge, hauptthema_neu ist das erste Thema von themen_neu:
        slug;titel;datum;themen_bisher;themen_neu;hauptthema_neu
        """;

    /// <summary>Systemprompt der eingebauten KI.</summary>
    public static string SystemPrompt => Rules + JsonOutput;

    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            zusammenfassung = new { type = "string" },
            umbenennungen = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new { alt = new { type = "string" }, neu = new { type = "string" }, grund = new { type = "string" } },
                    required = new[] { "alt", "neu", "grund" },
                    additionalProperties = false
                }
            },
            beitraege = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new { slug = new { type = "string" }, themen_neu = new { type = "array", items = new { type = "string" } } },
                    required = new[] { "slug", "themen_neu" },
                    additionalProperties = false
                }
            }
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "zusammenfassung", "umbenennungen", "beitraege" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false)
    };

    /// <summary>Die Daten des Blogs für die KI: öffentliche Themen und alle Beiträge mit ihren öffentlichen Themen.</summary>
    public static string BuildUserMessage(List<GhostTag> tags, List<GhostPostTags> posts, string? wishes)
    {
        var text = new StringBuilder();
        text.AppendLine("Themen (Name | Beiträge):");
        foreach (var tag in tags.Where(t => !IsInternal(t.Name)).OrderByDescending(t => t.PostCount).ThenBy(t => t.Name))
            text.AppendLine($"- {tag.Name} | {tag.PostCount}");

        text.AppendLine();
        text.AppendLine("Beiträge (eine Zeile je Beitrag, neueste zuerst):");
        foreach (var post in posts.OrderByDescending(p => p.PublishedAt))
            text.AppendLine(JsonSerializer.Serialize(new
            {
                slug = post.Slug,
                datum = DateOnlyText(post.PublishedAt),
                titel = post.Title,
                themen = post.Tags.Select(t => t.Name.Trim()).Where(n => !IsInternal(n))
            }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        if (!string.IsNullOrWhiteSpace(wishes))
        {
            text.AppendLine();
            text.AppendLine("Zusatzwünsche des Blog-Autors:");
            text.AppendLine(wishes.Trim());
        }
        return text.ToString();
    }

    /// <summary>Prompt und Daten in einer Textdatei – zum Einfügen in eine KI außerhalb der App (z. B. claude.ai).</summary>
    public static string BuildExternalPrompt(List<GhostTag> tags, List<GhostPostTags> posts, string? wishes) =>
        Rules + CsvOutput + "\n\n---\n\n" + BuildUserMessage(tags, posts, wishes);

    public async Task<TagPlanAiResult> CreatePlanAsync(List<GhostTag> tags, List<GhostPostTags> posts, string? wishes, CancellationToken cancellationToken = default)
    {
        string answer = await ai.AskJsonAsync(SystemPrompt, Schema, BuildUserMessage(tags, posts, wishes), cancellationToken);
        var root = LocationAiService.ReadFirstJsonValue(answer);
        if (root is not { ValueKind: JsonValueKind.Object } plan)
            throw new InvalidOperationException($"Die KI hat keinen Plan geliefert. Antwortbeginn: {answer[..Math.Min(answer.Length, 200)]}");

        var result = new TagPlanAiResult { Summary = LocationAiService.GetText(plan, "zusammenfassung") };
        var existing = tags.Select(t => t.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Umbenennungen: nur bestehende öffentliche Themen, nur in Namen, die es noch nicht gibt
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items(plan, "umbenennungen"))
        {
            string oldName = LocationAiService.GetText(item, "alt").Trim(), newName = LocationAiService.GetText(item, "neu").Trim();
            if (oldName.Length == 0 || newName.Length == 0 || oldName == newName) continue;
            if (!existing.Contains(oldName) || IsInternal(oldName))
                result.Warnings.Add($"Umbenennung „{oldName}“ → „{newName}“ verworfen: Das Thema gibt es nicht.");
            else if (existing.Contains(newName) && !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
                result.Warnings.Add($"Umbenennung „{oldName}“ → „{newName}“ verworfen: „{newName}“ gibt es schon (das wäre Zusammenführen über die Beitragsliste).");
            else if (renamed.ContainsKey(oldName) || renamed.Values.Contains(newName, StringComparer.OrdinalIgnoreCase))
                result.Warnings.Add($"Umbenennung „{oldName}“ → „{newName}“ verworfen: doppelt.");
            else
            {
                renamed[oldName] = newName;
                result.Renames.Add((oldName, newName, LocationAiService.GetText(item, "grund")));
            }
        }
        string MapName(string name) => renamed.TryGetValue(name, out var n) ? n : name;

        // Themen je Beitrag
        var bySlug = posts.GroupBy(p => p.Slug).ToDictionary(g => g.Key, g => g.First());
        var rows = new List<string[]>();
        var seen = new HashSet<string>();
        foreach (var item in Items(plan, "beitraege"))
        {
            string slug = LocationAiService.GetText(item, "slug").Trim();
            if (!bySlug.TryGetValue(slug, out var post))
            {
                result.Warnings.Add($"Beitrag „{slug}“ gibt es nicht – verworfen.");
                continue;
            }
            if (!seen.Add(slug)) continue;

            var after = (item.TryGetProperty("themen_neu", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [])
                .Select(t => t.ValueKind == JsonValueKind.String ? MapName((t.GetString() ?? "").Trim()) : "")
                .Where(n => n.Length > 0 && !IsInternal(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (after.Count == 0)
            {
                result.Warnings.Add($"„{post.Title}“: Die KI wollte alle Themen entfernen – bleibt unverändert.");
                continue;
            }

            var before = post.Tags.Select(t => t.Name.Trim()).ToList();
            // Interne Themen bleiben erhalten, hinten angehängt
            after.AddRange(before.Where(IsInternal));
            if (after.SequenceEqual(before.Select(MapName), StringComparer.OrdinalIgnoreCase)) continue;

            rows.Add([post.Slug, post.Title, DateOnlyText(post.PublishedAt), string.Join(ListSeparator, before), string.Join(ListSeparator, after), after[0]]);
        }
        result.PostCount = rows.Count;

        var created = rows.SelectMany(r => r[4].Split(ListSeparator)).Where(n => !existing.Contains(n) && !renamed.Values.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (created.Count > 0)
            result.Warnings.Add("Neue Themen, die beim Umsetzen angelegt werden: " + string.Join(", ", created));

        result.RenameCsv = ToCsv(["alt", "neu"], result.Renames.Select(r => new[] { r.OldName, r.NewName }));
        result.PostsCsv = ToCsv(["slug", "titel", "datum", "themen_bisher", "themen_neu", "hauptthema_neu"], rows);
        logger.LogInformation("Themen-Plan per KI: {Renames} Umbenennungen, {Posts} Beiträge, {Warnings} Hinweise",
            result.Renames.Count, result.PostCount, result.Warnings.Count);
        return result;
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];

    private static bool IsInternal(string name) => name.TrimStart().StartsWith('#');

    private static string DateOnlyText(string date) => date.Length >= 10 ? date[..10] : date;

    /// <summary>CSV wie Excel sie liest: Semikolon, jedes Feld in Anführungszeichen, mit BOM.</summary>
    private static string ToCsv(string[] header, IEnumerable<string[]> rows)
    {
        static string Field(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        var text = new StringBuilder("﻿");
        text.Append(string.Join(';', header)).Append("\r\n");
        foreach (var row in rows) text.Append(string.Join(';', row.Select(Field))).Append("\r\n");
        return text.ToString();
    }
}
