using System.Security.Claims;
using Household.Api.Tracking;
using Microsoft.EntityFrameworkCore;
using Watchboard.Api.Contracts;
using Watchboard.Api.Data;
using Watchboard.Api.Services;
using static Watchboard.Api.Endpoints.EndpointSupport;

namespace Watchboard.Api.Endpoints;

internal static class MangaEndpoints
{
    public static void MapManga(this RouteGroupBuilder group)
    {
        var api = group.MapGroup("/manga");
        api.MapGet("/search", async (string? q, MangaSources sources, CancellationToken token) =>
        {
            var title = q?.Trim();
            if (title is not { Length: >= 2 } || !WatchValidation.Text(title, 150)) return Problem("Escribe un título (2–150 caracteres) o pega un enlace de Manga UP!.");
            return Results.Ok(await sources.SearchAsync(title, token));
        }).RequireRateLimiting("manga-sources");

        api.MapGet("/covers/{provider}", async (string provider, string? path, MangaSources sources, CancellationToken token) =>
        {
            var url = MangaLinks.CoverUri(provider, path);
            if (url is null) return Results.NotFound();
            try
            {
                var image = await sources.ReadCoverAsync(url, token);
                return Results.File(image.Bytes, image.ContentType);
            }
            catch (Exception exception) when (SourceFailures.Is(exception, token)) { return Results.NotFound(); }
        }).RequireRateLimiting("manga-covers");

        api.MapPost("", async (FollowManga value, ClaimsPrincipal user, MangaWatches watches, CancellationToken token) =>
        {
            try
            {
                var result = await watches.FollowAsync(user.UserId(), value, token);
                return result.Created ? Results.Created($"{TrackingModule.Prefix}/manga/{result.Watch.Id}", result.Watch) : Results.Ok(result.Watch);
            }
            catch (MangaOperationException exception) { return Problem(exception.Message, exception.StatusCode); }
        }).RequireRateLimiting("manga-sources");

        api.MapPost("/{id:guid}/refresh", async (Guid id, ClaimsPrincipal user, MangaWatches watches, CancellationToken token) =>
        {
            try
            {
                var result = await watches.RefreshAsync(user.UserId(), id, token);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }
            catch (MangaOperationException exception) { return Problem(exception.Message, exception.StatusCode); }
        }).RequireRateLimiting("manga-sources");

        api.MapPatch("/{id:guid}/seen", async (Guid id, SeeMangaChapter value, ClaimsPrincipal user, WatchboardDbContext db,
            OperationGate gate, CancellationToken token) => await Mutate(gate, token, async () =>
        {
            if (!WatchValidation.Text(value.ChapterKey, 500)) return Problem("Selecciona el capítulo que has visto.");
            var watch = await db.Manga.SingleOrDefaultAsync(x => x.Id == id && x.OwnerId == user.UserId(), token);
            if (watch is null) return Results.NotFound();
            if (watch.LatestChapterKey != value.ChapterKey) return Problem("Ya hay otro capítulo disponible. Recarga para ver cuál es.", 409);
            watch.HasNewChapter = false;
            await db.SaveChangesAsync(token);
            return Results.NoContent();
        })).RequireRateLimiting("writes");

        api.MapPost("/{id:guid}/link", async (Guid id, LinkMangaSources value, ClaimsPrincipal user, MangaWatches watches, CancellationToken token) =>
        {
            try { return await watches.LinkAsync(user.UserId(), id, value.SourceIds, token) ? Results.NoContent() : Results.NotFound(); }
            catch (MangaOperationException exception) { return Problem(exception.Message, exception.StatusCode); }
        }).RequireRateLimiting("writes");

        api.MapDelete("/{id:guid}/link", async (Guid id, ClaimsPrincipal user, MangaWatches watches, CancellationToken token) =>
        {
            try { return await watches.UnlinkAsync(user.UserId(), id, token) ? Results.NoContent() : Results.NotFound(); }
            catch (MangaOperationException exception) { return Problem(exception.Message, exception.StatusCode); }
        }).RequireRateLimiting("writes");

        api.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, MangaWatches watches, CancellationToken token) =>
        {
            try { return await watches.DeleteAsync(user.UserId(), id, token) ? Results.NoContent() : Results.NotFound(); }
            catch (MangaOperationException exception) { return Problem(exception.Message, exception.StatusCode); }
        }).RequireRateLimiting("writes");
    }
}
