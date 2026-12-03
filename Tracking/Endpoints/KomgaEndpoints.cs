using System.Security.Claims;
using Household.Api.Tracking;
using Watchboard.Api.Contracts;
using Watchboard.Api.Services;
using static Watchboard.Api.Endpoints.EndpointSupport;

namespace Watchboard.Api.Endpoints;

internal static class KomgaEndpoints
{
    public static void MapKomga(this RouteGroupBuilder group)
    {
        var api = group.MapGroup("/komga").RequireRateLimiting("manga-sources");

        api.MapGet("/connection", (ClaimsPrincipal user, KomgaLibrary library, CancellationToken token) =>
            Run(async () => Results.Ok(await library.ConnectionAsync(user.UserId(), token))));

        api.MapPut("/server", (ConfigureKomgaServer value, KomgaServerSettings settings, CancellationToken token) => Run(async () =>
        {
            await settings.SaveAsync(value.Origin, token);
            return Results.NoContent();
        })).RequireAuthorization(policy => policy.RequireRole("Admin"));

        api.MapPut("/connection", (ConnectKomga value, ClaimsPrincipal user, KomgaLibrary library, CancellationToken token) => Run(async () =>
        {
            await library.ConnectAsync(user.UserId(), value.ApiKey, token);
            return Results.NoContent();
        }));

        api.MapDelete("/connection", (ClaimsPrincipal user, KomgaLibrary library, CancellationToken token) => Run(async () =>
        {
            await library.DisconnectAsync(user.UserId(), token);
            return Results.NoContent();
        }));

        api.MapGet("/search", (string? q, ClaimsPrincipal user, KomgaLibrary library, CancellationToken token) => Run(async () =>
        {
            var title = q?.Trim();
            if (title is not { Length: >= 2 } || !WatchValidation.Text(title, 150)) return Problem("Escribe un título de entre 2 y 150 caracteres.");
            return Results.Ok(await library.SearchAsync(user.UserId(), title, token));
        }));

        api.MapPut("/manga/{id:guid}", (Guid id, LinkKomgaSeries value, ClaimsPrincipal user, KomgaLibrary library, CancellationToken token) =>
            Run(async () => await library.LinkAsync(user.UserId(), id, value.SeriesId, token) ? Results.NoContent() : Results.NotFound()));

        api.MapPost("/manga/{id:guid}/refresh", (Guid id, ClaimsPrincipal user, KomgaLibrary library, CancellationToken token) =>
            Run(async () => await library.RefreshAsync(user.UserId(), id, token) ? Results.NoContent() : Results.NotFound()));

        api.MapDelete("/manga/{id:guid}", (Guid id, ClaimsPrincipal user, KomgaLibrary library, CancellationToken token) =>
            Run(async () => await library.UnlinkAsync(user.UserId(), id, token) ? Results.NoContent() : Results.NotFound()));
    }

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (KomgaException exception) { return Problem(exception.Message, exception.StatusCode); }
    }
}
