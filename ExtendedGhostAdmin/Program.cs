using ExtendedGhostAdmin.Components;
using ExtendedGhostAdmin.Data;
using ExtendedGhostAdmin.Models;
using ExtendedGhostAdmin.Services;
using ExtendedGhostAdmin.WpImport;
using WpImportCore;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Logging konfigurieren
var logsDir = Path.Combine(builder.Environment.ContentRootPath, "logs");
if (!Directory.Exists(logsDir))
    Directory.CreateDirectory(logsDir);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    // Console.Out gehört im lokalen Betrieb dem WP-Import (ImporterSession leitet ihn um) – das Log geht deshalb auf stderr
    .WriteTo.Console(standardErrorFromLevel: Serilog.Events.LogEventLevel.Verbose)
    .WriteTo.File(
        Path.Combine(logsDir, "extended-ghost-admin-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
        // UTF-8 mit BOM, damit Editoren Umlaute und griechische Titel nicht als ANSI falsch anzeigen
        encoding: new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true))
    .CreateLogger();

builder.Host.UseSerilog();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Datenbank
var dbPath = Path.Combine(builder.Environment.ContentRootPath, "extended-ghost-admin.db");
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

builder.Services.Configure<AppSettings>(builder.Configuration.GetSection("AppSettings"));
builder.Services.AddSingleton<GhostConfigService>();
builder.Services.AddScoped<GhostApiService>();
builder.Services.AddScoped<ImageAnalyzerService>();
builder.Services.AddScoped<ImageReplacementService>();
builder.Services.AddScoped<ImageDeletionService>();
builder.Services.AddScoped<ImageExportService>();
builder.Services.AddScoped<ImageDatabaseService>();
builder.Services.AddScoped<ExifService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddSingleton<LogService>();
builder.Services.AddHttpClient<GhostApiService>();

// ReiseMapGenerator: Orte per KI (Claude / Ollama Cloud) + OpenStreetMap, Karte als Ghost-Seite
builder.Services.AddSingleton<TravelMapSettingsService>();
builder.Services.AddHttpClient("ollama");
builder.Services.AddHttpClient("nominatim");
builder.Services.AddScoped<LocationAiService>();
builder.Services.AddScoped<TagPlanAiService>();
builder.Services.AddScoped<GeocodingService>();
builder.Services.AddScoped<TravelMapService>();
builder.Services.AddScoped<PostTransferService>();
builder.Services.AddScoped<LinkCheckService>();
builder.Services.AddScoped<PostCategoryService>();

// Social Posts: Entwürfe für Bluesky und Mastodon mit der KI der ReiseMap, gesendet wird nur von Hand
builder.Services.AddSingleton<SocialSettingsService>();
builder.Services.AddHttpClient("social");
builder.Services.AddScoped<SocialPublishService>();
builder.Services.AddScoped<SocialDraftService>();
builder.Services.AddSingleton<SocialWatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SocialWatcher>());

// WP-Import (WordPress → Ghost): eine gemeinsame Sitzung für alle Benutzer, es läuft immer nur ein Ablauf.
// Betriebsart "Agent" (VPS): bedient wird hier, ausgeführt vom Agenten am PC – WP-JSON und Bilder bleiben dort.
// Betriebsart "Local": alles in dieser App (nur wenn sie selbst am PC läuft). "Off": kein Import.
var wpImport = builder.Configuration.GetSection("WpImport").Get<WpImportSettings>() ?? new WpImportSettings();
builder.Services.AddSingleton(wpImport);
builder.Services.AddSingleton<LinkSearchService>();
if (wpImport.IsAgent)
{
    builder.Services.AddSingleton<RemoteWpImport>();
    builder.Services.AddSingleton<IWpImport>(sp => sp.GetRequiredService<RemoteWpImport>());
    // Post-Liste und Protokoll können größer sein als die 32 KB, die SignalR standardmäßig annimmt
    builder.Services.AddSignalR().AddHubOptions<WpImportAgentHub>(options => options.MaximumReceiveMessageSize = 8 * 1024 * 1024);
}
else
{
    // Auch bei "Off" registriert (die Seite zeigt dann nur einen Hinweis); gestartet wird nur bei "Local"
    builder.Services.AddSingleton<LocalWpImport>();
    builder.Services.AddSingleton<IWpImport>(sp => sp.GetRequiredService<LocalWpImport>());
}

