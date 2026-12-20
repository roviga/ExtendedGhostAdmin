using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace ExtendedGhostAdmin.Services;

/// <summary>Ein Treffer der Ortssuche in OpenStreetMap.</summary>
public record GeocodeResult(string DisplayName, double Latitude, double Longitude);

/// <summary>
/// Ortssuche über OpenStreetMap Nominatim. Hält die Nutzungsrichtlinie ein: höchstens eine Anfrage pro Sekunde,
/// eine aussagekräftige Kennung (User-Agent) und ein Zwischenspeicher, damit gleiche Suchen nicht wiederholt werden.
/// </summary>
public class GeocodingService(IHttpClientFactory httpClientFactory, TravelMapSettingsService settingsService, ILogger<GeocodingService> logger)
{
    private const string Endpoint = "https://nominatim.openstreetmap.org/search";

    private static readonly SemaphoreSlim Throttle = new(1, 1);
    private static DateTime _lastRequest = DateTime.MinValue;
    private static readonly ConcurrentDictionary<string, List<GeocodeResult>> Cache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<List<GeocodeResult>> SearchAsync(string query, int limit = 5, CancellationToken cancellationToken = default)
    {
        query = query.Trim();
        if (query.Length == 0) return new();

        string key = $"{limit}|{query}";
        if (Cache.TryGetValue(key, out var cached)) return cached;

        await Throttle.WaitAsync(cancellationToken);
        try
        {
            var wait = _lastRequest.AddSeconds(1.1) - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken);

            var settings = settingsService.Load();
            var url = $"{Endpoint}?format=jsonv2&limit={limit}&accept-language=de&q={Uri.EscapeDataString(query)}";
            if (!string.IsNullOrWhiteSpace(settings.GeocodingEmail))
                url += $"&email={Uri.EscapeDataString(settings.GeocodingEmail.Trim())}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("ExtendedGhostAdmin-ReiseMapGenerator/1.0");
            using var response = await httpClientFactory.CreateClient("nominatim").SendAsync(request, cancellationToken);
            _lastRequest = DateTime.UtcNow;

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Nominatim antwortet mit {StatusCode} für \"{Query}\"", response.StatusCode, query);
                return new();
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var results = doc.RootElement.EnumerateArray()
                .Select(e => new GeocodeResult(
                    e.GetProperty("display_name").GetString() ?? query,
                    double.Parse(e.GetProperty("lat").GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(e.GetProperty("lon").GetString()!, CultureInfo.InvariantCulture)))
                .ToList();

            Cache[key] = results;
            return results;
        }
        finally
        {
            Throttle.Release();
        }
    }

    /// <summary>Entfernung zweier Punkte in Kilometern (Haversine).</summary>
    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double r = 6371;
        double dLat = (lat2 - lat1) * Math.PI / 180, dLon = (lon2 - lon1) * Math.PI / 180;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * r * Math.Asin(Math.Sqrt(a));
    }
}
