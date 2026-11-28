using System.Globalization;
using System.Text.RegularExpressions;

namespace Watchboard.Api.Services;

internal static partial class MangaLinks
{
    public const string MangaUp = "mangaup";
    public const string Comikey = "comikey";
    public const string WeebCentral = "weebcentral";
    public const string MangaDex = "mangadex";
    public const string MangaUpdates = "mangaupdates";
    public static IReadOnlyList<string> Providers { get; } = [MangaUp, Comikey, WeebCentral, MangaDex, MangaUpdates];

    public static string? SourceId(string? provider, string? value) => (provider, value) switch
    {
        (WeebCentral, { Length: 26 }) when Ulid().IsMatch(value.ToUpperInvariant()) => value.ToUpperInvariant(),
        (MangaDex, { Length: 36 }) when Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty => id.ToString("D"),
        (MangaUp or Comikey or MangaUpdates, { Length: > 0 and <= 19 }) when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            => id.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    public static string MangaUpUrl(string id) => $"https://global.manga-up.com/manga/{id}";

    public static string? MangaUpId(string? value)
    {
        var uri = SiteUri(value, "global.manga-up.com");
        if (uri is null) return null;
        var match = MangaUpPath().Match(uri.AbsolutePath);
        return match.Success ? SourceId(MangaUp, match.Groups[1].Value) : null;
    }

    public static (string Id, string Url)? ComikeySeries(string? value)
    {
        if (value?.StartsWith("/comics/", StringComparison.Ordinal) == true) value = "https://comikey.com" + value;
        var uri = SiteUri(value, "comikey.com");
        if (uri is null) return null;
        var match = ComikeySeriesPath().Match(uri.AbsolutePath);
        return match.Success ? (match.Groups[1].Value, uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/") : null;
    }

    public static string? ComikeyFeedId(string? value)
    {
        var uri = SiteUri(value, "comikey.com");
        return uri is null ? null : ComikeyFeedIdFromPath(uri.AbsolutePath);
    }

    public static string? ComikeyFeedIdFromPath(string path) =>
        ComikeyRssPath().Match(path) is { Success: true } match ? match.Groups[1].Value : null;

    public static (string Key, string Slug, string Url)? ComikeyChapter(string? value)
    {
        var uri = SiteUri(value, "comikey.com");
        if (uri is null) return null;
        var match = ComikeyChapterPath().Match(uri.AbsolutePath);
        return match.Success ? (match.Groups[2].Value, match.Groups[1].Value, uri.GetLeftPart(UriPartial.Path)) : null;
    }

    public static (string Id, string Url)? WeebSeries(string? value)
    {
        var uri = SiteUri(value, "weebcentral.com");
        if (uri is null) return null;
        var match = WeebSeriesPath().Match(uri.AbsolutePath);
        return match.Success ? (match.Groups[1].Value, uri.GetLeftPart(UriPartial.Path)) : null;
    }

    public static (string Id, string Url)? WeebChapter(string? value)
    {
        var uri = SiteUri(value, "weebcentral.com");
        if (uri is null) return null;
        var match = WeebChapterPath().Match(uri.AbsolutePath);
        return match.Success ? (match.Groups[1].Value, uri.GetLeftPart(UriPartial.Path)) : null;
    }

    public static string? MangaUpdatesSeries(string id, string? value)
    {
        var uri = SiteUri(value, "www.mangaupdates.com") ?? SiteUri(value, "mangaupdates.com");
        if (uri is null) return null;
        var match = MangaUpdatesSeriesPath().Match(uri.AbsolutePath);
        if (!match.Success) return null;
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        long decimalId = 0;
        foreach (var digit in match.Groups[1].Value)
        {
            var valueOfDigit = digits.IndexOf(digit, StringComparison.Ordinal);
            if (decimalId > (long.MaxValue - valueOfDigit) / 36) return null;
            decimalId = decimalId * 36 + valueOfDigit;
        }
        return decimalId.ToString(CultureInfo.InvariantCulture) == id ? uri.GetLeftPart(UriPartial.Path) : null;
    }

    public static string? CoverPath(string provider, string? value)
    {
        var uri = SiteUri(value, CoverHost(provider));
        return uri is not null && CoverUri(provider, uri.AbsolutePath) is not null ? uri.AbsolutePath : null;
    }

    public static string? CoverUrl(string provider, string? path) => path is null ? null : $"{Household.Api.Tracking.TrackingModule.Prefix}/manga/covers/{provider}?path={Uri.EscapeDataString(path)}";

    public static Uri? CoverUri(string provider, string? path)
    {
        if (path is null || path.Length > 120) return null;
        var allowed = provider switch
        {
            Comikey => ComikeyCoverPath().IsMatch(path),
            WeebCentral => WeebCoverPath().IsMatch(path),
            MangaDex => MangaDexCoverPath().IsMatch(path),
            MangaUpdates => MangaUpdatesCoverPath().IsMatch(path),
            _ => false
        };
        return allowed ? new Uri($"https://{CoverHost(provider)}{path}") : null;
    }

    private static string CoverHost(string provider) => provider switch
    {
        Comikey => "media.comikey.com", WeebCentral => "temp.compsci88.com", MangaDex => "uploads.mangadex.org",
        MangaUpdates => "cdn.mangaupdates.com", _ => ""
    };

    private static Uri? SiteUri(string? value, string host) => value is { Length: <= 500 } &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.Host == host && uri.UserInfo.Length == 0 ? uri : null;

    private const string UlidPattern = "[0-7][0-9A-HJKMNP-TV-Z]{25}";
    private const string GuidPattern = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
    private const string OptionalSlug = "(?:/[^/]{1,250})?/?";
    private const string ComikeyId = "[1-9][0-9]{0,18}";
    private const string ComikeySlug = "[a-zA-Z0-9._~%-]{1,250}";
    [GeneratedRegex("\\A/manga/([1-9][0-9]{0,18})(?:/[1-9][0-9]{0,18})?/?\\z")] private static partial Regex MangaUpPath();
    [GeneratedRegex("\\A/comics/" + ComikeySlug + "/(" + ComikeyId + ")/?\\z")] private static partial Regex ComikeySeriesPath();
    [GeneratedRegex("\\A/sapi/comics/(" + ComikeyId + ")/feed\\.rss\\z")] private static partial Regex ComikeyRssPath();
    [GeneratedRegex("\\A/read/(" + ComikeySlug + ")/([a-zA-Z0-9]{1,32})/" + ComikeySlug + "/?\\z")]
    private static partial Regex ComikeyChapterPath();
    [GeneratedRegex("\\A/gazo/(?:240|360|480|600)/(?:webp|jpg|avif)/comics/[a-zA-Z0-9]{1,32}/[a-zA-Z0-9]{1,64}\\.(?:png|jpg|webp|jpeg)\\z")]
    private static partial Regex ComikeyCoverPath();
    [GeneratedRegex("\\A" + UlidPattern + "\\z")] private static partial Regex Ulid();
    [GeneratedRegex("\\A/series/(" + UlidPattern + ")" + OptionalSlug + "\\z")] private static partial Regex WeebSeriesPath();
    [GeneratedRegex("\\A/chapters/(" + UlidPattern + ")/?\\z")] private static partial Regex WeebChapterPath();
    [GeneratedRegex("\\A/series/([0-9a-z]{1,13})" + OptionalSlug + "\\z")] private static partial Regex MangaUpdatesSeriesPath();
    [GeneratedRegex("\\A/cover/(?:small|fallback|normal)/" + UlidPattern + "\\.(?:jpg|webp|png)\\z")] private static partial Regex WeebCoverPath();
    [GeneratedRegex("\\A/covers/" + GuidPattern + "/" + GuidPattern + "\\.(?:jpg|jpeg|png|webp)\\.256\\.jpg\\z")]
    private static partial Regex MangaDexCoverPath();
    [GeneratedRegex("\\A/image/(?:thumb/)?i[0-9]{1,14}\\.(?:jpg|jpeg|png|webp|gif)\\z")]
    private static partial Regex MangaUpdatesCoverPath();
}
