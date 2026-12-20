// Copyright (c) 2026 Roland Brunner
// SPDX-License-Identifier: AGPL-3.0-only

using ExtendedGhostAdmin.Models;

namespace ExtendedGhostAdmin.Services;

public enum ImageKind
{
    All,
    Feature,
    Content,
    Orphaned,
    Original,
    Tag,
    Category
}

// Filter für die Bildliste; wird vollständig in SQL ausgewertet
public record ImageQuery(
    string InstanceId,
    ImageKind Kind = ImageKind.All,
    string? NameSearch = null,
    string? TitleSearch = null,
    string? AuthorId = null,
    string? Theme = null,
    string? Category = null);

public record ImageCounts(int Total, int Orphaned, int Feature, int Content, int Original, int Tag, int Category);

public record ImagePage(List<GhostImage> Items, int TotalCount);

public record SyncResult(int Total, int Orphaned);
