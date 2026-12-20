namespace ExtendedGhostAdmin.Models;

public class AppSettings
{
    /// <summary>Im Quelltext öffentlich bekannt; beim Start wird gewarnt, solange er gilt.</summary>
    public const string DefaultPassword = "change-me-in-production";

    public string Password { get; set; } = DefaultPassword;
    public int SessionTimeoutMinutes { get; set; } = 480;
}
