using Household.Api.Application.Interfaces;
using Household.Api.Application.Services;
using Household.Api.Helpers;

namespace Household.Api.Endpoints;

public static class DashboardEndpoints
{
    public static void MapDashboardEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/dashboard").WithTags("Dashboard").RequireAuthorization();

        group.MapGet("/readings", async (DashboardReadingsService readings, HttpContext context, CancellationToken ct) =>
        {
            if (context.GetUserId() is not { } userId) return Results.Unauthorized();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await readings.ReadAsync(userId, ct));
        });

        group.MapPost("/readings/refresh", async (DashboardReadingsService readings, HttpContext context, CancellationToken ct) =>
        {
            if (context.GetUserId() is not { } userId) return Results.Unauthorized();
            await readings.RequestRefreshAsync(userId, ct);
            return Results.Accepted();
        }).RequireRateLimiting("mutation");

        group
            .MapGet(
                "/",
                async (IDashboardAggregationService dashboardService, HttpContext ctx, CancellationToken ct) =>
                {
                    var userId = ctx.GetUserId();
                    if (userId == null)
                        return Results.Unauthorized();

                    return Results.Ok(await dashboardService.GetDashboardAsync(userId.Value, ct));
                }
            )
            .WithName("GetDashboard")
            .WithSummary("Get the current user's dashboard shell data");
    }
}
