using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WpImportAgent;
using WpImportCore;

// WP-Import-Agent: führt den WP-Import am PC aus (WP-JSON, Bilder und Medien bleiben hier) und lässt sich über
// die Seite "WP-Import" im ExtendedGhostAdmin bedienen. Er baut die Verbindung selbst auf – am PC muss kein Port offen sein.
//
// Einstellungen (Abschnitt "Agent"): appsettings.json, darüber agent.local.json (nicht in Git) oder Kommandozeile,
// z. B. --Agent:ServerUrl=https://admin.beispiel.at --Agent:AgentKey=... --Agent:DataDir=D:\WpImport
Console.OutputEncoding = System.Text.Encoding.UTF8;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

// agent.local.json ergänzt appsettings.json; die Kommandozeile gilt danach weiterhin vor allem anderen
builder.Configuration.AddJsonFile("agent.local.json", optional: true);
builder.Configuration.AddCommandLine(args);

// Console.Out gehört nach dem Start der Import-Sitzung dem Importer – eigene Meldungen gehen auf stderr
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddSingleton<LocalWpImport>();
builder.Services.AddHostedService<AgentWorker>();

await builder.Build().RunAsync();
