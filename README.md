# Extended Ghost Admin

Blazor-Verwaltung für bis zu **drei** [Ghost](https://ghost.org)-Blogs: Bilder, Themen (Tags), Mitglieder und Tiers,
Beiträge zwischen Blogs verschieben, Reisekarte per KI, Social-Post-Entwürfe und ein Import aus WordPress.

Zum WordPress-Import gehören zwei weitere Teile: ein **WordPress-Plugin**, das die Beiträge bereitstellt, und ein
**Windows-Agent**, der den Import am eigenen PC ausführt.

## Inhalt

- [Funktionen](#funktionen)
- [Die drei Bausteine](#die-drei-bausteine)
- [Voraussetzungen](#voraussetzungen)
- [1. Web-App einrichten](#1-web-app-einrichten)
- [2. WordPress-Plugin installieren](#2-wordpress-plugin-installieren)
- [3. WP-Import-Agent einrichten](#3-wp-import-agent-einrichten)
- [4. Beiträge importieren](#4-beiträge-importieren)
- [Beispielkonfigurationen](#beispielkonfigurationen)
- [Projektstruktur](#projektstruktur)
- [Sicherheit](#sicherheit)
- [Lizenz](#lizenz)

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
- **WP-Import:** Beiträge und Seiten aus WordPress nach Ghost übertragen (Agent am PC oder lokal).
- **Logs:** Protokolle der App ansehen und herunterladen.

Jede Seite hat einen Knopf „Hilfe“ mit einer Erklärung genau dieser Seite.

## Die drei Bausteine

| Baustein | Läuft auf | Aufgabe |
|---|---|---|
| **Web-App** (`ExtendedGhostAdmin`, Blazor Server) | Server/VPS oder PC | Oberfläche für alle Funktionen, auch für die Bedienung des WP-Imports |
| **WP-Import-Agent** (`WpImportAgent`, Konsolenprogramm) | Windows-PC | führt den Import aus und speichert Beiträge, Bilder und Medien am PC |
| **WordPress-Plugin** (`WPPlugin`, „RBR Export to Ghost“) | WordPress-Server | stellt Beiträge, Seiten, Kategorien, Kommentare und Medien über eine REST-API bereit |

```mermaid
flowchart LR
    Browser["Browser"] -->|Bedienung| Web["Web-App<br/>(Blazor, VPS)"]

    subgraph PC["Windows-PC"]
        Agent["WP-Import-Agent"]
        Data[("Datenordner<br/>Beiträge, Bilder, Medien")]
        Agent <--> Data
    end

    Agent ==>|"SignalR-Verbindung<br/>(Agent baut sie auf)"| Web
    Web -.->|Befehle| Agent
    Agent -.->|"Status, Protokoll"| Web

    Agent -->|"REST: /wp-json/custom/v1/"| WP["WordPress<br/>+ Plugin"]
    Agent -->|Ghost Admin API| Ghost["Ghost"]
    Web -->|"Ghost Admin API<br/>(übrige Funktionen)"| Ghost
```

**Wie Web-App und Agent zusammenhängen**

- Der Agent verbindet sich **selbst** mit der Web-App (SignalR, Endpunkt `/hubs/wp-import-agent`). Am PC muss
  kein Port offen sein und keine Weiterleitung eingerichtet werden.
- Er meldet sich mit einem gemeinsamen Schlüssel an (Header `X-Agent-Key`), nicht mit dem Web-Passwort.
- Die Web-App schickt nur Befehle (abrufen, senden, abgleichen, Rückfrage beantworten). Die Arbeit passiert am PC,
  Status und Protokoll kommen zurück.
- Es ist immer nur ein Agent verbunden. Ein neuer ersetzt den bisherigen.
- Bricht die Verbindung ab, verbindet sich der Agent von selbst neu.
- Beide verwenden denselben Import-Kern (`WpImportCore`). Deshalb verhält sich der Import mit und ohne Agent gleich.

**Betriebsarten** (`WpImport:Mode` in den appsettings der Web-App)

| Modus | Wann | Agent nötig |
|---|---|---|
| `Agent` | Web-App läuft auf einem VPS; Bilder und Medien sollen keinen Platz am Server belegen | ja |
| `Local` | Web-App läuft selbst am PC | nein |
| `Off` | kein WordPress-Import | nein |

Die ausgelieferte `appsettings.json` steht auf `Agent`. Ohne Eintrag gilt `Off`.

**Rolle des WordPress-Plugins**

Das Plugin ist die Quelle des Imports. Ohne das Plugin findet der Import keine Beiträge. Es wird nur **gelesen**,
an WordPress ändert der Import nichts.

## Voraussetzungen

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Eine Ghost-Instanz mit einer Custom Integration und dem Admin-API-Schlüssel
  (Ghost → Einstellungen → Integrationen)
- Für den WP-Import: eine WordPress-Seite, auf der du Plugins installieren kannst
- Optional: Anthropic-API-Schlüssel (Claude) oder Ollama für die KI-Funktionen

## 1. Web-App einrichten

1. Beispielkonfiguration kopieren und anpassen:

   ```powershell
   Copy-Item ghost-instances.example.json ExtendedGhostAdmin\ghost-instances.json
   ```

   Oder die Instanzen später unter **Einstellungen** anlegen. Die Datei wird dann automatisch erzeugt.

2. In `ExtendedGhostAdmin/appsettings.json` das Passwort unter `AppSettings:Password` ändern.
   Die Anmeldung mit dem Standardpasswort ist gesperrt.

3. Starten:

   ```powershell
   dotnet run --project ExtendedGhostAdmin
   ```

   Die Adresse steht in `ExtendedGhostAdmin/Properties/launchSettings.json` (Standard: `http://localhost:5174`).

## 2. WordPress-Plugin installieren

1. Aus der PHP-Datei ein ZIP bauen:

   ```powershell
   Compress-Archive -Path WPPlugin\rbrExportRestApi.php -DestinationPath WPPlugin\rbrExportRestApi.zip -Force
   ```

2. In WordPress unter **Plugins → Neu hinzufügen → Plugin hochladen** das ZIP hochladen und aktivieren.
3. Prüfen: `https://deine-domain.example/wp-json/custom/v1/categories` liefert JSON mit den Kategorien.
4. Nur für geschützte Inhalte und Kommentar-E-Mails: unter **Werkzeuge → RBR Export** den Export-Schlüssel kopieren. Alternativ in
   `wp-config.php` fest vorgeben:

   ```php
   define('RBR_EXPORT_KEY', 'ein-langer-zufaelliger-schluessel');
   ```

**Endpunkte** (alle unter `/wp-json/custom/v1/`, nur `GET`)

| Endpunkt | Liefert |
|---|---|
| `posts-ids?post_type=post\|page&categories=3,7` | IDs der veröffentlichten Beiträge oder Seiten |
| `categories` | alle Kategorien mit Anzahl der Beiträge |
| `post-details/{id}` | Inhalt, Titelbild, Kategorien, Schlagwörter, Kommentare, Medien-URLs |
| `post-taxonomies/{id}` | alle Taxonomien eines Beitrags |
| `media` und `media/{id}` | Bilder der Mediathek |

> [!WARNING]
> Diese Endpunkte sind **ohne Anmeldung** erreichbar. Aktiviere das Plugin nur für die Dauer des Imports und
> deaktiviere oder lösche es danach.
> Der Export-Schlüssel (ab Plugin 1.3.0) schützt nur kennwortgeschützte Inhalte und die E-Mail-Adressen der
> Kommentierenden, nicht die übrigen Daten wie Namen und Texte der Kommentare.

## 3. WP-Import-Agent einrichten

Nur für `WpImport:Mode = Agent`.

1. Einen langen Zufallsschlüssel erzeugen:

   ```powershell
   [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
   ```

2. Am **Server** als `WpImport:AgentKey` eintragen, am einfachsten als Umgebungsvariable `WpImport__AgentKey`,
   und die Web-App neu starten. Ist der Schlüssel leer, darf sich kein Agent verbinden.

3. Am **PC** die Vorlage kopieren und Adresse, Schlüssel und Datenordner eintragen:

   ```powershell
   Copy-Item WpImportAgent\agent.local.example.json WpImportAgent\agent.local.json
   ```

4. Agent starten:

   ```powershell
   dotnet run --project WpImportAgent
   ```

   Oder ohne Datei über die Kommandozeile:

   ```powershell
   dotnet run --project WpImportAgent -- --Agent:ServerUrl=https://admin.beispiel.example --Agent:AgentKey=DEIN_SCHLUESSEL --Agent:DataDir=D:\WpImport
   ```

Für den Dauerbetrieb lässt sich der Agent veröffentlichen. Er braucht dann nur die .NET-10-Laufzeit:

```powershell
dotnet publish WpImportAgent -c Release
```

Verwende als `ServerUrl` immer **HTTPS**, sobald die Web-App nicht am selben Rechner läuft. Der Schlüssel wird bei
jeder Verbindung mitgeschickt.

## 4. Beiträge importieren

In der Web-App die Seite **WP-Import** öffnen:

1. **Import-Einstellungen:** WordPress-URL, bei Bedarf den Export-Schlüssel, Ghost-URL und Admin-API-Schlüssel.
   Der Import kennt zwei Ghost-Ziele. Sie werden am Rechner gespeichert, der den Import ausführt.
2. Bei Bedarf die **Importregeln** anpassen (ignorierte Kategorien, Entwurf oder veröffentlicht, Kommentare,
   Linkprüfung, Tier für geschützte Inhalte).
3. **Von WordPress abrufen:** alle oder nur ausgewählte Kategorien. Die Beiträge landen im Datenordner.
4. **Mit Ghost abgleichen:** zeigt, was schon in Ghost liegt (Zuordnung über den Slug).
5. **Senden:** legt die gewählten Beiträge an oder aktualisiert sie. Rückfragen beantwortest du im Web.
6. **Prüfen & korrigieren:** prüft bereits gesendete Beiträge und behebt Abweichungen.

**Geschützte Inhalte:** Passster-Bereiche kommen in Ghost ans Beitragsende hinter die Mitgliedersperre.
Beiträge mit WordPress-Kennwort sehen nur Mitglieder des eingestellten Tiers (Standard: `Family`).

## Beispielkonfigurationen

### Ghost-Instanzen der Web-App (`ExtendedGhostAdmin/ghost-instances.json`)

```json
{
  "instances": [
    {
      "id": "beispiel",
      "name": "Mein Blog",
      "url": "https://dein-blog.example",
      "adminApiKey": "DEINE_ID:DEIN_SECRET",
      "contentApiKey": "",
      "imageFolderPath": "C:\\Ghost\\content\\images"
    }
  ]
}
```

### Web-App (`ExtendedGhostAdmin/appsettings.json`)

```json
{
  "AppSettings": {
    "Password": "EIN_EIGENES_LANGES_PASSWORT",
    "SessionTimeoutMinutes": 480
  },
  "WpImport": {
    "Mode": "Agent",
    "AgentKey": "DEIN_LANGER_ZUFALLSSCHLUESSEL",
    "DataDir": ""
  }
}
```

| Schlüssel | Bedeutung |
|---|---|
| `AppSettings:Password` | Passwort für die Anmeldung |
| `AppSettings:SessionTimeoutMinutes` | Dauer der Sitzung in Minuten |
| `WpImport:Mode` | `Agent`, `Local` oder `Off` |
| `WpImport:AgentKey` | gemeinsamer Schlüssel für den Agenten (nur `Agent`) |
| `WpImport:DataDir` | Datenordner (nur `Local`); leer = Ordner des Konsolen-Importers, falls vorhanden, sonst `wp-import-data` |

Alle Einstellungen lassen sich auch über Umgebungsvariablen setzen, z. B. `AppSettings__Password`.

### Agent (`WpImportAgent/agent.local.json`)

```json
{
  "Agent": {
    "ServerUrl": "https://admin.beispiel.example",
    "AgentKey": "DEIN_LANGER_ZUFALLSSCHLUESSEL",
    "DataDir": "D:\\WpImport"
  }
}
```

| Schlüssel | Bedeutung |
|---|---|
| `Agent:ServerUrl` | Adresse der Web-App |
| `Agent:AgentKey` | derselbe Wert wie `WpImport:AgentKey` am Server |
| `Agent:DataDir` | Datenordner am PC; leer = `wp-import-data` neben dem Programm |

`agent.local.json` ergänzt `appsettings.json`. Die Kommandozeile hat Vorrang vor beiden.

### Import (`config.txt` im Datenordner)

Die Datei wird automatisch angelegt und über **Import-Einstellungen** gepflegt. Von Hand bearbeiten ist nicht nötig.

```ini
wpBaseUrl=https://deine-domain.example
outputZipPath=ghost_import.zip
maxPosts=-1
wpExportKey=

# Zwei Ghost-Ziele, activeGhost wählt das aktive (1 oder 2)
activeGhost=1

ghostName=Mein Blog
ghostUrl=https://dein-blog.example
ghostAdminApiKey=DEINE_ID:DEIN_SECRET

ghost2Name=Testblog
ghost2Url=
ghost2AdminApiKey=
```

Im selben Ordner liegen auch die Importregeln (`import_rules.json`) und die abgerufenen Beiträge (`ghostPosts/`).

## Projektstruktur

| Ordner | Inhalt |
|---|---|
| `ExtendedGhostAdmin/` | Web-App (Blazor Server, SQLite über Entity Framework Core) |
| `WpImportAgent/` | Windows-Agent für den WP-Import |
| `WpImportCore/` | gemeinsamer Import-Kern für Web-App und Agent |
| `CSharpGhostImporter/` | Konsolen-Importer, auf dem der Kern aufbaut |
| `WPPlugin/` | WordPress-Plugin „RBR Export to Ghost“ |
| `ExtendedGhostAdmin.Tests/` | Tests |

Tests ausführen:

```powershell
dotnet test ExtendedGhostAdmin.Tests
```

## Sicherheit

- Zugangsdaten, KI-Schlüssel und Social-Konten werden in lokalen Dateien im Klartext gespeichert
  (`ghost-instances.json`, `social-settings.json`, `travel-map-settings.json`, `config.txt` im Datenordner,
  `agent.local.json`). Sie gehören nicht in ein Repository. Lege den Datenordner außerhalb des Projekts an.
- Ändere vor dem ersten Start das Standardpasswort.
- Betreibe die Web-App über HTTPS oder in einem geschützten Netz.
- Deaktiviere das WordPress-Plugin nach dem Import (siehe Warnung oben).

Sicherheitslücken bitte wie in [SECURITY.md](SECURITY.md) beschrieben melden.

## Lizenz

Copyright (c) 2026 Roland Brunner. Lizenziert unter der [GNU Affero General Public License v3.0 only](LICENSE)
(SPDX: `AGPL-3.0-only`). Das gilt auch für den Windows-Agenten und das WordPress-Plugin.

Mitgelieferte Bibliotheken unter `ExtendedGhostAdmin/wwwroot/lib/` behalten ihre eigenen Lizenzen.
