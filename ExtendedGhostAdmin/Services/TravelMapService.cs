using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ExtendedGhostAdmin.Data;
using ExtendedGhostAdmin.Models;
using Microsoft.EntityFrameworkCore;

namespace ExtendedGhostAdmin.Services;

/// <summary>
/// ReiseMapGenerator: Orte der Beiträge per KI vorschlagen, mit OpenStreetMap genau verorten, speichern und
/// als Karte (Leaflet + OpenStreetMap) auf einer eigenen Ghost-Seite veröffentlichen.
/// </summary>
public class TravelMapService(
    AppDbContext db,
    LocationAiService ai,
    GeocodingService geocoding,
    GhostApiService ghostApi,
    TravelMapSettingsService settingsService,
    ILogger<TravelMapService> logger)
{
    public const string SourceOsm = "OpenStreetMap";
    public const string SourceAi = "KI (geschätzt)";
    public const string SourceManual = "Manuell";

    // Weiter weg als das, wird ein OpenStreetMap-Treffer als fraglich markiert
    private const double MaxDeviationKm = 150;

    // Leaflet 1.9.4 aus wwwroot/lib/leaflet (Prüfsummen gegen das Original geprüft), als Ressource eingebettet:
    // Die Kartenseite enthält Leaflet selbst, damit gesperrte CDNs (unpkg) die Karte nicht verhindern.
    // Ghost nimmt keine JS/CSS-Uploads an, deshalb steht alles direkt in der HTML-Karte.
    private static readonly Lazy<string> LeafletJs = new(() => ReadLeaflet("leaflet.js"));
    private static readonly Lazy<string> LeafletCss = new(() =>
        // Bilder im Stylesheet (Ebenen-Symbole, Marker) als data:-URLs – neben der Seite gibt es keinen Ordner images/
        System.Text.RegularExpressions.Regex.Replace(ReadLeaflet("leaflet.css"), @"url\(images/([a-z0-9-]+\.png)\)",
            m => $"url({LeafletImage(m.Groups[1].Value)})"));

    private static string ReadLeaflet(string name)
    {
        using var stream = typeof(TravelMapService).Assembly.GetManifestResourceStream("leaflet/" + name)
                           ?? throw new InvalidOperationException($"Leaflet-Datei {name} fehlt im Programm.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string LeafletImage(string name)
    {
        using var stream = typeof(TravelMapService).Assembly.GetManifestResourceStream("leaflet/images/" + name)
                           ?? throw new InvalidOperationException($"Leaflet-Bild {name} fehlt im Programm.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return "data:image/png;base64," + Convert.ToBase64String(memory.ToArray());
    }

    /// <summary>Alle Orte der Instanz – ungetrackt, damit Bearbeitungen in der Oberfläche erst beim Speichern wirken.</summary>
    public Task<List<PostLocation>> GetLocationsAsync(string instanceId) =>
        db.PostLocations.AsNoTracking().Where(l => l.GhostInstanceId == instanceId)
            .OrderBy(l => l.PostId).ThenBy(l => l.SortOrder).ThenBy(l => l.Id)
            .ToListAsync();

    /// <summary>
    /// Lässt die KI die Orte des Beitrags bestimmen, schlägt sie in OpenStreetMap nach und speichert sie als Vorschläge.
    /// Bisherige, noch nicht bestätigte Vorschläge des Beitrags werden ersetzt; bestätigte Orte bleiben.
    /// </summary>
    public async Task<List<PostLocation>> SuggestAsync(GhostInstance instance, GhostPost post, CancellationToken cancellationToken = default, string? hint = null)
    {
        var settings = settingsService.Load();
        var places = await ai.SuggestAsync(post, cancellationToken, hint);

        var existing = await db.PostLocations.Where(l => l.GhostInstanceId == instance.Id && l.PostId == post.Id).ToListAsync(cancellationToken);
        db.PostLocations.RemoveRange(existing.Where(l => !l.IsConfirmed));
        var confirmed = existing.Where(l => l.IsConfirmed).ToList();

        var created = new List<PostLocation>();
        int order = confirmed.Count == 0 ? 0 : confirmed.Max(l => l.SortOrder) + 1;
        foreach (var place in places)
        {
            // Schon bestätigt (gleicher Name) → nicht erneut nachschlagen
            if (confirmed.Any(c => string.Equals(c.PlaceName, place.Name, StringComparison.OrdinalIgnoreCase)))
                continue;

            var location = NewLocation(instance, post);
            location.PlaceName = place.Name;
            location.Country = place.Country;
            location.Confidence = place.Confidence;
            location.Reason = place.Reason;
            (location.Latitude, location.Longitude) = (place.Latitude, place.Longitude);
            location.Source = SourceAi;

            if (settings.UseGeocoding)
                await ApplyGeocodingAsync(location, place, cancellationToken);

            // Liegt ein bestätigter oder eben vorgeschlagener Ort (fast) an derselben Stelle → kein Doppel
            if (confirmed.Concat(created).Any(c => GeocodingService.DistanceKm(c.Latitude, c.Longitude, location.Latitude, location.Longitude) < 2))
                continue;

            location.SortOrder = order++;
            created.Add(location);
        }

        db.PostLocations.AddRange(created);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("ReiseMap: {Count} Vorschläge für \"{Title}\" gespeichert", created.Count, post.Title);
        return created;
    }

    // Genaue Koordinaten aus OpenStreetMap: unter mehreren Treffern der zur KI-Schätzung nächste
    private async Task ApplyGeocodingAsync(PostLocation location, PlaceSuggestion place, CancellationToken cancellationToken)
    {
        var queries = new[] { place.Query, string.Join(", ", new[] { place.Name, place.Country }.Where(s => s.Length > 0)) }
            .Where(q => q.Trim().Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var query in queries)
        {
            var hits = await geocoding.SearchAsync(query, 5, cancellationToken);
            if (hits.Count == 0) continue;

            var best = hits.MinBy(h => GeocodingService.DistanceKm(h.Latitude, h.Longitude, place.Latitude, place.Longitude))!;
            double distance = GeocodingService.DistanceKm(best.Latitude, best.Longitude, place.Latitude, place.Longitude);
            (location.Latitude, location.Longitude) = (best.Latitude, best.Longitude);
            location.Source = SourceOsm;
            if (distance > MaxDeviationKm)
                location.Reason = $"{location.Reason} – Bitte prüfen: OpenStreetMap („{best.DisplayName}“) liegt {distance:0} km von der KI-Schätzung entfernt.".Trim(' ', '–');
            return;
        }
    }

    public async Task<PostLocation> AddManualAsync(GhostInstance instance, GhostPost post, string placeName, double latitude, double longitude)
    {
        int order = await db.PostLocations.Where(l => l.GhostInstanceId == instance.Id && l.PostId == post.Id)
            .Select(l => (int?)l.SortOrder).MaxAsync() ?? -1;

        var location = NewLocation(instance, post);
        location.PlaceName = placeName.Trim();
        (location.Latitude, location.Longitude) = (latitude, longitude);
        location.Source = SourceManual;
        location.IsConfirmed = true;
        location.SortOrder = order + 1;
        db.PostLocations.Add(location);
        await db.SaveChangesAsync();
        return location;
    }

    /// <summary>Speichert Änderungen an einem Ort (Name, Koordinaten, Bestätigung).</summary>
    public async Task UpdateAsync(PostLocation changed)
    {
        var location = await db.PostLocations.FindAsync(changed.Id) ?? throw new InvalidOperationException("Ort nicht gefunden.");
        bool moved = Math.Abs(location.Latitude - changed.Latitude) > 1e-7 || Math.Abs(location.Longitude - changed.Longitude) > 1e-7;
        location.PlaceName = changed.PlaceName.Trim();
        location.Country = changed.Country;
        location.Latitude = changed.Latitude;
        location.Longitude = changed.Longitude;
        location.IsConfirmed = changed.IsConfirmed;
        if (moved) location.Source = SourceManual;
        location.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    /// <summary>Löscht alle Orte eines Beitrags – bestätigte und Vorschläge – und liefert ihre Anzahl.</summary>
    public async Task<int> DeleteAllOfPostAsync(string instanceId, string postId)
    {
        var locations = await db.PostLocations.Where(l => l.GhostInstanceId == instanceId && l.PostId == postId).ToListAsync();
        db.PostLocations.RemoveRange(locations);
        await db.SaveChangesAsync();
        return locations.Count;
    }

    public async Task DeleteAsync(int id)
    {
        var location = await db.PostLocations.FindAsync(id);
        if (location == null) return;
        db.PostLocations.Remove(location);
        await db.SaveChangesAsync();
    }

    /// <summary>Titel, Adresse und Bild der gespeicherten Orte an den aktuellen Stand der Beiträge anpassen.</summary>
    public async Task RefreshPostDataAsync(string instanceId, IEnumerable<GhostPost> posts)
    {
        var byId = posts.ToDictionary(p => p.Id);
        foreach (var location in await db.PostLocations.Where(l => l.GhostInstanceId == instanceId).ToListAsync())
        {
            if (!byId.TryGetValue(location.PostId, out var post)) continue;
            location.PostTitle = post.Title;
            location.PostSlug = post.Slug;
            location.PostUrl = post.Url;
            location.PostPublishedAt = post.PublishedAt;
            location.FeatureImage = post.FeatureImage;
        }
        await db.SaveChangesAsync();
    }

    // ---- Ghost-Seite mit der Karte ----

    /// <summary>
    /// Erzeugt die Kartenseite aus allen bestätigten Orten und speichert sie in Ghost. Eine neue Seite entsteht als
    /// Entwurf (zum Prüfen in Ghost), eine vorhandene behält ihren Status.
    /// </summary>
    public async Task<GhostPageInfo> PublishMapAsync(GhostInstance instance)
    {
        var settings = settingsService.Load();
        var locations = (await GetLocationsAsync(instance.Id)).Where(l => l.IsConfirmed).ToList();
        if (locations.Count == 0)
            throw new InvalidOperationException("Es gibt noch keine bestätigten Orte für die Karte.");

        string slug = string.IsNullOrWhiteSpace(settings.MapPageSlug) ? "reisekarte" : settings.MapPageSlug.Trim();
        string title = string.IsNullOrWhiteSpace(settings.MapPageTitle) ? "Reisekarte" : settings.MapPageTitle.Trim();

        var existing = await ghostApi.FindPageBySlugAsync(instance, slug);
        return await ghostApi.SavePageAsync(instance, existing, title, slug, BuildMapHtml(locations, settings));
    }

    /// <summary>HTML der Kartenseite: eine HTML-Karte mit Leaflet, OpenStreetMap-Kacheln und den Orten als Daten.</summary>
    public static string BuildMapHtml(IEnumerable<PostLocation> locations, TravelMapSettings settings)
    {
        // Pro Ort ein Eintrag; Text wird im Browser per textContent gesetzt (kein HTML aus den Daten)
        var data = locations
            .OrderBy(l => l.PostPublishedAt ?? DateTime.MaxValue).ThenBy(l => l.SortOrder)
            .Select(l => new
            {
                lat = Math.Round(l.Latitude, 6),
                lng = Math.Round(l.Longitude, 6),
                place = l.PlaceName,
                title = l.PostTitle,
                url = l.PostUrl ?? "",
                date = l.PostPublishedAt?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "",
                image = l.FeatureImage ?? ""
            });

        // Der Standard-Encoder maskiert <, > und &, damit kann nichts aus den Daten das <script> beenden
        string json = JsonSerializer.Serialize(data);
        int height = Math.Clamp(settings.MapHeight, 250, 1500);

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(settings.MapIntro))
            sb.Append("<p>").Append(WebUtility.HtmlEncode(settings.MapIntro.Trim())).Append("</p>\n");

        sb.Append("<!--kg-card-begin: html-->\n");
        sb.Append($$"""
            <div id="reisekarte" class="reisekarte" style="height:{{height}}px;width:100%;border-radius:8px;"></div>
            <style>{{LeafletCss.Value}}</style>
            <script>{{LeafletJs.Value}}</script>
            <script>
            (function () {
              var orte = {{json}};
              function start() {
                if (!window.L) { setTimeout(start, 100); return; }
                // Marker-Bilder eingebettet: Leaflet sucht sie sonst im Ordner images/ neben dem Stylesheet
                var symbol = L.icon({
                  iconUrl: '{{LeafletImage("marker-icon.png")}}',
                  iconRetinaUrl: '{{LeafletImage("marker-icon-2x.png")}}',
                  shadowUrl: '{{LeafletImage("marker-shadow.png")}}',
                  iconSize: [25, 41], iconAnchor: [12, 41], popupAnchor: [1, -34], tooltipAnchor: [16, -28], shadowSize: [41, 41]
                });
                var karte = L.map('reisekarte', { scrollWheelZoom: false });
                L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
                  maxZoom: 19,
                  // OpenStreetMap verlangt die Absenderseite (Referer). Ghost Admin (Vorschau) unterdrückt sie sonst → 403 „Access blocked“
                  referrerPolicy: 'strict-origin-when-cross-origin',
                  attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>-Mitwirkende'
                }).addTo(karte);
                var punkte = [];
                orte.forEach(function (o) {
                  var box = document.createElement('div');
                  box.className = 'reisekarte__popup';
                  if (o.image) {
                    var bild = document.createElement('img');
                    bild.src = o.image; bild.alt = ''; bild.loading = 'lazy';
                    bild.style.cssText = 'width:100%;max-width:220px;border-radius:4px;display:block;margin-bottom:6px;';
                    box.appendChild(bild);
                  }
                  var ort = document.createElement('strong');
                  ort.textContent = o.place;
                  box.appendChild(ort);
                  box.appendChild(document.createElement('br'));
                  var link = document.createElement(o.url ? 'a' : 'span');
                  if (o.url) link.href = o.url;
                  link.textContent = o.title;
                  box.appendChild(link);
                  if (o.date) {
                    var datum = document.createElement('div');
                    datum.style.cssText = 'font-size:0.85em;opacity:0.7;';
                    datum.textContent = o.date;
                    box.appendChild(datum);
                  }
                  L.marker([o.lat, o.lng], { icon: symbol, title: o.place + ' – ' + o.title }).addTo(karte).bindPopup(box);
                  punkte.push([o.lat, o.lng]);
                });
                if (punkte.length === 1) karte.setView(punkte[0], 10);
                else karte.fitBounds(punkte, { padding: [30, 30] });
                karte.on('click', function () { karte.scrollWheelZoom.enable(); });
              }
              start();
            })();
            </script>
            <noscript><p>Die Reisekarte braucht JavaScript.</p></noscript>

            """);
        sb.Append("<!--kg-card-end: html-->\n");
        return sb.ToString();
    }

    private static PostLocation NewLocation(GhostInstance instance, GhostPost post) => new()
    {
        GhostInstanceId = instance.Id,
        PostId = post.Id,
        PostSlug = post.Slug,
        PostTitle = post.Title,
        PostUrl = post.Url,
        PostPublishedAt = post.PublishedAt,
        FeatureImage = post.FeatureImage,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };
}
