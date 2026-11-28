using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Watchboard.Api.Contracts;
using Watchboard.Api.Models;

namespace Watchboard.Api.Services;

internal sealed class KomgaException(string message, int statusCode = 502) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed record KomgaListing(string SeriesTitle, string? LatestLabel, string? LatestBookTitle);

internal sealed partial class KomgaClient(IHttpClientFactory factory, IOptions<WatchboardOptions> options)
{
    public Uri? Origin { get; } = ParseOrigin(options.Value.KomgaOrigin);
    public string? OriginText => Origin?.GetLeftPart(UriPartial.Authority);

    public static Uri? ParseOrigin(string? input) => Uri.TryCreate(input, UriKind.Absolute, out var origin) &&
        origin.Scheme == Uri.UriSchemeHttps && origin.Host.Length != 0 && origin.UserInfo.Length == 0 &&
        origin.AbsolutePath == "/" && origin.Query.Length == 0 && origin.Fragment.Length == 0 ? origin : null;

    public static bool ValidKey(string? key) => key is { Length: >= 16 and <= 256 } && key.All(value => value is >= '!' and <= '~');
    public static bool ValidSeriesId(string? id) => id is { Length: >= 1 and <= 80 } && SeriesIdPattern().IsMatch(id);

    public async Task CheckKeyAsync(string key, CancellationToken token)
    {
        using var json = await SendAsync("/api/v1/libraries", key, null, token);
        if (json.RootElement.ValueKind != JsonValueKind.Array) throw InvalidPayload();
    }

    public async Task<KomgaSeriesDto[]> SearchAsync(string query, string key, CancellationToken token)
    {
        using var json = await SendAsync("/api/v1/series/list?size=12", key,
            new { fullTextSearch = query, condition = new { deleted = new { @operator = "isFalse" } } }, token);
        return PageItems(json.RootElement).EnumerateArray().Select(Series).OfType<KomgaSeriesDto>().Take(12).ToArray();
    }

