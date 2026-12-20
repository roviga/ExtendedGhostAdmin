using System.Security.Cryptography;
using System.Text;
using ExtendedGhostAdmin.Models;
using Microsoft.AspNetCore.SignalR;
using WpImportCore;

namespace ExtendedGhostAdmin.WpImport;

/// <summary>
/// Verbindung zum WP-Import-Agenten am PC. Der Agent baut sie selbst auf (am PC muss kein Port offen sein)
/// und meldet sich mit dem gemeinsamen Schlüssel aus "WpImport:AgentKey" an (Header X-Agent-Key).
/// Es ist immer nur ein Agent verbunden; ein neuer ersetzt den alten.
/// </summary>
public class WpImportAgentHub(RemoteWpImport import, WpImportSettings settings, ILogger<WpImportAgentHub> logger) : Hub
{
    public const string Path = "/hubs/wp-import-agent";
    public const string KeyHeader = "X-Agent-Key";

    public override async Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext();
        var address = http?.Connection.RemoteIpAddress?.ToString() ?? "?";

        if (!IsValidKey(http?.Request.Headers[KeyHeader].ToString(), settings.AgentKey))
        {
            logger.LogWarning("WP-Import-Agent mit ungültigem Schlüssel abgewiesen ({Address})", address);
            Context.Abort();
            return;
        }

        import.Attach(Context.ConnectionId, address);
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        import.Detach(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>Der Agent meldet Zustand und neue Protokollzeilen.</summary>
    public void Publish(ImportUpdate update)
    {
        if (import.IsCurrent(Context.ConnectionId))
            import.Apply(update);
    }

    public static bool IsValidKey(string? key, string expected)
    {
        // Ohne eingerichteten Schlüssel darf sich niemand verbinden
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(key))
            return false;

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(expected));
    }
}
