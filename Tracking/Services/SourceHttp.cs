using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Watchboard.Api.Services;

public class SourceException(string message) : Exception(message);
public sealed class SourceIdentityException(string message) : SourceException(message);
public sealed class SourceNotFoundException(string message) : SourceException(message);
public sealed class SourceRedirectException(string message) : SourceException(message);

public static class SourceFailures
{
    public static bool Is(Exception exception, CancellationToken token) => !token.IsCancellationRequested &&
        exception is SourceException or HttpRequestException or OperationCanceledException or JsonException or
            KeyNotFoundException or InvalidOperationException or FormatException;
    public static string Message(Exception exception) => exception is SourceException ? exception.Message :
        exception is OperationCanceledException ? "La fuente tardó demasiado. Se conserva la última lectura." :
        "No se ha podido leer la fuente o su formato ha cambiado. Se conserva la última lectura.";
}

public sealed class SourceHttp(IHttpClientFactory factory, TimeProvider clock)
{
    private static readonly HashSet<string> Hosts = [
        "api.github.com", "registry.npmjs.org", "nodejs.org", "dotnetcli.blob.core.windows.net",
        "www.allkeyshop.com", "store.steampowered.com"
    ];
    private readonly SemaphoreSlim aksGate = new(1, 1);
    private DateTimeOffset nextAksRequest = DateTimeOffset.MinValue;

    public async Task<string> GetAsync(string url, CancellationToken token)
    {
        var uri = new Uri(url);
        ValidateUri(uri, Hosts.Contains(uri.Host));
        if (uri.Host == "www.allkeyshop.com")
        {
            // robots.txt: only public /blog/ pages; at least five seconds between requests.
            if (!uri.AbsolutePath.StartsWith("/blog/buy-", StringComparison.Ordinal))
                throw new SourceException("Solo se pueden consultar páginas públicas de comparación.");
            await aksGate.WaitAsync(token);
            try
            {
                var delay = nextAksRequest - clock.GetUtcNow();
                if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token);
                nextAksRequest = clock.GetUtcNow().AddSeconds(5);
                return await ReadTextAsync(uri, null, null, token);
            }
            finally { aksGate.Release(); }
        }
        return await ReadTextAsync(uri, null, null, token);
    }

    public async Task<JsonDocument> JsonAsync(string url, CancellationToken token) =>
        JsonDocument.Parse(await GetAsync(url, token), new JsonDocumentOptions { MaxDepth = 48 });

    internal async Task<string> MangaAsync(Uri uri, string accept, object? search, CancellationToken token)
    {
        var allowed = uri.Host is "weebcentral.com" or "api.mangadex.org" or "api.mangaupdates.com" ||
            uri.Host == "comikey.com" && (uri.AbsolutePath == "/comics/" || MangaLinks.ComikeyFeedIdFromPath(uri.AbsolutePath) is not null) ||
            uri.Host == "global.manga-up.com" && MangaLinks.MangaUpId(uri.AbsoluteUri) is { } id && uri.AbsolutePath == $"/manga/{id}" && uri.Query.Length == 0;
        ValidateUri(uri, allowed);
        if (search is not null && (uri.Host != "api.mangaupdates.com" || uri.AbsolutePath != "/v1/series/search"))
            throw new SourceException("La consulta de catálogo no está permitida.");
        return await ReadTextAsync(uri, accept, search, token);
    }

    internal async Task<(byte[] Bytes, string ContentType)> MangaCoverAsync(Uri uri, CancellationToken token)
    {
        ValidateUri(uri, uri.Host is "temp.compsci88.com" or "uploads.mangadex.org" or "cdn.mangaupdates.com" or "media.comikey.com");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("image/webp, image/jpeg, image/png, image/gif, image/avif");
        return await SendAsync(request, 1024 * 1024, async (content, bounded) =>
        {
            var type = content.Headers.ContentType?.MediaType;
            if (type is not ("image/webp" or "image/jpeg" or "image/png" or "image/gif" or "image/avif"))
                throw new SourceException("La fuente no devolvió una portada válida.");
            return (await content.ReadAsByteArrayAsync(bounded), type);
        }, token);
    }

    private async Task<string> ReadTextAsync(Uri uri, string? accept, object? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (accept is not null) request.Headers.Accept.ParseAdd(accept);
        return await SendAsync(request, 4 * 1024 * 1024, (content, bounded) => content.ReadAsStringAsync(bounded), token);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, long maxBytes,
        Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken token)
    {
        // HttpClient.Timeout with ResponseHeadersRead stops covering the request after headers.
        // Keep the body download inside the same bounded cancellation budget as well.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var bounded = timeout.Token;
        using var response = await factory.CreateClient("sources").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
            throw new SourceException("La fuente ha limitado o bloqueado la consulta. Se conserva la última lectura.");
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new SourceNotFoundException("La publicación no existe o no tiene releases públicos. Revisa la fuente.");
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new SourceRedirectException("La fuente devuelve una redirección que no se seguirá. Revisa el enlace público canónico.");
        if (!response.IsSuccessStatusCode)
            throw new SourceException($"La fuente respondió con HTTP {(int)response.StatusCode}. Se conserva la última lectura.");
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new SourceException("La respuesta de la fuente es demasiado grande.");
        await response.Content.LoadIntoBufferAsync(maxBytes, bounded);
        return await read(response.Content, bounded);
    }

    private static void ValidateUri(Uri uri, bool allowedHost)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !allowedHost)
            throw new SourceException("La fuente no está permitida.");
    }
}
