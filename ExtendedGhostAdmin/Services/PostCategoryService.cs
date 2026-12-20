using System.Text.Json;
using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

/// <summary>Ein Beitrag mit seinen Tags; der erste Tag ist in Ghost die Hauptkategorie (primary_tag).</summary>
public class CategoryPost
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Status { get; init; } = "";
    public DateTime? PublishedAt { get; init; }
    public string Url { get; init; } = "";
    public List<GhostTag> Tags { get; set; } = new();
    public GhostTag? Primary => Tags.FirstOrDefault();
}

/// <summary>Wohin mit der bisherigen Hauptkategorie?</summary>
public enum PreviousPrimary
{
    /// <summary>Bleibt als weiterer Tag erhalten.</summary>
    Keep,
    /// <summary>Wird vom Beitrag entfernt (Beitrag wechselt die Kategorie).</summary>
    Remove
}

/// <summary>Beiträge nach Kategorien (Tags) laden und einer neuen Hauptkategorie zuweisen.</summary>
public class PostCategoryService(GhostApiService ghostApi, ILogger<PostCategoryService> logger)
{
    public async Task<List<CategoryPost>> LoadAsync(GhostInstance instance, string resource)
    {
        var posts = new List<CategoryPost>();
        for (var page = 1; ; page++)
        {
            using var doc = await ghostApi.GetRawAsync(instance,
                $"{resource}/?limit=100&page={page}&include=tags&fields=id,title,slug,status,published_at,url&order=published_at%20desc");
            foreach (var item in doc.RootElement.GetProperty(resource).EnumerateArray())
            {
                posts.Add(new CategoryPost
                {
                    Id = Str(item, "id"),
                    Title = Str(item, "title"),
                    Slug = Str(item, "slug"),
                    Status = Str(item, "status"),
                    PublishedAt = DateTime.TryParse(Str(item, "published_at"), out var published) ? published : null,
                    Url = Str(item, "url"),
                    Tags = ParseTags(item)
                });
            }

            var pages = doc.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("pagination", out var p)
                        && p.TryGetProperty("pages", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 1;
            if (page >= pages) break;
        }
        return posts;
    }

    /// <summary>Legt einen Tag an und liefert ihn (für eine neue Hauptkategorie).</summary>
    public async Task<GhostTag> CreateTagAsync(GhostInstance instance, string name)
    {
        using var doc = await ghostApi.SendRawAsync(instance, HttpMethod.Post, "tags/", new { tags = new[] { new { name = name.Trim() } } });
        var tag = doc.RootElement.GetProperty("tags")[0];
        logger.LogInformation("Tag {Name} in {Instance} angelegt", name, instance.Name);
        return new GhostTag { Id = Str(tag, "id"), Name = Str(tag, "name"), Slug = Str(tag, "slug") };
    }

    /// <summary>
    /// Setzt den Tag als erste Kategorie (Hauptkategorie). Die Tags werden je Beitrag frisch gelesen, damit
    /// zwischenzeitliche Änderungen in Ghost nicht überschrieben werden. Liefert die aktualisierte Tag-Liste.
    /// </summary>
    public async Task<List<GhostTag>> AssignPrimaryAsync(GhostInstance instance, string resource, string postId, GhostTag category, PreviousPrimary previous)
    {
        using var current = await ghostApi.GetRawAsync(instance, $"{resource}/{postId}/?include=tags&fields=id,updated_at");
        var post = current.RootElement.GetProperty(resource)[0];
        var tags = ParseTags(post);
        var updatedAt = Str(post, "updated_at");

        var oldPrimary = tags.FirstOrDefault();
        var rest = tags.Where(t => t.Id != category.Id).ToList();
        if (previous == PreviousPrimary.Remove && oldPrimary != null && oldPrimary.Id != category.Id)
            rest.RemoveAll(t => t.Id == oldPrimary.Id);
        var newTags = new List<GhostTag> { category };
        newTags.AddRange(rest);

        using var _ = await ghostApi.SendRawAsync(instance, HttpMethod.Put, $"{resource}/{postId}/",
            new Dictionary<string, object> { [resource] = new[] { new { tags = newTags.Select(t => new { id = t.Id }).ToArray(), updated_at = updatedAt } } });
        logger.LogInformation("{Resource}/{Id}: Hauptkategorie {New} (vorher {Old})", resource, postId, category.Name, oldPrimary?.Name ?? "-");
        return newTags;
    }

    private static List<GhostTag> ParseTags(JsonElement item)
    {
        var tags = new List<GhostTag>();
        if (item.TryGetProperty("tags", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var tag in array.EnumerateArray())
                tags.Add(new GhostTag { Id = Str(tag, "id"), Name = Str(tag, "name"), Slug = Str(tag, "slug"), Visibility = Str(tag, "visibility") });
        }
        return tags;
    }

    private static string Str(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
