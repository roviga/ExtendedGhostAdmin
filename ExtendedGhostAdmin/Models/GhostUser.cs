namespace ExtendedGhostAdmin.Models;

public class GhostUser
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public string? Email { get; set; }
    public string? ProfileImage { get; set; }
}
