namespace ExtendedGhostAdmin.Services;

/// <summary>Prüft regelmäßig die überwachten Blogs auf neue Beiträge und legt dafür Entwürfe an. Gesendet wird hier nichts.</summary>
public class SocialWatcher(
    IServiceScopeFactory scopeFactory,
    SocialSettingsService settingsService,
    GhostConfigService configService,
    ILogger<SocialWatcher> logger) : BackgroundService
{
    /// <summary>Fehler der letzten Prüfung, damit die Seite sie anzeigen kann.</summary>
    public string? LastError { get; private set; }
    public DateTime? LastCheck { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            while (true)
            {
                await CheckAllAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(5, settingsService.Load().CheckMinutes)), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Beim Beenden der App
        }
    }

    private async Task CheckAllAsync(CancellationToken cancellationToken)
    {
        var settings = settingsService.Load();
        var errors = new List<string>();
        foreach (var instance in configService.Load().Instances.Where(i => settings.AccountOf(i.Id).Watch))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SocialDraftService>().CheckNewPostsAsync(instance, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Social Posts: Prüfung von {Instance} fehlgeschlagen", instance.Name);
                errors.Add($"{instance.Name}: {ex.Message}");
            }
        }
        LastError = errors.Count > 0 ? string.Join(" ", errors) : null;
        LastCheck = DateTime.UtcNow;
    }
}
