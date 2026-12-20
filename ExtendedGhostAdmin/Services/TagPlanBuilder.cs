using System.Text;
using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

/// <summary>Eine geplante Umbenennung: nur der Name ändert sich, Slug und Adresse bleiben.</summary>
public class TagPlanRename
{
    public string OldName { get; init; } = "";
    public string NewName { get; init; } = "";
    public string? TagId { get; set; }
    public bool Ready { get; set; }
    public bool Done { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>Die geplanten Themen eines Beitrags (Reihenfolge: das erste ist das Hauptthema).</summary>
public class TagPlanPost
{
    public string Slug { get; init; } = "";
    public string Title { get; init; } = "";
    public List<string> Before { get; init; } = new();
    public List<string> After { get; init; } = new();
    public string? PostId { get; set; }
    public string UpdatedAt { get; set; } = "";
    /// <summary>Je neuem Thema die Id in Ghost; null = wird beim Speichern neu angelegt.</summary>
    public List<(string? Id, string Name)> Resolved { get; set; } = new();
    public bool Ready { get; set; }
    public bool AlreadyDone { get; set; }
    public bool Done { get; set; }
    public string Note { get; set; } = "";
}

public class TagPlanResult
{
    public List<TagPlanRename> Renames { get; } = new();
    public List<TagPlanPost> Posts { get; } = new();
    /// <summary>Themen, die nach dem Plan keinem Beitrag mehr zugeordnet sind (Kandidaten zum Löschen).</summary>
    public List<GhostTag> EmptyAfter { get; } = new();
}

/// <summary>
/// Liest die vorbereiteten Listen (themen-umbenennen.csv, themen-aenderungen.csv) und gleicht sie mit dem
/// aktuellen Stand in Ghost ab. Beiträge, die sich seit dem Plan geändert haben, werden nicht angefasst.
/// </summary>
public static class TagPlanBuilder
{
    private const string ListSeparator = " | ";

    public static TagPlanResult Build(string? renameCsv, string postsCsv, List<GhostTag> tags, List<GhostPostTags> posts)
    {
        var plan = new TagPlanResult();
        var byName = tags.GroupBy(t => t.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // 1. Umbenennungen
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // alter Name -> neuer Name
        foreach (var row in renameCsv == null ? new() : ReadCsv(renameCsv))
        {
            var rename = new TagPlanRename { OldName = Get(row, "alt"), NewName = Get(row, "neu") };
            if (rename.OldName.Length == 0 || rename.NewName.Length == 0) continue;
            plan.Renames.Add(rename);

            if (!byName.TryGetValue(rename.OldName, out var tag))
                rename.Note = byName.ContainsKey(rename.NewName) ? "schon umbenannt" : "Thema gibt es in Ghost nicht";
            else if (byName.ContainsKey(rename.NewName))
                rename.Note = "„" + rename.NewName + "“ gibt es schon – Beiträge werden über die Beitragsliste zugeordnet";
            else
            {
                rename.TagId = tag.Id;
                rename.Ready = true;
                renamed[rename.OldName] = rename.NewName;
            }
        }

        // Namen nach den Umbenennungen -> Thema in Ghost
        var nameAfter = new Dictionary<string, GhostTag>(byName, StringComparer.OrdinalIgnoreCase);
        foreach (var (oldName, newName) in renamed)
        {
            nameAfter[newName] = byName[oldName];
            nameAfter.Remove(oldName);
        }
        string MapName(string name) => renamed.TryGetValue(name, out var n) ? n : name;

        // 2. Themen je Beitrag
        var postBySlug = posts.GroupBy(p => p.Slug).ToDictionary(g => g.Key, g => g.First());
        var removedSomewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in ReadCsv(postsCsv))
        {
            var item = new TagPlanPost
            {
                Slug = Get(row, "slug"),
                Title = Get(row, "titel"),
                Before = SplitList(Get(row, "themen_bisher")),
                After = SplitList(Get(row, "themen_neu"))
            };
            if (item.Slug.Length == 0) continue;
            plan.Posts.Add(item);

            if (!postBySlug.TryGetValue(item.Slug, out var post))
            {
                item.Note = "Beitrag gibt es in Ghost nicht (Adresse geändert?)";
                continue;
            }
            item.PostId = post.Id;
            item.UpdatedAt = post.UpdatedAt;

            var current = post.Tags.Select(t => t.Name.Trim()).ToList();
            var currentMapped = current.Select(MapName).ToList();
            var beforeMapped = item.Before.Select(MapName).ToList();
            foreach (var name in beforeMapped.Except(item.After, StringComparer.OrdinalIgnoreCase)) removedSomewhere.Add(name);

            if (Same(currentMapped, item.After))
            {
                item.AlreadyDone = true;
                item.Note = "bereits wie geplant";
                continue;
            }
            if (!Same(current, item.Before) && !Same(currentMapped, beforeMapped))
            {
                item.Note = "in Ghost seit dem Plan geändert (jetzt: " + string.Join(ListSeparator, current) + ") – wird nicht angefasst";
                continue;
            }

            item.Resolved = item.After.Select(name => nameAfter.TryGetValue(name, out var tag) ? (tag.Id, tag.Name) : ((string?)null, name)).ToList();
            var created = item.Resolved.Where(r => r.Id == null).Select(r => r.Name).ToList();
            if (created.Count > 0) item.Note = "neues Thema: " + string.Join(", ", created);
            item.Ready = true;
        }

        // 3. Themen, die danach leer sind: nur solche, die der Plan irgendwo entfernt
        var countAfter = new Dictionary<string, int>();
        var planned = plan.Posts.Where(p => p.Ready && p.PostId != null).ToDictionary(p => p.PostId!);
        foreach (var post in posts)
        {
            var ids = planned.TryGetValue(post.Id, out var p)
                ? p.Resolved.Where(r => r.Id != null).Select(r => r.Id!)
                : post.Tags.Select(t => t.Id);
            foreach (var id in ids) countAfter[id] = countAfter.GetValueOrDefault(id) + 1;
        }
        foreach (var tag in tags)
        {
            if (countAfter.GetValueOrDefault(tag.Id) > 0) continue;
            if (!removedSomewhere.Contains(MapName(tag.Name.Trim()))) continue;
            plan.EmptyAfter.Add(tag);
        }

        return plan;
    }

    private static bool Same(List<string> a, List<string> b) =>
        a.Count == b.Count && a.Zip(b).All(x => string.Equals(x.First, x.Second, StringComparison.OrdinalIgnoreCase));

    private static List<string> SplitList(string text) =>
        text.Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string Get(Dictionary<string, string> row, string column) => row.TryGetValue(column, out var v) ? v.Trim() : "";

    /// <summary>Liest eine CSV mit Semikolon, Anführungszeichen und Kopfzeile (wie Excel sie speichert).</summary>
    public static List<Dictionary<string, string>> ReadCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        text = text.TrimStart('﻿');
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ';') { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                if (row.Any(f => f.Length > 0)) rows.Add(row);
                row = new List<string>();
            }
            else field.Append(c);
        }
        row.Add(field.ToString());
        if (row.Any(f => f.Length > 0)) rows.Add(row);

        if (rows.Count == 0) return new();
        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        return rows.Skip(1)
            .Select(r => header.Select((h, i) => (h, v: i < r.Count ? r[i] : "")).ToDictionary(x => x.h, x => x.v))
            .ToList();
    }
}
