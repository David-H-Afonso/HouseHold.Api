using System.Text.Json.Serialization;

namespace Watchboard.Api.Contracts;

public sealed record KomgaConnectionDto(string? Origin, bool Connected, bool ManagedByEnvironment = false);
public sealed record ConfigureKomgaServer(string? Origin);
public sealed record KomgaSeriesDto(string Id, string Title, int BookCount, string Url);
public sealed record KomgaReadingDto(string SeriesId, string SeriesTitle, string SeriesUrl, string? LatestLabel, string? LatestBookTitle,
    DateTimeOffset? LastSuccessAt, string? Error);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ConnectKomga
{
    public string? ApiKey { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkKomgaSeries(string? SeriesId);
