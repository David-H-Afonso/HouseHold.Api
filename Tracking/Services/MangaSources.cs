using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Caching.Memory;
using Watchboard.Api.Contracts;
using static Watchboard.Api.Services.MangaLinks;

namespace Watchboard.Api.Services;

internal sealed record MangaSeries(string Id, string Title, string Url, string? Cover, IReadOnlyList<string> AlternateTitles, string? MangaUpLink = null)
{
    public MangaSearchHit ToHit(string provider) => new(Id, Title, Url, CoverUrl(provider, Cover), AlternateTitles, MangaUpLink);
}

internal sealed record MangaReading(MangaChapter? Latest, string[]? RecentKeys = null);

internal sealed class MangaSources(SourceHttp http, TimeProvider clock) : IDisposable
{
    private const int ResultLimit = 6;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 * 1024 });
    private readonly Dictionary<string, RequestSchedule> schedules = new()
    {
        [MangaUp] = new(TimeSpan.FromSeconds(5)),
        [Comikey] = new(TimeSpan.FromSeconds(1)),
        [WeebCentral] = new(TimeSpan.FromSeconds(10)), // WeebCentral's published crawl delay.
        [MangaDex] = new(TimeSpan.FromMilliseconds(250)),
        [MangaUpdates] = new(TimeSpan.FromSeconds(1))
    };

    public async Task<MangaSearchGroup[]> SearchAsync(string title, CancellationToken token)
    {
        if (MangaUpId(title) is { } id)
        {
            try
            {
                var (series, _) = await ReadMangaUpAsync(id, token);
                return [new(MangaUp, [series.ToHit(MangaUp)])];
            }
            catch (Exception exception) when (SourceFailures.Is(exception, token))
            { return [new(MangaUp, [], SourceFailures.Message(exception))]; }
        }

        var groups = await Task.WhenAll(Providers.Where(provider => provider != MangaUp)
            .Select(provider => SearchProviderAsync(provider, title, token)));
        var dex = groups.Single(group => group.Provider == MangaDex);
        // Use the catalogue's explicit publisher links. A similar title alone is not a match.
        var publisherHits = new List<MangaSearchHit>();
        foreach (var hit in dex.Results)
        {
            if (MangaUpId(hit.MangaUpUrl) is { } publisherId)
                publisherHits.Add(new(publisherId, hit.Title, MangaUpUrl(publisherId), hit.CoverUrl, hit.AlternateTitles));
        }
        var publisher = new MangaSearchGroup(MangaUp, publisherHits.DistinctBy(hit => hit.SourceId).ToArray(), dex.Error is null ? null :
            "No se pudo encontrar el enlace editorial por título. Pega el enlace de Manga UP! para comprobar la ficha.");
        return [publisher, .. groups];
    }

    public async Task<(MangaSeries Series, MangaReading Reading)> FollowAsync(string provider, string id, CancellationToken token)
    {
        if (provider == MangaUp) return await ReadMangaUpAsync(id, token);
        if (provider == Comikey) return await ReadComikeyAsync(id, token);
        if (provider == WeebCentral)
        {
            var (entry, chapter) = await ReadWeebSeriesAsync(id, token);
            return (entry, new(chapter));
        }
        var series = provider == MangaDex ? await FindMangaDexAsync(id, token) : await FindMangaUpdatesAsync(id, token);
        return (series, await LatestAsync(provider, id, token));
    }

    public async Task<MangaReading> LatestAsync(string provider, string id, CancellationToken token) => provider switch
    {
        MangaUp => (await ReadMangaUpAsync(id, token)).Reading,
        Comikey => (await ReadComikeyAsync(id, token)).Reading,
        WeebCentral => new((await ReadWeebSeriesAsync(id, token)).Chapter),
        MangaDex => new(await ReadMangaDexChapterAsync(id, token)),
        MangaUpdates => await ReadMangaUpdatesFeedAsync(id, token),
        _ => throw new SourceException("La fuente de manga no está permitida.")
    };

    public async Task<(byte[] Bytes, string ContentType)> ReadCoverAsync(Uri uri, CancellationToken token)
    {
        if (cache.TryGetValue(uri, out (byte[] Bytes, string ContentType) cover)) return cover;
        cover = await http.MangaCoverAsync(uri, token);
        cache.Set(uri, cover, new MemoryCacheEntryOptions().SetSize(cover.Bytes.Length + 256).SetAbsoluteExpiration(TimeSpan.FromHours(2)));
        return cover;
    }

    private async Task<MangaSearchGroup> SearchProviderAsync(string provider, string title, CancellationToken token)
    {
        var key = (provider, title.ToUpperInvariant());
        if (cache.TryGetValue(key, out MangaSearchGroup? cached) && cached is not null) return cached;
        MangaSearchGroup group;
        try
        {
            var matches = provider switch
            {
                Comikey => await SearchComikeyAsync(title, token),
                WeebCentral => await SearchWeebAsync(title, token),
                MangaDex => await SearchMangaDexAsync(title, token),
                MangaUpdates => await SearchMangaUpdatesAsync(title, token),
                _ => throw new SourceException("La fuente de manga no está permitida.")
            };
            var matchesToShow = matches.DistinctBy(x => x.Id).OrderByDescending(x =>
                    x.Title.Equals(title, StringComparison.OrdinalIgnoreCase) || x.AlternateTitles.Contains(title, StringComparer.OrdinalIgnoreCase))
                .Take(ResultLimit).ToArray();
            if (provider == Comikey)
            {
                // The chapter feed has no cover and its channel link points back to the feed.
                foreach (var match in matchesToShow)
                    cache.Set((Comikey, "series", match.Id), match, new MemoryCacheEntryOptions().SetSize(4 * 1024).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
            }
            group = new(provider, matchesToShow.Select(x => x.ToHit(provider)).ToArray());
        }
        catch (Exception exception) when (SourceFailures.Is(exception, token))
        {
            group = new(provider, [], exception switch
            {
                OperationCanceledException => "La fuente tardó demasiado en responder.",
                SourceException => exception.Message,
                _ => "No se pudo consultar la fuente. Vuelve a intentarlo."
            });
        }
        cache.Set(key, group, new MemoryCacheEntryOptions().SetSize(24 * 1024)
            .SetAbsoluteExpiration(group.Error is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(20)));
        return group;
    }

    private async Task<(MangaSeries Series, MangaReading Reading)> ReadMangaUpAsync(string id, CancellationToken token)
    {
        var url = MangaUpUrl(id);
        // Only the series page is requested. Its initial document contains the public chapter titles and access labels.
        var html = await FetchAsync(MangaUp, url, "text/html", token);
        var page = await new HtmlParser().ParseDocumentAsync(html, token);
        var payload = page.QuerySelector("script#__NEXT_DATA__[type='application/json']")?.TextContent;
        if (string.IsNullOrWhiteSpace(payload)) throw new SourceException("Manga UP! no devolvió su ficha pública.");
        using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 48 });
        var root = json.RootElement;
        var properties = Property(Property(root, "props"), "pageProps");
        var data = Property(properties, "data");
        var title = Text(data, "titleName");
        if (title is null || SourceId(MangaUp, NumberText(properties, "titleId") ?? NumberText(Property(root, "query"), "titleId")) != id)
            throw new SourceException("La ficha de Manga UP! no identifica la serie solicitada.");

        var now = clock.GetUtcNow();
        var chapters = Property(data, "chapters").EnumerateArray().Take(100).ToArray();
        var entries = new List<MangaChapter>();
        var recognised = 0;
        foreach (var item in chapters)
        {
            if (SourceId(MangaUp, NumberText(item, "id")) is not { } key || Text(item, "mainName") is not { Length: <= 450 } name) continue;
            var published = ParseDate(Text(item, "published"));
            var consumption = NumberText(item, "consumptionType");
            var price = Property(item, "price");
            var advance = consumption == "1" && price.ValueKind == JsonValueKind.Number && price.TryGetInt32(out var coins) && coins > 0;
            if (!advance && published is null) continue;
            recognised++;
            if (!advance && published > now) continue;
            entries.Add(new(key, advance ? $"{name} · Adelanto con monedas" : name, $"{url}/{key}", published <= now ? published : null));
        }
        if (chapters.Length != 0 && recognised == 0) throw new SourceException("La ficha de Manga UP! no contiene capítulos reconocibles.");
        return (new(id, title, url, null, []), new(entries.FirstOrDefault(), entries.Select(x => x.Key).Distinct().ToArray()));
    }

    private async Task<MangaSeries[]> SearchComikeyAsync(string title, CancellationToken token)
    {
        var html = await FetchAsync(Comikey, $"https://comikey.com/comics/?q={Uri.EscapeDataString(title)}", "text/html", token);
        var document = await new HtmlParser().ParseDocumentAsync(html, token);
        var catalog = document.QuerySelector("main[data-controller~='search']");
        if (catalog is null) throw new SourceException("El buscador de Comikey devolvió un formato inesperado.");
        var hits = new List<MangaSeries>();
        foreach (var row in catalog.QuerySelectorAll("[data-view='list'] li.item-full-row"))
        {
            var link = row.QuerySelector(".series-data .title a[href]");
            if (ComikeySeries(link?.GetAttribute("href")) is not { } series || Clean(link?.TextContent) is not { } name) continue;
            var cover = CoverPath(Comikey, row.QuerySelector("a.image-wrap img[src]")?.GetAttribute("src"));
            hits.Add(new(series.Id, name, series.Url, cover, []));
        }
        return hits.ToArray();
    }

    private async Task<(MangaSeries Series, MangaReading Reading)> ReadComikeyAsync(string id, CancellationToken token)
    {
        var feedUrl = $"https://comikey.com/sapi/comics/{id}/feed.rss";
        var channel = await RssAsync(Comikey, feedUrl, token);
        var title = Clean(channel.Element("title")?.Value);
        var link = channel.Element("link")?.Value;
        var seriesLink = ComikeySeries(link);
        if (title is null || (ComikeyFeedId(link) != id && seriesLink?.Id != id))
            throw new SourceException("El RSS de Comikey no identifica la serie solicitada.");
        var language = channel.Element("language")?.Value.Trim();
        if (!string.IsNullOrEmpty(language) && !language.Equals("en", StringComparison.OrdinalIgnoreCase) &&
            !language.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
            throw new SourceException("Este RSS de Comikey no corresponde al catálogo en inglés.");

        var items = channel.Elements("item").Take(100).ToArray();
        var entries = new List<MangaChapter>();
        var seriesUrl = seriesLink?.Url;
        var validItems = 0;
        var now = clock.GetUtcNow();
        foreach (var item in items)
        {
            if (ComikeyChapter(item.Element("link")?.Value) is not { } chapter || Clean(item.Element("title")?.Value) is not { } label ||
                ParseDate(item.Element("pubDate")?.Value) is not { } published) continue;
            validItems++;
            seriesUrl ??= $"https://comikey.com/comics/{chapter.Slug}/{id}/";
            if (published <= now) entries.Add(new(chapter.Key, label, chapter.Url, published));
        }
        if (items.Length > 0 && validItems == 0) throw new SourceException("El RSS de Comikey no contiene capítulos reconocibles.");
        var latest = entries.OrderByDescending(x => x.PublishedAt).FirstOrDefault();
        cache.TryGetValue((Comikey, "series", id), out MangaSeries? catalogEntry);
        var series = new MangaSeries(id, title, catalogEntry?.Url ?? seriesUrl ?? feedUrl, catalogEntry?.Cover, []);
        return (series, new(latest, entries.Select(x => x.Key).Distinct().ToArray()));
    }

    private async Task<MangaSeries[]> SearchWeebAsync(string title, CancellationToken token)
    {
        var html = await FetchAsync(WeebCentral, $"https://weebcentral.com/search/data?text={Uri.EscapeDataString(title)}&display_mode=Full%20Display",
            "text/html", token);
        var document = await new HtmlParser().ParseDocumentAsync(html, token);
        var hits = new List<MangaSeries>();
        foreach (var link in document.QuerySelectorAll("article a.link[href]"))
        {
            if (WeebSeries(link.GetAttribute("href")) is not { } series || Clean(link.TextContent) is not { } name) continue;
            var card = link.Closest("article");
            var path = CoverPath(WeebCentral, card?.QuerySelector("img[src]")?.GetAttribute("src"));
            hits.Add(new(series.Id, name, series.Url, path, []));
        }
        if (hits.Count == 0 && !document.QuerySelectorAll("[role=alert]").Any(x => x.TextContent.Trim() == "No results found"))
            throw new SourceException("El buscador de WeebCentral devolvió un formato inesperado.");
        return hits.ToArray();
    }

    private async Task<(MangaSeries Series, MangaChapter? Chapter)> ReadWeebSeriesAsync(string id, CancellationToken token)
    {
        var channel = await RssAsync(WeebCentral, $"https://weebcentral.com/series/{id}/rss", token);
        var title = Clean(channel.Element("title")?.Value);
        if (title is null || WeebSeries(channel.Element("link")?.Value) is not { } link || link.Id != id)
            throw new SourceException("El RSS de WeebCentral no identifica la serie solicitada.");
        var cover = CoverPath(WeebCentral, channel.Element("image")?.Element("url")?.Value);
        var items = channel.Elements("item").ToArray();
        var latest = items.Select(item =>
        {
            var label = ChapterLabel(item.Element("title")?.Value, title);
            var chapter = WeebChapter(item.Element("link")?.Value);
            return chapter is { } entry && label is not null
                ? new MangaChapter(entry.Id, label, entry.Url, ParseDate(item.Element("pubDate")?.Value)) : null;
        }).OfType<MangaChapter>().OrderByDescending(x => x.PublishedAt).ThenByDescending(x => x.Key, StringComparer.Ordinal).FirstOrDefault();
        if (items.Length > 0 && latest is null) throw new SourceException("El RSS de WeebCentral no contiene capítulos reconocibles.");
        return (new(id, title, link.Url, cover, []), latest);
    }

    private async Task<MangaSeries[]> SearchMangaDexAsync(string title, CancellationToken token)
    {
        using var json = await JsonAsync(MangaDex, $"https://api.mangadex.org/manga?title={Uri.EscapeDataString(title)}&limit={ResultLimit}" +
            "&order%5Brelevance%5D=desc&includes%5B%5D=cover_art", token);
        return Catalog(json.RootElement.GetProperty("data"), ParseMangaDex);
    }

    private async Task<MangaSeries> FindMangaDexAsync(string id, CancellationToken token)
    {
        using var json = await JsonAsync(MangaDex, $"https://api.mangadex.org/manga/{id}?includes%5B%5D=cover_art", token);
        var series = ParseMangaDex(json.RootElement.GetProperty("data"));
        return series?.Id == id ? series : throw new SourceException("MangaDex no identificó la serie solicitada.");
    }

    private static MangaSeries? ParseMangaDex(JsonElement item)
    {
        if (SourceId(MangaDex, Text(item, "id")) is not { } id) return null;
        var attributes = Property(item, "attributes");
        var primary = Property(attributes, "title");
        var alternatives = ArrayItems(Property(attributes, "altTitles")).ToArray();
        var title = Text(primary, "en") ?? alternatives.Select(x => Text(x, "en")).FirstOrDefault(x => x is not null)
            ?? LocalizedTitles(primary).FirstOrDefault() ?? alternatives.SelectMany(LocalizedTitles).FirstOrDefault();
        if (title is null) return null;
        var file = ArrayItems(Property(item, "relationships")).Where(x => Text(x, "type") == "cover_art")
            .Select(x => Text(Property(x, "attributes"), "fileName")).FirstOrDefault(x => x is not null);
        var path = file is null ? null : $"/covers/{id}/{file}.256.jpg";
        var mangaUp = MangaUpId(Text(Property(attributes, "links"), "engtl"));
        return new(id, title, $"https://mangadex.org/title/{id}", CoverUri(MangaDex, path) is null ? null : path,
            Aliases(title, LocalizedTitles(primary).Concat(alternatives.SelectMany(LocalizedTitles))), mangaUp is null ? null : MangaUpUrl(mangaUp));
    }

    private async Task<MangaChapter?> ReadMangaDexChapterAsync(string id, CancellationToken token)
    {
        // Watchboard's initial MangaDex feed is English. Chapter order avoids treating old reuploads as progress.
        using var json = await JsonAsync(MangaDex, $"https://api.mangadex.org/manga/{id}/feed?limit=10&translatedLanguage%5B%5D=en" +
            "&order%5Bchapter%5D=desc&order%5BreadableAt%5D=desc", token);
        var items = json.RootElement.GetProperty("data");
        foreach (var item in items.EnumerateArray())
        {
            var attributes = Property(item, "attributes");
            if (SourceId(MangaDex, Text(item, "id")) is not { } chapterId || Text(attributes, "translatedLanguage") != "en") continue;
            var number = Text(attributes, "chapter") is { Length: <= 60 } shortNumber ? shortNumber : null;
            var date = ParseDate(Text(attributes, "readableAt")) ?? ParseDate(Text(attributes, "publishAt"));
            if (date > clock.GetUtcNow()) continue;
            var label = number is null ? Text(attributes, "title") ?? "Publicación sin número" : $"Capítulo {number}";
            return new(number ?? chapterId, label, $"https://mangadex.org/chapter/{chapterId}", date);
        }
        return null;
    }

    private async Task<MangaSeries[]> SearchMangaUpdatesAsync(string title, CancellationToken token)
    {
        using var json = await JsonAsync(MangaUpdates, "https://api.mangaupdates.com/v1/series/search", token,
            new { search = title, stype = "title", perpage = ResultLimit, page = 1 });
        return Catalog(json.RootElement.GetProperty("results"), item => ParseMangaUpdates(Property(item, "record"), Text(item, "hit_title")));
    }

    private async Task<MangaSeries> FindMangaUpdatesAsync(string id, CancellationToken token)
    {
        using var json = await JsonAsync(MangaUpdates, $"https://api.mangaupdates.com/v1/series/{id}", token);
        var series = ParseMangaUpdates(json.RootElement, null);
        return series?.Id == id ? series : throw new SourceException("MangaUpdates no identificó la serie solicitada.");
    }

    private static MangaSeries? ParseMangaUpdates(JsonElement item, string? hitTitle)
    {
        var seriesId = Property(item, "series_id");
        var id = SourceId(MangaUpdates, seriesId.ValueKind == JsonValueKind.Number ? seriesId.GetRawText() : Text(item, "series_id"));
        var title = Text(item, "title");
        if (id is null || title is null || MangaUpdatesSeries(id, Text(item, "url")) is not { } url) return null;
        var image = Property(Property(item, "image"), "url");
        var cover = CoverPath(MangaUpdates, Text(image, "thumb")) ?? CoverPath(MangaUpdates, Text(image, "original"));
        return new(id, title, url, cover, Aliases(title, new[] { hitTitle }.Concat(ArrayItems(Property(item, "associated")).Select(x => Text(x, "title")))));
    }

    private async Task<MangaReading> ReadMangaUpdatesFeedAsync(string id, CancellationToken token)
    {
        var channel = await RssAsync(MangaUpdates, $"https://api.mangaupdates.com/v1/series/{id}/rss", token);
        if (MangaUpdatesSeries(id, channel.Element("link")?.Value) is null)
            throw new SourceException("El RSS de MangaUpdates no identifica la serie solicitada.");
        const string suffix = " - Releases on MangaUpdates";
        var series = channel.Element("title")?.Value.Trim() ?? "";
        if (series.EndsWith(suffix, StringComparison.Ordinal)) series = series[..^suffix.Length];
        // MangaUpdates publishes ordered labels without a date, GUID or chapter link.
        var items = channel.Elements("item").Take(100).ToArray();
        var entries = items.Select(item => ChapterLabel(item.Element("title")?.Value, series)).OfType<string>()
            .Select(label => new MangaChapter(label.ToUpperInvariant(), label, null, null)).DistinctBy(x => x.Key).ToArray();
        if (items.Length > 0 && entries.Length == 0) throw new SourceException("El RSS de MangaUpdates no contiene publicaciones reconocibles.");
        return new(entries.FirstOrDefault(), entries.Select(x => x.Key).ToArray());
    }

    private async Task<string> FetchAsync(string provider, string url, string accept, CancellationToken token, object? search = null)
    {
        var schedule = schedules[provider];
        if (!await schedule.Gate.WaitAsync(TimeSpan.FromSeconds(12), token))
            throw new SourceException("La fuente tiene otra consulta en curso. Vuelve a intentarlo.");
        try
        {
            var delay = schedule.Next - clock.GetUtcNow();
            if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token);
            schedule.Next = clock.GetUtcNow() + schedule.Interval;
            return await http.MangaAsync(new Uri(url), accept, search, token);
        }
        finally { schedule.Gate.Release(); }
    }

    private async Task<JsonDocument> JsonAsync(string provider, string url, CancellationToken token, object? search = null)
    {
        var body = await FetchAsync(provider, url, "application/json", token, search);
        if (body.Contains("Browser verification", StringComparison.OrdinalIgnoreCase) && body.AsSpan().TrimStart().StartsWith("<"))
            throw new SourceException("La fuente requiere verificación en el navegador.");
        return JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 48 });
    }

    private async Task<XElement> RssAsync(string provider, string url, CancellationToken token)
    {
        // Comikey's published feed returns 406 when requested with the strict RSS Accept header.
        var accept = provider == Comikey ? "*/*" : "application/rss+xml, application/xml, text/xml;q=0.9";
        var body = await FetchAsync(provider, url, accept, token);
        using var text = new StringReader(body);
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
        try
        {
            return XDocument.Load(reader).Element("rss")?.Element("channel") ?? throw new SourceException("La fuente no devolvió un RSS válido.");
        }
        catch (XmlException) { throw new SourceException("La fuente no devolvió un RSS válido."); }
    }

    private static MangaSeries[] Catalog(JsonElement items, Func<JsonElement, MangaSeries?> parse)
    {
        var results = items.EnumerateArray().Select(parse).OfType<MangaSeries>().ToArray();
        return results.Length > 0 || items.GetArrayLength() == 0 ? results
            : throw new SourceException("El catálogo devolvió resultados en un formato inesperado.");
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static IEnumerable<JsonElement> ArrayItems(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    private static string? Text(JsonElement value, string key) => Property(value, key) is { ValueKind: JsonValueKind.String } text ? Clean(text.GetString()) : null;
    private static string? NumberText(JsonElement value, string key) => Property(value, key) is { ValueKind: JsonValueKind.Number } number
        ? number.GetRawText() : Text(value, key);
    private static string? Clean(string? value) => value?.Trim() is { Length: > 0 and <= 500 } text && !text.Any(char.IsControl) ? text : null;
    private static IEnumerable<string> LocalizedTitles(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? value.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.String).Select(x => Clean(x.Value.GetString())).OfType<string>() : [];
    private static string[] Aliases(string title, IEnumerable<string?> names) => names.OfType<string>()
        .Where(x => !x.Equals(title, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
    private static DateTimeOffset? ParseDate(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result) ? result : null;
    private static string? ChapterLabel(string? value, string series)
    {
        var title = value?.Trim();
        if (series.Length > 0 && title?.StartsWith(series + " ", StringComparison.OrdinalIgnoreCase) == true)
            title = title[(series.Length + 1)..];
        return Clean(title);
    }

    public void Dispose()
    {
        cache.Dispose();
        foreach (var schedule in schedules.Values) schedule.Gate.Dispose();
    }

    private sealed class RequestSchedule(TimeSpan interval)
    {
        public TimeSpan Interval { get; } = interval;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset Next { get; set; } = DateTimeOffset.MinValue;
    }
}