// Authentication
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.LogoutPath = "/logout";
        options.AccessDeniedPath = "/access-denied";
        options.ExpireTimeSpan = TimeSpan.FromMinutes(480);
        options.SlidingExpiration = true;
    });

builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

// Upload-Limit erhöhen (für Bildtausch)
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 104857600; // 100 MB
});

var app = builder.Build();

// Welche Version läuft? Nach einem Update am Server im Log prüfbar (Build-Zeitpunkt der Programmdatei)
var programFile = typeof(Program).Assembly.Location;
Log.Information("ExtendedGhostAdmin gestartet – Build vom {BuildTime:dd.MM.yyyy HH:mm} (UTC), Umgebung {Environment}",
    File.Exists(programFile) ? File.GetLastWriteTimeUtc(programFile) : DateTime.MinValue, app.Environment.EnvironmentName);

// Das Standardpasswort steht im öffentlichen Quelltext und wäre ein offenes Tor
var configuredPassword = builder.Configuration["AppSettings:Password"];
if (string.IsNullOrEmpty(configuredPassword) || configuredPassword == ExtendedGhostAdmin.Models.AppSettings.DefaultPassword)
    Log.Warning("AppSettings:Password ist das Standardpasswort. Die Anmeldung bleibt gesperrt, bis ein eigenes Passwort gesetzt ist (appsettings.json oder Umgebungsvariable AppSettings__Password).");

// Datenbank sicherstellen
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    // EnsureCreated ergänzt keine Spalten in einer bestehenden DB – später hinzugekommene nachziehen
    var existingColumns = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('ManagedImages')").ToList();
    foreach (var (column, type) in new[]
    {
        ("Category", "TEXT NULL"),
        ("CategorySecondary", "TEXT NULL"),
        ("HasMultipleCategories", "INTEGER NOT NULL DEFAULT 0"),
        ("Keywords", "TEXT NULL"),
        // Bilderliste aus der Datenbank (seitenweise Abfrage)
        ("FilePath", "TEXT NULL"),
        ("IsOriginal", "INTEGER NOT NULL DEFAULT 0"),
        ("OriginalOf", "TEXT NULL"),
        ("IsExternal", "INTEGER NOT NULL DEFAULT 0"),
        ("IsMissing", "INTEGER NOT NULL DEFAULT 0"),
        ("HasFeatureUse", "INTEGER NOT NULL DEFAULT 0"),
        ("HasContentUse", "INTEGER NOT NULL DEFAULT 0"),
        ("HasTagUse", "INTEGER NOT NULL DEFAULT 0"),
        ("UsagesJson", "TEXT NULL")
    })
    {
        if (!existingColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
        {
            // Spaltennamen sind feste Werte aus der Liste oben
            var sql = $"ALTER TABLE ManagedImages ADD COLUMN {column} {type}";
            db.Database.ExecuteSqlRaw(sql);
        }
    }

    // ReiseMapGenerator: Tabelle für die Orte der Beiträge (EnsureCreated legt in einer bestehenden DB keine neuen Tabellen an)
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS "PostLocations" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_PostLocations" PRIMARY KEY AUTOINCREMENT,
            "GhostInstanceId" TEXT NOT NULL,
            "PostId" TEXT NOT NULL,
            "PostSlug" TEXT NOT NULL,
            "PostTitle" TEXT NOT NULL,
            "PostUrl" TEXT NULL,
            "PostPublishedAt" TEXT NULL,
            "FeatureImage" TEXT NULL,
            "PlaceName" TEXT NOT NULL,
            "Country" TEXT NULL,
            "Latitude" REAL NOT NULL,
            "Longitude" REAL NOT NULL,
            "Source" TEXT NOT NULL,
            "Confidence" REAL NULL,
            "Reason" TEXT NULL,
            "IsConfirmed" INTEGER NOT NULL,
            "SortOrder" INTEGER NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "UpdatedAt" TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS "IX_PostLocations_GhostInstanceId_PostId" ON "PostLocations" ("GhostInstanceId", "PostId");
        """);

    // Social Posts: ein Entwurf je Beitrag
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS "SocialDrafts" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_SocialDrafts" PRIMARY KEY AUTOINCREMENT,
            "GhostInstanceId" TEXT NOT NULL,
            "PostId" TEXT NOT NULL,
            "PostTitle" TEXT NOT NULL,
            "PostUrl" TEXT NOT NULL,
            "PostPublishedAt" TEXT NULL,
            "FeatureImage" TEXT NULL,
            "Description" TEXT NOT NULL,
            "BlueskyText" TEXT NOT NULL,
            "MastodonText" TEXT NOT NULL,
            "BlueskySentAt" TEXT NULL,
            "BlueskyUrl" TEXT NULL,
            "MastodonSentAt" TEXT NULL,
            "MastodonUrl" TEXT NULL,
            "Done" INTEGER NOT NULL,
            "CreatedAt" TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_SocialDrafts_GhostInstanceId_PostId" ON "SocialDrafts" ("GhostInstanceId", "PostId");
        """);
}

