using Microsoft.Extensions.Logging;
using wp2ghost;

namespace WpImportCore;

/// <summary>
/// Der WP-Import im eigenen Prozess: führt die Abläufe des Konsolen-Importers aus und arbeitet im Datenordner
/// dieses Rechners (config.txt, ghostPosts/, images/, media/ ...). Läuft im Agenten am PC oder – im lokalen
/// Betrieb – direkt in der Web-App.
/// </summary>
public class LocalWpImport : IWpImport
{
    private readonly ImporterSession _session;
    private readonly PostCatalog _catalog;
    private int _catalogVersion;
    private int _seenRuns;

    public LocalWpImport(ILogger<ImporterSession> logger)
    {
        _session = new ImporterSession(logger);
        _catalog = new PostCatalog(_session);
        _session.Changed += () =>
        {
            // Nach einem Ablauf haben sich Dateien geändert (abgerufen, archiviert ...)
            if (_session.CompletedRuns != _seenRuns)
            {
                _seenRuns = _session.CompletedRuns;
                Interlocked.Increment(ref _catalogVersion);
            }
            Changed?.Invoke();
        };
    }

    public bool IsStarted { get; private set; }
    public bool IsAvailable => IsStarted;
    public string? UnavailableReason => IsStarted ? null : "Der WP-Import ist nicht gestartet.";
    public event Action? Changed;

    /// <summary>Lädt die Einstellungen aus dem Datenordner und leitet die Konsole in die Sitzung um.</summary>
    public void Start(string dataDir)
    {
        _session.Start(dataDir);
        IsStarted = true;
    }

    public List<string> GetLines(int last = 400) => _session.GetLines(last);

    public LogDelta GetLogDelta(int epoch, long since) => _session.GetLogDelta(epoch, since);

    public ImportState State
    {
        get
        {
            var prompt = _session.Prompt;
            var link = prompt != null ? LinkQuestion.Current : null;
            return new ImportState
            {
                DataDir = _session.DataDir,
                MachineName = Environment.MachineName,
                IsBusy = _session.IsBusy,
                CurrentTask = _session.CurrentTask,
                Prompt = prompt,
                Link = link == null ? null : new LinkQuestionInfo(link.Text, link.Href, link.Reason),
                WpBaseUrl = Importer.WpBaseUrl,
                HasWpExportKey = Importer.WpExportKey.Length > 0,
                MaxPosts = Importer.MaxPosts,
                OutputZipPath = Importer.OutputZipPath,
                GhostTargets = Importer.GhostTargets.Select((t, i) => new GhostTargetInfo
                {
                    Name = t.Name,
                    Url = t.Url,
                    Label = Importer.GhostLabel(i),
                    HasKey = t.AdminApiKey.Length > 0,
                    KeyFingerprint = KeyFingerprint.Of(t.AdminApiKey),
                    IsConfigured = t.IsConfigured
                }).ToList(),
                ActiveGhost = Importer.ActiveGhost,
                GhostConfigured = GhostApi.IsConfigured(),
                GhostCheckedAt = _catalog.GhostCheckedAt,
                CatalogVersion = _catalogVersion
            };
        }
    }

