namespace ExtendedGhostAdmin.Models;

/// <summary>
/// Abschnitt "WpImport" der appsettings. Der WP-Import lädt WP-JSON, Bilder und Medien in seinen Datenordner.
/// Damit diese Daten am PC bleiben und keinen Platz auf dem VPS belegen, gibt es drei Betriebsarten:
///   Agent – Bedienung hier im Web, ausgeführt vom WP-Import-Agenten am PC (Daten bleiben dort). Für den VPS.
///   Local – alles in dieser App; nur sinnvoll, wenn sie selbst am PC läuft.
///   Off   – kein WP-Import.
/// </summary>
public class WpImportSettings
{
    public const string ModeAgent = "Agent";
    public const string ModeLocal = "Local";
    public const string ModeOff = "Off";

    public string Mode { get; set; } = ModeOff;

    /// <summary>Gemeinsamer Schlüssel, mit dem sich der Agent anmeldet (Betriebsart Agent). Leer = kein Agent darf sich verbinden.</summary>
    public string AgentKey { get; set; } = "";

    /// <summary>Datenordner im lokalen Betrieb; leer = Ordner des Konsolenprogramms bzw. "wp-import-data". Nach dem Start aufgelöst.</summary>
    public string DataDir { get; set; } = "";

    public bool Enabled => !string.Equals(Mode, ModeOff, StringComparison.OrdinalIgnoreCase);
    public bool IsAgent => string.Equals(Mode, ModeAgent, StringComparison.OrdinalIgnoreCase);
    public bool IsLocal => string.Equals(Mode, ModeLocal, StringComparison.OrdinalIgnoreCase);
}
