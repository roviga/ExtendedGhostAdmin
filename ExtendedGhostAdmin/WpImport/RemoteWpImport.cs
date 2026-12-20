using Microsoft.AspNetCore.SignalR;
using WpImportCore;

namespace ExtendedGhostAdmin.WpImport;

/// <summary>
/// WP-Import über den Agenten am PC: Befehle gehen per SignalR an den Agenten, der Zustand und neue
/// Protokollzeilen kommen von dort zurück. WP-JSON, Bilder und Medien bleiben so am PC.
/// </summary>
public class RemoteWpImport(IHubContext<WpImportAgentHub> hub, ILogger<RemoteWpImport> logger) : IWpImport
{
    private const int MaxLines = 3000;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly List<string> _lines = new();
    private string _currentLine = "";
    private string? _connectionId;
    private ImportState _state = new();

    public bool IsAvailable => _connectionId != null;

    public string? UnavailableReason => IsAvailable ? null
        : "Der WP-Import-Agent am PC ist nicht verbunden. Bitte am PC den Agenten starten – WP-JSON und Bilder liegen dort.";

    public ImportState State => _state;

    public event Action? Changed;

    public List<string> GetLines(int last = 400)
    {
        lock (_gate)
        {
            var result = _lines.Skip(Math.Max(0, _lines.Count - last)).ToList();
            if (_currentLine.Length > 0) result.Add(_currentLine);
            return result;
        }
    }

    public async Task<ImportCommandResult> ExecuteAsync(ImportCommand command, CancellationToken cancellationToken = default)
    {
        var connectionId = _connectionId;
        if (connectionId == null)
            return ImportCommandResult.Fail(UnavailableReason!);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        try
        {
            return await hub.Clients.Client(connectionId).InvokeAsync<ImportCommandResult>("Execute", command, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "WP-Import-Befehl {Kind} an den Agenten fehlgeschlagen", command.Kind);
            return ImportCommandResult.Fail($"Der Agent hat nicht geantwortet: {ex.Message}");
        }
    }

    // ---- Aufrufe aus dem Hub ----

    internal void Attach(string connectionId, string remoteAddress)
    {
        var previous = Interlocked.Exchange(ref _connectionId, connectionId);
        logger.LogInformation("WP-Import-Agent verbunden von {Address}{Replaced}", remoteAddress, previous != null ? " (ersetzt die bisherige Verbindung)" : "");
        Changed?.Invoke();
    }

    internal void Detach(string connectionId)
    {
        if (Interlocked.CompareExchange(ref _connectionId, null, connectionId) == connectionId)
        {
            logger.LogInformation("WP-Import-Agent getrennt");
            Changed?.Invoke();
        }
    }

    internal bool IsCurrent(string connectionId) => _connectionId == connectionId;

    internal void Apply(ImportUpdate update)
    {
        lock (_gate)
        {
            if (update.Log.Reset) _lines.Clear();
            _lines.AddRange(update.Log.Lines);
            if (_lines.Count > MaxLines) _lines.RemoveRange(0, _lines.Count - MaxLines);
            _currentLine = update.Log.Current;
            _state = update.State;
        }
        Changed?.Invoke();
    }
}
