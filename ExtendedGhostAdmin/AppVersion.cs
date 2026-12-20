namespace ExtendedGhostAdmin;

/// <summary>
/// Versionskennung des laufenden Builds (Zeitpunkt der Programmdatei). Hängt an Stylesheets und Skripten (?v=…),
/// damit Browser nach einem Update nicht die alten Dateien aus dem Zwischenspeicher weiterverwenden.
/// </summary>
public static class AppVersion
{
    public static readonly string Value = Compute();

    public static string Url(string path) => $"{path}?v={Value}";

    private static string Compute()
    {
        var file = typeof(AppVersion).Assembly.Location;
        return File.Exists(file) ? File.GetLastWriteTimeUtc(file).ToString("yyyyMMddHHmmss") : "1";
    }
}
