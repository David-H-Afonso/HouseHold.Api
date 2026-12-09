using System.Net;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Watchboard.Api.Data;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tracking;

/// <summary>
/// PhoneBox calls this through docker exec over the owner's existing SSH connection. It is not a public refresh API:
/// even a request forwarded through the API proxy or sent to its host-published port is rejected unless Kestrel sees
/// a loopback peer inside the Household API container.
/// </summary>
public static class PhoneBoxRefreshEndpoint
{
    public static void MapPhoneBoxRefreshEndpoint(this WebApplication app)
    {
        app.MapPost("/internal/phonebox/tracking/refresh/{ownerId:guid}", async (
            Guid ownerId, HttpContext context, CancellationToken token) =>
        {
            // Check the peer before resolving a database or source service. A reverse proxy or a LAN request must not
            // start any of the account's source queries, even if it can reach the host-published API port.
            if (!IsLoopback(context.Connection.RemoteIpAddress)) return Results.NotFound();
            var services = context.RequestServices;
            var db = services.GetRequiredService<WatchboardDbContext>();
            var refresh = services.GetRequiredService<RefreshCoordinator>();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var clock = services.GetRequiredService<TimeProvider>();

            var enabled = await db.Users.AsNoTracking().AnyAsync(
                user => user.Id == ownerId && user.Enabled && user.Id != DefaultAccount.AdminId, token);
            if (!enabled) return Results.NotFound();

            // Explicit refresh bypasses the scheduled due time, but the coordinator still serializes its work with
            // the normal source poller and reuses the established per-source failure, rate and mutation safeguards.
            var sources = await refresh.RefreshAsync(token, ownerId, force: true, scope: "all", waitForGate: true);

            var mangaIds = await db.Manga.AsNoTracking()
                .Where(watch => watch.OwnerId == ownerId)
                .OrderBy(watch => watch.Provider).ThenBy(watch => watch.Id)
                .Select(watch => watch.Id)
                .ToListAsync(token);
            var mangaSucceeded = 0;
            var mangaFailed = 0;
            foreach (var id in mangaIds)
            {
                await using var scope = scopes.CreateAsyncScope();
                var watches = scope.ServiceProvider.GetRequiredService<MangaWatches>();
                try
                {
                    var result = await watches.RefreshAsync(ownerId, id, token);
                    if (result is null || result.Error is not null) mangaFailed++;
                    else mangaSucceeded++;
                }
                catch (MangaOperationException exception) when (exception.StatusCode == 409)
                {
                    // A concurrent edit wins; leave that series untouched and report it for a later retry.
                    mangaFailed++;
                }
            }

            return Results.Ok(new
            {
                sourceChecked = sources.Checked,
                sourceSucceeded = sources.Succeeded,
                sourceBusy = sources.Busy,
                mangaChecked = mangaIds.Count,
                mangaSucceeded,
                mangaFailed,
                completedAt = clock.GetUtcNow(),
            });
        })
        .AllowAnonymous()
        .RequireRateLimiting("phonebox-refresh");
    }

    internal static bool IsLoopback(IPAddress? address) => address is not null &&
        (IPAddress.IsLoopback(address) || address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4()));
}