    public async Task<KomgaListing> ReadAsync(string seriesId, string key, CancellationToken token)
    {
        if (!ValidSeriesId(seriesId)) throw new KomgaException("El identificador de serie de Komga no es válido.", 400);
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(token);
        overall.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var details = await SendAsync($"/api/v1/series/{seriesId}", key, null, overall.Token);
            if (Series(details.RootElement) is not { } series || series.Id != seriesId) throw InvalidPayload();
            var book = await LatestAsync(seriesId, key, overall.Token);
            return new(series.Title, book?.Label, book?.Title);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new KomgaException("Komga tardó demasiado al consultar los libros de la serie."); }
    }

    public string SeriesUrl(string id) => $"{OriginText}/series/{id}";

    private KomgaSeriesDto? Series(JsonElement item)
    {
        var id = Text(item, "id");
        var title = Text(Property(item, "metadata"), "title") ?? Text(item, "name");
        var count = Property(item, "booksCount");
        if (!ValidSeriesId(id) || title is null || Property(item, "deleted").ValueKind != JsonValueKind.False ||
            count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var books) || books < 0) return null;
        return new(id!, title, books, SeriesUrl(id!));
    }

    private async Task<OwnedBook?> LatestAsync(string seriesId, string key, CancellationToken token)
    {
        var query = new
        {
            condition = new { allOf = new object[] {
                new { seriesId = new { @operator = "is", value = seriesId } },
                new { deleted = new { @operator = "isFalse" } },
                new { mediaStatus = new { @operator = "is", value = "READY" } }
            } }
        };
        OwnedBook? first = null;
        OwnedBook? highestChapter = null;
        for (var page = 0; page < 32; page++)
        {
            using var json = await SendAsync($"/api/v1/books/list?size=100&sort=metadata.numberSort,desc&page={page}", key, query, token);
            foreach (var item in PageItems(json.RootElement).EnumerateArray())
            {
                if (Text(item, "seriesId") != seriesId || Property(item, "deleted").ValueKind != JsonValueKind.False ||
                    Text(Property(item, "media"), "status") != "READY") continue;
                var name = Text(item, "name");
                var title = Text(Property(item, "metadata"), "title") ?? name;
                if (title is null) continue;
                var book = DescribeBook(title, name);
                first ??= book;
                if (book.Chapter is { } chapter && (highestChapter is null || chapter > highestChapter.Chapter)) highestChapter = book;
            }
            var last = Property(json.RootElement, "last").ValueKind;
            if (last == JsonValueKind.True) return highestChapter ?? first;
            if (last != JsonValueKind.False) throw InvalidPayload();
        }
        throw new KomgaException("La serie supera el límite de libros que puede consultar Watchboard de una vez.");
    }

    private static OwnedBook DescribeBook(string title, string? name)
    {
        var chapter = Number(Chapters().Match(title)) ?? Number(Chapters().Match(name ?? ""));
        var volume = Number(Volumes().Match(title)) ?? Number(Volumes().Match(name ?? ""));
        if (volume is not null)
        {
            var label = $"Tomo {Display(volume.Value)}";
            return new(title, chapter is null ? label : $"{label} · hasta el capítulo {Display(chapter.Value)}", chapter);
        }
        return new(title, chapter is null ? "Último libro" : $"Capítulo {Display(chapter.Value)}", chapter);
    }

    private static decimal? Number(Match match)
    {
        if (!match.Success) return null;
        // A declared range represents its last covered chapter. File order is never a chapter number.
        var value = match.Groups["end"].Success ? match.Groups["end"].Value : match.Groups["number"].Value;
        return decimal.TryParse(value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            ? number : null;
    }

    private async Task<JsonDocument> SendAsync(string path, string key, object? body, CancellationToken token)
    {
        var origin = Origin ?? throw new KomgaException("El servidor de Watchboard no tiene configurado un origen de Komga.", 409);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(origin, path));
        request.Headers.Add("X-API-Key", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await factory.CreateClient("komga").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new KomgaException("Komga rechazó la clave o el acceso a la biblioteca.", 422);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new KomgaException("Komga no encuentra esa serie.", 404);
            if (!response.IsSuccessStatusCode) throw new KomgaException("Komga no pudo completar la consulta.");
            if (response.Content.Headers.ContentType?.MediaType != "application/json") throw InvalidPayload();
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, deadline.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new KomgaException("Komga tardó demasiado en responder."); }
        catch (HttpRequestException) { throw new KomgaException("No se pudo consultar Komga."); }
        catch (JsonException) { throw InvalidPayload(); }
    }

    private static JsonElement PageItems(JsonElement root) => Property(root, "content") is { ValueKind: JsonValueKind.Array } array
        ? array : throw InvalidPayload();
    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string? Text(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.String } text &&
        text.GetString()?.Trim() is { Length: > 0 and <= 500 } result && !result.Any(char.IsControl) ? result : null;
    private static string Display(decimal number) => number.ToString("0.####", CultureInfo.InvariantCulture);
    private static KomgaException InvalidPayload() => new("Komga devolvió una respuesta de formato inesperado.");

    private sealed record OwnedBook(string Title, string Label, decimal? Chapter);

    private const string NumericLabel = "[0-9]{1,6}(?:[.,][0-9]{1,4})?";

    [GeneratedRegex("\\A[A-Za-z0-9_-]+\\z")]
    private static partial Regex SeriesIdPattern();

    [GeneratedRegex(@"\b(?:(?:chapters?|cap[ií]tulos?|cap|ch|episodes?|episodios?|smoke)\b[\s.#:_-]*|c(?=[0-9]))(?<number>" + NumericLabel +
        @")(?:\s*(?:[-–—]|\bto\b|\ba\b)\s*(?<end>" + NumericLabel + @"))?(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Chapters();

    [GeneratedRegex(@"\b(?:vol(?:ume)?|tomo)\b[\s.#:_-]*(?<number>" + NumericLabel + @")(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Volumes();
}
