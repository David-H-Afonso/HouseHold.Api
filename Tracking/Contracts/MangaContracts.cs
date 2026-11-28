using System.Text.Json.Serialization;

namespace Watchboard.Api.Contracts;

public sealed record MangaSearchHit(string SourceId, string Title, string SourceUrl, string? CoverUrl, IReadOnlyList<string> AlternateTitles,
    string? MangaUpUrl = null);
public sealed record MangaSearchGroup(string Provider, IReadOnlyList<MangaSearchHit> Results, string? Error = null);
public sealed record MangaChapter(string Key, string Label, string? Url, DateTimeOffset? PublishedAt);
public sealed record MangaWatchDto(Guid Id, string Provider, string SourceId, string Title, string SourceUrl, string? CoverUrl,
    MangaChapter? LatestChapter, bool HasNewChapter, DateTimeOffset? LastAttemptAt, DateTimeOffset? LastSuccessAt, string? Error,
    Guid? GroupId = null, KomgaReadingDto? Komga = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FollowManga(string? Provider, string? SourceId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeeMangaChapter(string? ChapterKey);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkMangaSources(IReadOnlyList<Guid>? SourceIds);
