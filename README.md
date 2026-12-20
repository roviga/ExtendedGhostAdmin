# Extended Ghost Admin

Blazor-Verwaltung für bis zu **drei** [Ghost](https://ghost.org)-Blogs: Bilder, Themen (Tags), Mitglieder und Tiers,
Beiträge zwischen Blogs verschieben, Reisekarte per KI, Social-Post-Entwürfe und ein Import aus WordPress.

## Funktionen

- **Bilder:** alle Bilder eines Blogs mit Verwendungsstellen, verwaiste Bilder finden, austauschen, exportieren.
- **Tags:** Bild, Beschreibung und Meta-Daten der Themen setzen.
- **Themen-Plan:** Themen umbenennen, zusammenführen und ordnen, auf Wunsch mit KI.
- **Kategorien:** Hauptkategorie mehrerer Beiträge auf einmal ändern.
- **Linkprüfung:** tote Links in Beiträgen und Seiten finden und ersetzen.
- **Mitglieder und Tiers:** Mitglieder anlegen und Stufen zuordnen.
- **Beiträge übertragen:** Beiträge oder Seiten zwischen zwei Blogs kopieren oder verschieben.
- **ReiseMap:** Orte der Beiträge per KI (Claude oder Ollama) bestimmen und als OpenStreetMap-Karte veröffentlichen.
- **Social Posts:** Entwürfe für Bluesky und Mastodon. Gesendet wird immer von Hand.
- **WP-Import:** Beiträge aus WordPress nach Ghost übertragen (Agent am PC oder lokal).
- **Logs:** Protokolle der App ansehen und herunterladen.

Jede Seite hat einen Knopf „Hilfe“ mit einer Erklärung genau dieser Seite.

## Voraussetzungen

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Eine Ghost-Instanz mit einer Custom Integration und dem Admin-API-Schlüssel
  (Ghost → Einstellungen → Integrationen)
- Optional: Anthropic-API-Schlüssel (Claude) oder Ollama für die KI-Funktionen

## Einrichten

1. Beispielkonfiguration kopieren und anpassen:

   ```powershell
   Copy-Item ghost-instances.example.json ExtendedGhostAdmin\ghost-instances.json
   ```

   Oder die Instanzen später unter **Einstellungen** anlegen. Die Datei `ghost-instances.json` wird dann automatisch erzeugt.

2. In `ExtendedGhostAdmin/appsettings.json` das Passwort unter `AppSettings:Password` ändern.
   Solange das Standardpasswort gilt, warnt die App beim Start.

3. Starten:

   ```powershell
   dotnet run --project ExtendedGhostAdmin
   ```

   Die Adresse steht in `ExtendedGhostAdmin/Properties/launchSettings.json` (Standard: `http://localhost:5174`).

## Konfiguration

| Schlüssel | Bedeutung |
|---|---|
| `AppSettings:Password` | Passwort für die Anmeldung |
| `AppSettings:SessionTimeoutMinutes` | Dauer der Sitzung in Minuten |
| `WpImport:Mode` | `Agent` (WP-Import am PC), `Local` (auf diesem Server) oder `Off` |
| `WpImport:AgentKey` | Schlüssel, mit dem sich der WP-Import-Agent anmeldet |

Einstellungen lassen sich auch über Umgebungsvariablen setzen, z. B. `AppSettings__Password`.

Zugangsdaten der Ghost-Instanzen, KI-Schlüssel und Social-Konten werden **nur lokal** gespeichert
(`ghost-instances.json`, `social-settings.json`, `travel-map-settings.json`). Diese Dateien sind in `.gitignore` ausgeschlossen.

## Projektstruktur

- `ExtendedGhostAdmin/`: die Web-App (Blazor Server, SQLite über Entity Framework Core)
- `WpImportCore/`: gemeinsamer Kern des WP-Imports
- `CSharpGhostImporter/`: Konsolen-Importer, auf dem der Kern aufbaut
- `ExtendedGhostAdmin.Tests/`: Tests (`dotnet test ExtendedGhostAdmin.Tests`)

## Sicherheit

Siehe [SECURITY.md](SECURITY.md).

## Lizenz

Copyright (c) 2026 Roland Brunner. Lizenziert unter der [GNU Affero General Public License v3.0 only](LICENSE)
(SPDX: `AGPL-3.0-only`).
