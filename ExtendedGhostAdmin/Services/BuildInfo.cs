// Copyright (c) 2026 Roland Brunner
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;

namespace ExtendedGhostAdmin.Services;

/// <summary>Liefert den Commit-Hash, aus dem die laufende Version gebaut wurde.</summary>
public static class BuildInfo
{
    /// <summary>Kurzer Git-Hash, oder "unbekannt", wenn beim Build keiner ermittelt werden konnte.</summary>
    public static string Commit { get; } = ReadCommit();

    private static string ReadCommit()
    {
        var value = typeof(BuildInfo).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildCommit")?.Value;

        return string.IsNullOrWhiteSpace(value) ? "unbekannt" : value.Trim();
    }
}
