// Copyright (c) 2026 Roland Brunner
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace ExtendedGhostAdmin.Tests;

/// <summary>
/// Startet die echte App in einem eigenen Temp-Verzeichnis mit erfundenen Zugangsdaten.
/// So prüft der Test die Verdrahtung in Program.cs und berührt weder echte Konfiguration noch Blogs.
/// </summary>
public sealed class RunningAppFixture : IAsyncLifetime
{
    public static readonly byte[] ImageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ega-start-image-" + Guid.NewGuid().ToString("N"));
    private Process? _app;

    public HttpClient Client { get; } = new(new HttpClientHandler { AllowAutoRedirect = false });

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        Directory.CreateDirectory(Path.Combine(_root, "wwwroot"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "start.jpg"), ImageBytes);
        await File.WriteAllTextAsync(Path.Combine(_root, "appsettings.json"),
            """{ "AppSettings": { "Password": "erfundenes-testpasswort" }, "WpImport": { "Mode": "Off" } }""");
        await File.WriteAllTextAsync(Path.Combine(_root, "ghost-instances.json"), """{ "instances": [] }""");
        await File.WriteAllTextAsync(Path.Combine(_root, "logs", "test.txt"), "erfundenes Protokoll");

        int port = FreePort();
        Client.BaseAddress = new Uri($"http://127.0.0.1:{port}");

        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root };
        start.ArgumentList.Add(typeof(ExtendedGhostAdmin.Services.AuthService).Assembly.Location);
        start.ArgumentList.Add($"--contentRoot={_root}");
        start.ArgumentList.Add($"--urls={Client.BaseAddress}");
        start.ArgumentList.Add("--environment=Production");
        _app = Process.Start(start)!;

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (_app.HasExited)
                throw new InvalidOperationException($"Die App ist beim Start beendet worden (Code {_app.ExitCode}).");
            try
            {
                using var response = await Client.GetAsync("/login");
                return;
            }
            catch (HttpRequestException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        if (_app is { HasExited: false })
        {
            _app.Kill(entireProcessTree: true);
            await _app.WaitForExitAsync();
        }
        _app?.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

public class StartImageTests(RunningAppFixture app) : IClassFixture<RunningAppFixture>
{
    [Theory]
    [InlineData("/start-image/appsettings.json")]
    [InlineData("/start-image/ghost-instances.json")]
    [InlineData("/start-image/logs/test.txt")]
    public async Task StartImage_WhenOtherFileInAppFolder_IsNotServed(string path)
    {
        using var response = await app.Client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task StartImage_WithoutLogin_ServesStartJpg()
    {
        using var response = await app.Client.GetAsync("/start-image/start.jpg");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(RunningAppFixture.ImageBytes, await response.Content.ReadAsByteArrayAsync());
    }
}
