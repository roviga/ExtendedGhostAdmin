namespace ExtendedGhostAdmin.Models;

public class GhostTag
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public string? Description { get; set; }
    public string? FeatureImage { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string Visibility { get; set; } = "public";
    public int PostCount { get; set; }
    public string? Url { get; set; }

    public bool IsInternal => Visibility == "internal";
}
