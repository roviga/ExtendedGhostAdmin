namespace ExtendedGhostAdmin.Services;

/// <summary>
/// Erklärt, warum ein Ordner nicht erreichbar ist. Directory.Exists liefert auch bei fehlenden Rechten nur „false“ –
/// typisch auf Linux-Servern, wenn der Ordner unter /root liegt und der Dienst nicht als root läuft.
/// </summary>
public static class FolderDiagnostics
{
    /// <summary>null, wenn der Ordner lesbar ist – sonst eine verständliche Ursache.</summary>
    public static string? Check(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "Es ist kein Bildordner eingetragen (Einstellungen → Instanz bearbeiten).";

        string full;
        try { full = Path.GetFullPath(path.Trim()); }
        catch (Exception ex) { return $"Der Pfad „{path}“ ist ungültig: {ex.Message}"; }

        if (Directory.Exists(full))
        {
            try
            {
                using var entries = Directory.EnumerateFileSystemEntries(full).GetEnumerator();
                entries.MoveNext();
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return $"Der Ordner „{full}“ existiert, aber der Dienst (Benutzer „{Environment.UserName}“) darf ihn nicht lesen.{Hint()}";
            }
        }

        // Den tiefsten vorhandenen Elternordner suchen und dort die Ursache bestimmen
        var current = new DirectoryInfo(full);
        string missing = current.Name;
        while (current.Parent != null && !current.Parent.Exists)
        {
            missing = current.Parent.Name;
            current = current.Parent;
        }
        var existing = current.Parent;
        if (existing == null)
            return $"Der Ordner „{full}“ wurde nicht gefunden.{Hint()}";

        try
        {
            existing.EnumerateFileSystemInfos().Take(1).ToList();
        }
        catch (UnauthorizedAccessException)
        {
            return $"Der Ordner „{full}“ ist nicht erreichbar: Der Dienst läuft als Benutzer „{Environment.UserName}“ und darf „{existing.FullName}“ nicht öffnen " +
                   $"(z. B. ist /root nur für root zugänglich). Lösung: den Dienst als passender Benutzer laufen lassen, die Rechte freigeben oder einen Pfad außerhalb von „{existing.FullName}“ verwenden.{Hint()}";
        }

        return $"Der Ordner „{full}“ wurde nicht gefunden: In „{existing.FullName}“ gibt es kein „{missing}“. Bitte den Pfad unter Einstellungen prüfen.{Hint()}";
    }

    // Läuft die App in einem Container, sieht sie nur eingebundene Ordner (Volumes)
    private static string Hint() =>
        File.Exists("/.dockerenv")
            ? " Hinweis: Die App läuft in einem Docker-Container – der Ordner des Servers muss als Volume eingebunden sein."
            : "";
}