// WP-Import lokal: Datenordner des Importers (config.txt, ghostPosts/, images/, media/ ...).
// Reihenfolge: Einstellung "WpImport:DataDir" (appsettings oder --WpImport:DataDir=...), sonst der Ordner
// des Konsolenprogramms (falls dort schon gearbeitet wurde), sonst ein eigener Ordner "wp-import-data".
if (wpImport.IsAgent)
{
    if (string.IsNullOrWhiteSpace(wpImport.AgentKey))
        Log.Warning("WP-Import über Agent: WpImport:AgentKey ist leer – kein Agent kann sich verbinden");
    else
        Log.Information("WP-Import über den Agenten am PC (Endpunkt {Path})", WpImportAgentHub.Path);
}
else if (wpImport.IsLocal)
{
    var importDataDir = wpImport.DataDir;
    if (string.IsNullOrWhiteSpace(importDataDir))
    {
        var consoleDir = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "CSharpGhostImporter", "bin", "Debug", "net8.0"));
        importDataDir = File.Exists(Path.Combine(consoleDir, "config.txt"))
            ? consoleDir
            : Path.Combine(app.Environment.ContentRootPath, "wp-import-data");
    }
    wpImport.DataDir = Path.GetFullPath(importDataDir);
    Directory.CreateDirectory(wpImport.DataDir);
    app.Services.GetRequiredService<LocalWpImport>().Start(wpImport.DataDir);
    Log.Information("WP-Import lokal, Datenordner: {DataDir}", wpImport.DataDir);
}
else
{
    Log.Information("WP-Import ausgeschaltet (WpImport:Mode = Off)");
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();

// Standard wwwroot
app.UseStaticFiles();

// Zusätzlich: start.jpg aus dem App-Root ausliefern
var rootImagePath = Path.Combine(app.Environment.ContentRootPath, "start.jpg");
if (File.Exists(rootImagePath))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(app.Environment.ContentRootPath),
        RequestPath = "/start-image"
    });
}

// WP-Import-Agent: falscher Schlüssel → 401 schon vor dem Verbindungsaufbau, damit der Agent den Grund klar melden kann
if (wpImport.IsAgent)
{
    app.UseWhen(context => context.Request.Path.StartsWithSegments(WpImportAgentHub.Path), branch => branch.Use(async (context, next) =>
    {
        if (!WpImportAgentHub.IsValidKey(context.Request.Headers[WpImportAgentHub.KeyHeader].ToString(), wpImport.AgentKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        await next();
    }));
}

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Verbindung für den WP-Import-Agenten am PC (meldet sich mit WpImport:AgentKey an, nicht per Login)
if (wpImport.IsAgent)
    app.MapHub<WpImportAgentHub>(WpImportAgentHub.Path);

// Authentication API endpoints
app.MapPost("/auth/login", async (HttpContext context, AuthService authService, ILogger<Program> logger) =>
{
    var form = await context.Request.ReadFormAsync();
    var password = form["password"].ToString();
    var returnUrl = form["returnUrl"].ToString();

    if (string.IsNullOrEmpty(returnUrl))
        returnUrl = "/";

    try
    {
        logger.LogInformation("Benutzer meldet sich an");
        await authService.SignInAsync(context, password);
        logger.LogInformation("Anmeldung erfolgreich");
        return Results.Redirect(returnUrl);
    }
    catch (UnauthorizedAccessException)
    {
        logger.LogWarning("Fehlgeschlagene Anmeldung");
        return Results.Redirect($"/login?errorMessage={Uri.EscapeDataString("Ungültiges Passwort.")}&returnUrl={Uri.EscapeDataString(returnUrl)}");
    }
});

app.MapPost("/auth/logout", async (HttpContext context, AuthService authService, ILogger<Program> logger) =>
{
    logger.LogInformation("Benutzer meldet sich ab");
    await authService.SignOutAsync(context);
    return Results.Redirect("/login");
});

app.Run();

Log.CloseAndFlush();
