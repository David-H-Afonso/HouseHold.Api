using System.Net;
using Household.Api.Data;
using Household.Api.Helpers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchboard.Api.Data;
using Watchboard.Api.Endpoints;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tracking;

public static class TrackingModule
{
    public const string Prefix = "/modules/tracking";

    public static void AddTracking(this WebApplicationBuilder builder, string householdDatabasePath)
    {
        builder.Services.AddOptions<WatchboardOptions>().Bind(builder.Configuration.GetSection("Tracking"))
            .PostConfigure(options => options.DatabasePath = Path.GetFullPath(
                options.DatabasePath ?? Path.Combine(Path.GetDirectoryName(householdDatabasePath)!, "tracking.db")))
            .Validate(options => !string.Equals(options.DatabasePath, householdDatabasePath, StringComparison.OrdinalIgnoreCase),
                "Tracking must have its own SQLite file.")
            .Validate(options => options.PriceIntervalMinutes is >= 15 and <= 10080 && options.VersionIntervalMinutes is >= 5 and <= 10080,
                "Tracking intervals fall outside the supported ranges.")
            .Validate(options => options.KomgaOrigin is null || KomgaClient.ParseOrigin(options.KomgaOrigin) is not null,
                "Tracking:KomgaOrigin must be an HTTPS origin without a path.")
            .ValidateOnStart();
        builder.Services.AddOptions<PhoneBoxPublisherOptions>().Bind(builder.Configuration.GetSection("Tracking:PhoneBox"))
            .Validate(PhoneBoxSnapshotPublisher.IsValidOptions,
                "Tracking:PhoneBox must use a private-LAN HTTPS webhook, a pinned certificate, a separate webhook key and a valid account ID.")
            .ValidateOnStart();
        builder.Services.AddDbContext<WatchboardDbContext>((services, options) =>
        {
            var path = services.GetRequiredService<IOptions<WatchboardOptions>>().Value.DatabasePath!;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString());
        });
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<OperationGate>();
        builder.Services.AddSingleton<SourceHttp>();
        builder.Services.AddSingleton<MangaSources>();
        builder.Services.AddSingleton<RefreshCoordinator>();
        builder.Services.AddSingleton<KomgaClient>();
        builder.Services.AddScoped<KomgaServerSettings>();
        builder.Services.AddSingleton<SteamSaleEnrichment>();
        builder.Services.AddScoped<TrackingProfiles>();
        builder.Services.AddScoped<TrackingImport>();
        builder.Services.AddScoped<DashboardReader>();
        builder.Services.AddScoped<ReleaseSources>();
        builder.Services.AddScoped<PriceSources>();
        builder.Services.AddScoped<GameWatchService>();
        builder.Services.AddScoped<MangaWatches>();
        builder.Services.AddScoped<KomgaLibrary>();
        builder.Services.AddScoped<ILocalVersionDetector, LocalVersionDetector>();
        builder.Services.AddScoped<ConfigurationService>();
        builder.Services.AddHostedService<PollingWorker>();
        builder.Services.AddHostedService<PhoneBoxSnapshotPublisher>();

        builder.Services.AddHttpClient("PhoneBoxWebhook", client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(services => PhoneBoxSnapshotPublisher.CreatePinnedHandler(
                services.GetRequiredService<IOptions<PhoneBoxPublisherOptions>>().Value.CertificateSha256));
        builder.Services.AddHttpClient("sources", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Household/2.0 (tracking dashboard)");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/html;q=0.9");
        }).ConfigurePrimaryHttpMessageHandler(NewHandler);
        builder.Services.AddHttpClient("komga", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Household/2.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).RedactLoggedHeaders(static _ => true).ConfigurePrimaryHttpMessageHandler(NewHandler);
    }

    public static void MapTracking(this WebApplication app)
    {
        var tracking = app.MapGroup(Prefix).RequireAuthorization().WithTags("Tracking");
        tracking.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.GetUserId() is not { } id) return Results.Unauthorized();
            var expected = http.Request.Headers["X-Household-Owner"].ToString();
            if (expected.Length > 0 && (!Guid.TryParse(expected, out var owner) || id != owner))
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: "La cuenta activa ha cambiado. Abre Seguimiento de nuevo.");
            http.Response.Headers.CacheControl = "no-store";
            var limit = http.Request.Path.StartsWithSegments(Prefix + "/restore") ? TrackingBackupEndpoints.MaxBytes
                : http.Request.Path.StartsWithSegments(Prefix + "/configuration") ? 256 * 1024 : 16 * 1024;
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = limit;
            if (http.Request.ContentLength > limit)
                return Results.Problem(statusCode: 413, detail: "El cuerpo de la solicitud supera el tamaño permitido.");
            var profiles = http.RequestServices.GetRequiredService<TrackingProfiles>();
            if (!await profiles.EnsureAsync(id, http.RequestAborted)) return Results.Forbid();
            return await next(context);
        });
        tracking.MapWatchboard();
        tracking.MapManga();
        tracking.MapKomga();
        tracking.MapConfiguration();
        tracking.MapTrackingBackup();
    }

    public static async Task InitializeTrackingAsync(this IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WatchboardDbContext>();
        await db.Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<TrackingProfiles>().SynchronizeAsync(CancellationToken.None);
    }

    private static SocketsHttpHandler NewHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };
}
