using System.Net;
using System.Threading.RateLimiting;
using Household.Api.Tracking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Watchboard.Api.Data;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tests;

public sealed class PhoneBoxRefreshEndpointTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("192.168.0.50", false)]
    [InlineData("172.20.0.3", false)]
    [InlineData("2001:db8::1", false)]
    public void InternalRefreshAcceptsOnlyLoopbackPeers(string value, bool expected)
    {
        Assert.Equal(expected, PhoneBoxRefreshEndpoint.IsLoopback(IPAddress.Parse(value)));
    }

    [Fact]
    public void InternalRefreshRejectsMissingPeerAddress()
    {
        Assert.False(PhoneBoxRefreshEndpoint.IsLoopback(null));
    }

    [Fact]
    public async Task InternalRefreshIsLoopbackOnlyAndCompletesForAnEnabledOwner()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"), Mode = SqliteOpenMode.Memory, Cache = SqliteCacheMode.Shared,
        }.ToString();
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync();
        var owner = new AppUser { Username = "reader", NormalizedUsername = "READER", DisplayName = "Reader" };
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddRateLimiter(options => options.AddPolicy("phonebox-refresh", context =>
            RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 1,
                Window = TimeSpan.FromMinutes(1),
            })));
        builder.Services.AddDbContext<WatchboardDbContext>(options => options.UseSqlite(connectionString));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<OperationGate>();
        builder.Services.AddSingleton<SourceHttp>();
        builder.Services.AddSingleton<SteamSaleEnrichment>();
        builder.Services.AddSingleton<RefreshCoordinator>();
        builder.Services.Configure<WatchboardOptions>(_ => { });
        builder.Services.AddHttpClient("sources");
        builder.Services.AddScoped<ReleaseSources>();
        builder.Services.AddScoped<PriceSources>();

        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (IPAddress.TryParse(context.Request.Headers["X-Test-Peer"], out var peer))
                context.Connection.RemoteIpAddress = peer;
            await next();
        });
        app.UseRateLimiter();
        app.MapPhoneBoxRefreshEndpoint();
        await using (var setup = app.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<WatchboardDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(owner);
            await db.SaveChangesAsync();
        }

        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var route = $"/internal/phonebox/tracking/refresh/{owner.Id:D}";
            client.DefaultRequestHeaders.Add("X-Test-Peer", "192.168.0.50");
            using (var remote = await client.PostAsync(route, null))
                Assert.Equal(HttpStatusCode.NotFound, remote.StatusCode);

            client.DefaultRequestHeaders.Remove("X-Test-Peer");
            client.DefaultRequestHeaders.Add("X-Test-Peer", "127.0.0.1");
            using var local = await client.PostAsync(route, null);
            Assert.Equal(HttpStatusCode.OK, local.StatusCode);
            using var payload = await System.Text.Json.JsonDocument.ParseAsync(await local.Content.ReadAsStreamAsync());
            Assert.Equal(0, payload.RootElement.GetProperty("sourceChecked").GetInt32());
            Assert.Equal(0, payload.RootElement.GetProperty("mangaChecked").GetInt32());
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
