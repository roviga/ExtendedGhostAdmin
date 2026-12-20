// Copyright (c) 2026 Roland Brunner
// SPDX-License-Identifier: AGPL-3.0-only

using ExtendedGhostAdmin.Models;
using ExtendedGhostAdmin.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExtendedGhostAdmin.Tests;

public class AuthServiceTests
{
    private static AuthService Create(string? password)
    {
        var values = new Dictionary<string, string?>();
        if (password is not null) values["AppSettings:Password"] = password;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new AuthService(configuration, NullLogger<AuthService>.Instance);
    }

    [Fact]
    public void ValidatePassword_WhenStandardPassword_RejectsIt()
    {
        var service = Create(AppSettings.DefaultPassword);

        Assert.False(service.ValidatePassword(AppSettings.DefaultPassword));
    }

    [Fact]
    public void ValidatePassword_WhenNoPasswordConfigured_RejectsStandardPassword()
    {
        var service = Create(null);

        Assert.False(service.ValidatePassword(AppSettings.DefaultPassword));
    }

    [Fact]
    public void ValidatePassword_WhenCustomPassword_AcceptsOnlyThatPassword()
    {
        var service = Create("geheim-und-lang-genug");

        Assert.True(service.ValidatePassword("geheim-und-lang-genug"));
        Assert.False(service.ValidatePassword("falsch"));
    }
}
