using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WpImportCore;

namespace WpImportAgent;

/// <summary>
/// Startet den WP-Import im Datenordner am PC und hält die Verbindung zur Web-App: Befehle von dort werden hier
/// ausgeführt, Zustand und neue Protokollzeilen gehen zurück. Bricht die Verbindung ab, wird endlos neu verbunden.
/// </summary>
public class AgentWorker(LocalWpImport import, IConfiguration configuration, ILogger<AgentWorker> logger) : BackgroundService
{
    // Muss zu WpImportAgentHub in der Web-App passen
    private const string HubPath = "hubs/wp-import-agent";
    private const string KeyHeader = "X-Agent-Key";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private HubConnection? _connection;
    private volatile bool _publishPending;
    private int _sentEpoch = -1;   // -1 = beim nächsten Mal das ganze Protokoll schicken
    private long _sentTotal;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var section = configuration.GetSection("Agent");
        string serverUrl = section["ServerUrl"]?.Trim() ?? "";
        string agentKey = section["AgentKey"]?.Trim() ?? "";
        string dataDir = section["DataDir"]?.Trim() ?? "";

        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri) || agentKey.Length == 0)
        {
            logger.LogCritical("Agent:ServerUrl und Agent:AgentKey müssen gesetzt sein (agent.local.json oder Kommandozeile).");
            return;
        }

        if (dataDir.Length == 0)
            dataDir = Path.Combine(AppContext.BaseDirectory, "wp-import-data");
        dataDir = Path.GetFullPath(dataDir);
        Directory.CreateDirectory(dataDir);

        import.Start(dataDir);
        logger.LogInformation("WP-Import-Agent gestartet. Datenordner (WP-JSON, Bilder, Medien): {DataDir}", dataDir);

        if (!serverUri.AbsolutePath.EndsWith('/'))
            serverUri = new Uri(serverUri.AbsoluteUri + "/");

        _connection = new HubConnectionBuilder()
            .WithUrl(new Uri(serverUri, HubPath), options => options.Headers[KeyHeader] = agentKey)
            .WithAutomaticReconnect(new RetryForever())
            .Build();

        // Befehle der Web-App ausführen und das Ergebnis zurückgeben
        _connection.On<ImportCommand, ImportCommandResult>("Execute", command => import.ExecuteAsync(command));

        _connection.Reconnecting += error =>
        {
            logger.LogWarning("Verbindung zur Web-App unterbrochen – verbinde neu …");
            return Task.CompletedTask;
        };
        _connection.Reconnected += _ =>
        {
            logger.LogInformation("Wieder mit der Web-App verbunden");
            _sentEpoch = -1;
            SchedulePublish();
            return Task.CompletedTask;
        };

        // Nie aus dem Befehls-Handler heraus senden (der wartet sonst auf sich selbst) – immer im Hintergrund
        import.Changed += SchedulePublish;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _connection.StartAsync(stoppingToken);
                logger.LogInformation("Mit {Server} verbunden – der Import lässt sich jetzt im Web bedienen", serverUri);
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                logger.LogError("Die Web-App weist den Agenten ab: Agent:AgentKey passt nicht zu WpImport:AgentKey am Server. Neuer Versuch in {Seconds} s", RetryDelay.TotalSeconds);
                await Task.Delay(RetryDelay, stoppingToken).ContinueWith(_ => { });
            }
            catch (Exception ex)
            {
                logger.LogWarning("Keine Verbindung zu {Server}: {Message} – neuer Versuch in {Seconds} s", serverUri, ex.Message, RetryDelay.TotalSeconds);
                await Task.Delay(RetryDelay, stoppingToken).ContinueWith(_ => { });
            }
        }

        _sentEpoch = -1;
        SchedulePublish();

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            import.Changed -= SchedulePublish;
            await _connection.DisposeAsync();
        }
    }

    private void SchedulePublish() => _ = Task.Run(PublishAsync);

    /// <summary>Schickt Zustand und neue Protokollzeilen; Änderungen während des Sendens gehen gleich danach raus.</summary>
    private async Task PublishAsync()
    {
        _publishPending = true;
        if (!await _publishGate.WaitAsync(0))
            return;

        try
        {
            while (_publishPending)
            {
                _publishPending = false;
                var connection = _connection;
                if (connection == null || connection.State != HubConnectionState.Connected)
                    return;

                var log = import.GetLogDelta(_sentEpoch, _sentTotal);
                await connection.InvokeAsync("Publish", new ImportUpdate { State = import.State, Log = log });
                _sentEpoch = log.Epoch;
                _sentTotal = log.Total;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Stand konnte nicht an die Web-App gesendet werden: {Message}", ex.Message);
            _sentEpoch = -1;
        }
        finally
        {
            _publishGate.Release();
        }

        // Kam eine Änderung genau zwischen letzter Prüfung und Freigabe, sie nicht liegen lassen
        if (_publishPending && _connection?.State == HubConnectionState.Connected)
            SchedulePublish();
    }

    private sealed class RetryForever : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
            retryContext.PreviousRetryCount switch
            {
                0 => TimeSpan.Zero,
                < 5 => TimeSpan.FromSeconds(2),
                _ => RetryDelay
            };
    }
}
