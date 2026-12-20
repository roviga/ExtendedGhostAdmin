// Copyright (c) 2026 Roland Brunner
// SPDX-License-Identifier: AGPL-3.0-only

using ExtendedGhostAdmin.Models;
using ExtendedGhostAdmin.Services;
using Xunit;

namespace ExtendedGhostAdmin.Tests;

public class GhostConfigServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ghost-cfg-").FullName;

    private string ConfigPath => Path.Combine(_dir, "ghost-instances.json");

    private GhostConfigService CreateService() => new(ConfigPath);

    private static GhostInstance Instance(string name) => new() { Name = name, Url = "https://example.invalid" };

    [Fact]
    public void TryAddInstance_WhenFewerThanMax_AddsAndReturnsTrue()
    {
        var service = CreateService();
        var config = service.Load();

        Assert.True(service.TryAddInstance(config, Instance("a")));
        Assert.Single(service.Load().Instances);
    }

    [Fact]
    public void TryAddInstance_WhenAtMax_ReturnsFalseAndKeepsList()
    {
        var service = CreateService();
        var config = service.Load();
        for (int i = 0; i < GhostConfig.MaxInstances; i++)
            Assert.True(service.TryAddInstance(config, Instance($"i{i}")));

        Assert.False(service.TryAddInstance(config, Instance("vierte")));
        Assert.Equal(GhostConfig.MaxInstances, service.Load().Instances.Count);
    }

    [Fact]
    public void Load_WhenJsonInvalid_ReturnsEmptyConfigWithLoadError_AndKeepsFile()
    {
        const string broken = "{ kaputt";
        File.WriteAllText(ConfigPath, broken);

        var config = CreateService().Load();

        Assert.NotNull(config.LoadError);
        Assert.Empty(config.Instances);
        Assert.Equal(broken, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void Save_WhenLoadError_ThrowsAndKeepsFile()
    {
        const string broken = "{ kaputt";
        File.WriteAllText(ConfigPath, broken);
        var service = CreateService();
        var config = service.Load();

        Assert.Throws<InvalidOperationException>(() => service.Save(config));
        Assert.Equal(broken, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void Load_WhenFileHasFourInstances_KeepsAllAndSetsWarning()
    {
        var service = CreateService();
        var four = new GhostConfig();
        for (int i = 0; i < GhostConfig.MaxInstances + 1; i++)
            four.Instances.Add(Instance($"i{i}"));
        service.Save(four);

        var config = CreateService().Load();

        Assert.Equal(GhostConfig.MaxInstances + 1, config.Instances.Count);
        Assert.NotNull(config.Warning);
        Assert.Null(config.LoadError);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