    public Task<ImportCommandResult> ExecuteAsync(ImportCommand command, CancellationToken cancellationToken = default)
    {
        if (!IsStarted)
            return Task.FromResult(ImportCommandResult.Fail("Der WP-Import ist nicht gestartet."));

        // Kategorien kommen live von WordPress – der einzige Befehl, der auf das Netz wartet
        if (command.Kind == ImportCommandKind.LoadCategories)
            return LoadCategoriesAsync();
        if (command.Kind == ImportCommandKind.LoadStatistics)
            return LoadStatisticsAsync();

        try
        {
            return Task.FromResult(Execute(command));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ImportCommandResult.Fail(ex.Message));
        }
    }

    // Fragt WordPress und Ghost ab – dauert ein paar Sekunden, darum nur auf Anforderung
    private static async Task<ImportCommandResult> LoadStatisticsAsync()
    {
        try
        {
            return new ImportCommandResult { Statistics = await ImportStatistics.ComputeAsync() };
        }
        catch (Exception ex)
        {
            return ImportCommandResult.Fail($"Statistik konnte nicht erstellt werden: {ex.Message}");
        }
    }

    private static async Task<ImportCommandResult> LoadCategoriesAsync()
    {
        try
        {
            return new ImportCommandResult { Categories = await PostFetcher.GetCategoriesAsync(Importer.WpBaseUrl) };
        }
        catch (Exception ex)
        {
            return ImportCommandResult.Fail($"Kategorien konnten nicht geladen werden: {ex.Message}");
        }
    }

    private ImportCommandResult Execute(ImportCommand command)
    {
        string activeLabel = Importer.GhostLabel(Importer.ActiveGhost);

        switch (command.Kind)
        {
            case ImportCommandKind.Fetch:
            {
                var categories = command.Categories.Count > 0 ? command.Categories : null;
                string name = categories == null ? "Abruf von WordPress" : $"Abruf von WordPress ({categories.Count} Kategorie(n))";
                return Started(_session.Run(name, () => PostFetcher.FetchFromWordPressAsync(Importer.WpBaseUrl, Importer.MaxPosts, categories)));
            }

            case ImportCommandKind.Send:
            {
                var posts = Rows(command.WpIds, archived: false).OrderBy(r => r.WpId).Select(r => (r.Path, r.WpId)).ToList();
                if (posts.Count == 0) return ImportCommandResult.Fail("Keine offenen Posts ausgewählt.");
                return Started(_session.Run($"Senden an {activeLabel} ({posts.Count} Post(s))", () => Importer.SendPostsAsync(posts)));
            }

            case ImportCommandKind.Check:
                return Started(_session.Run("Prüfen & korrigieren", () => PostChecker.RunAsync(Importer.BaseDir)));

            case ImportCommandKind.Compare:
                return Started(_session.Run($"Abgleich mit {activeLabel}", () => _catalog.CompareWithGhostAsync()));

            case ImportCommandKind.ResetProcessed:
                return Started(_session.Run("Abgefragte Beiträge zurücksetzen", () => { PostFetcher.ClearProcessedPosts(); return Task.CompletedTask; }));

            case ImportCommandKind.Answer:
                _session.Answer(command.Texts.FirstOrDefault() ?? "");
                return ImportCommandResult.Ok();

            case ImportCommandKind.AnswerMany:
                _session.AnswerMany(command.Texts.ToArray());
                return ImportCommandResult.Ok();

            case ImportCommandKind.Cancel:
                _session.Cancel();
                return ImportCommandResult.Ok();

            case ImportCommandKind.ClearLog:
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs kann das Protokoll nicht geleert werden.");
                _session.ClearLog();
                return ImportCommandResult.Ok();

            case ImportCommandKind.SwitchGhost:
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs kann die Ghost-Instanz nicht gewechselt werden.");
                Importer.SwitchGhost(command.Index);
                // Der Abgleich der Liste gilt für die andere Instanz nicht mehr
                _catalog.ResetGhostState();
                return CatalogChanged(0);

            case ImportCommandKind.SaveSettings:
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs können die Einstellungen nicht gespeichert werden.");
                if (command.Settings == null) return ImportCommandResult.Fail("Keine Einstellungen übergeben.");
                ApplySettings(command.Settings);
                // Neue Adresse oder neuer Schlüssel: der letzte Abgleich passt womöglich nicht mehr
                _catalog.ResetGhostState();
                return CatalogChanged(0);

            case ImportCommandKind.LoadRows:
                return new ImportCommandResult { Rows = _catalog.Load() };

            case ImportCommandKind.Archive:
            {
                int moved = _catalog.Archive(Rows(command.WpIds, archived: false));
                Console.WriteLine($"{moved} Post(s) archiviert.");
                return CatalogChanged(moved);
            }

            case ImportCommandKind.Restore:
            {
                int moved = _catalog.Restore(Rows(command.WpIds, archived: true));
                Console.WriteLine($"{moved} Post(s) aus dem Archiv zurückgeholt.");
                return CatalogChanged(moved);
            }

            case ImportCommandKind.SyncGhostTarget:
            {
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs können die Ghost-Zugangsdaten nicht geändert werden.");
                var sync = command.GhostTarget;
                if (sync == null || sync.Index < 0 || sync.Index >= Importer.GhostTargets.Length)
                    return ImportCommandResult.Fail("Ungültiger Platz für die Ghost-Instanz.");
                if (!Uri.TryCreate(sync.Url.Trim(), UriKind.Absolute, out _) || !sync.AdminApiKey.Contains(':'))
                    return ImportCommandResult.Fail("Ghost-URL oder Admin-API-Schlüssel (Format id:secret) fehlen.");

                var target = Importer.GhostTargets[sync.Index];
                target.Name = sync.Name.Trim();
                target.Url = sync.Url.Trim().TrimEnd('/');
                target.AdminApiKey = sync.AdminApiKey.Trim();
                if (!string.IsNullOrWhiteSpace(sync.ContentApiKey)) target.ContentApiKey = sync.ContentApiKey.Trim();
                Importer.ApplySettings();
                // Neue Zugangsdaten: der letzte Abgleich mit Ghost gilt nicht mehr
                _catalog.ResetGhostState();
                Console.WriteLine($"Ghost-Instanz {sync.Index + 1} aus dem Web-Admin übernommen: {target.Name} ({target.Url})");
                return CatalogChanged(0);
            }

            case ImportCommandKind.LoadRules:
                return LoadRules();

            case ImportCommandKind.SaveRules:
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs können die Importregeln nicht geändert werden.");
                if (command.Rules == null) return ImportCommandResult.Fail("Keine Importregeln übergeben.");
                ImportRules.Apply(command.Rules);
                Console.WriteLine("Importregeln gespeichert.");
                // Ignorierte Kategorien wirken sich auf die Post-Liste aus
                CatalogChanged(0);
                return LoadRules();

            case ImportCommandKind.SaveLinkDecision:
            {
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs können Link-Entscheidungen nicht geändert werden.");
                var decision = command.LinkDecision;
                if (decision == null || decision.LinkHref.Length == 0) return ImportCommandResult.Fail("Keine Link-Entscheidung übergeben.");
                if (decision.Decision is not ("keep" or "delete" or "edit")) return ImportCommandResult.Fail("Unbekannte Entscheidung.");
                if (decision.Decision == "edit" && string.IsNullOrWhiteSpace(decision.NewUrl)) return ImportCommandResult.Fail("Für „ersetzen“ wird eine neue Adresse bzw. ein neuer Text gebraucht.");
                LinkDecisionManager.SaveDecision(decision.LinkText, decision.LinkHref, decision.Decision, decision.Decision == "edit" ? decision.NewUrl!.Trim() : null);
                return LoadRules();
            }

            case ImportCommandKind.DeleteLinkDecision:
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs können Link-Entscheidungen nicht geändert werden.");
                if (command.LinkDecision == null) return ImportCommandResult.Fail("Keine Link-Entscheidung übergeben.");
                LinkDecisionManager.Delete(command.LinkDecision.LinkText, command.LinkDecision.LinkHref);
                return LoadRules();

            case ImportCommandKind.SaveSlugAssignment:
            {
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs können Slug-Zuordnungen nicht geändert werden.");
                var assignment = command.SlugAssignment;
                string slug = assignment?.GhostSlug.Trim() ?? "";
                if (assignment == null || slug.Length == 0 || slug.Contains('|')) return ImportCommandResult.Fail("Bitte einen gültigen Ghost-Slug angeben.");
                if (assignment.WpId < 0) return ImportCommandResult.Fail("Ungültige WordPress-ID.");
                if (assignment.WpId == 0) SlugAssignments.Ignore(slug);
                else SlugAssignments.Assign(slug, assignment.WpId);
                // Der Ghost-Status der Post-Liste hängt an den Zuordnungen
                CatalogChanged(0);
                return LoadRules();
            }

            case ImportCommandKind.DeleteSlugAssignment:
                if (_session.IsBusy) return ImportCommandResult.Fail("Während eines Ablaufs können Slug-Zuordnungen nicht geändert werden.");
                if (command.SlugAssignment == null) return ImportCommandResult.Fail("Keine Slug-Zuordnung übergeben.");
                SlugAssignments.Remove(command.SlugAssignment.GhostSlug);
                CatalogChanged(0);
                return LoadRules();

            default:
                return ImportCommandResult.Fail($"Unbekannter Befehl: {command.Kind}");
        }
    }

    /// <summary>Importregeln, Link-Entscheidungen und Slug-Zuordnungen der aktiven Ghost-Instanz.</summary>
    private ImportCommandResult LoadRules()
    {
        var titles = _catalog.Load().ToDictionary(r => r.WpId, r => r.Title);
        return new ImportCommandResult
        {
            Rules = ImportRules.Current,
            LinkDecisions = LinkDecisionManager.GetAll(),
            SlugAssignments = SlugAssignments.GetAll().Select(a => new SlugAssignmentInfo
            {
                GhostSlug = a.GhostSlug,
                WpId = a.WpId,
                WpTitle = titles.GetValueOrDefault(a.WpId)
            }).ToList()
        };
    }

    private List<PostRow> Rows(List<int> wpIds, bool archived)
    {
        var ids = wpIds.ToHashSet();
        return _catalog.Load().Where(r => ids.Contains(r.WpId) && r.Archived == archived).ToList();
    }

    private static ImportCommandResult Started(bool started) =>
        started ? ImportCommandResult.Ok() : ImportCommandResult.Fail("Es läuft bereits ein Ablauf.");

    private ImportCommandResult CatalogChanged(int count)
    {
        Interlocked.Increment(ref _catalogVersion);
        Changed?.Invoke();
        return ImportCommandResult.Ok(count);
    }

    private static void ApplySettings(ImportSettingsUpdate settings)
    {
        Importer.WpBaseUrl = settings.WpBaseUrl.Trim();
        if (!string.IsNullOrWhiteSpace(settings.WpExportKey)) Importer.WpExportKey = settings.WpExportKey.Trim();
        Importer.MaxPosts = settings.MaxPosts > 0 ? settings.MaxPosts : -1;
        if (!string.IsNullOrWhiteSpace(settings.OutputZipPath)) Importer.OutputZipPath = settings.OutputZipPath.Trim();

        for (int i = 0; i < Importer.GhostTargets.Length && i < settings.GhostTargets.Count; i++)
        {
            var target = Importer.GhostTargets[i];
            var update = settings.GhostTargets[i];
            target.Name = update.Name.Trim();
            target.Url = update.Url.Trim();
            // Ein leeres Feld lässt den gespeicherten Schlüssel unverändert
            if (!string.IsNullOrWhiteSpace(update.AdminKey)) target.AdminApiKey = update.AdminKey.Trim();
        }
        Importer.ApplySettings();
    }
}
