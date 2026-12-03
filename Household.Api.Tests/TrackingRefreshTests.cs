using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchboard.Api.Data;
using Watchboard.Api.Endpoints;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tests;

public sealed class TrackingRefreshTests
{
    [Fact]
    public async Task ManualRefreshReturnsBeforeSlowSourceAndSavesAfterRequestEnds()
    {
        var owner = new AppUser { Username = "reader", NormalizedUsername = "READER" };
        var other = new AppUser { Username = "other", NormalizedUsername = "OTHER" };
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Guid.NewGuid().ToString("N"), Mode = SqliteOpenMode.Memory, Cache = SqliteCacheMode.Shared,
        }.ToString();
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync();
        using var source = new SlowReleaseHandler();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", null);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(owner);
        builder.Services.AddRateLimiter(limit => limit.AddFixedWindowLimiter("writes", options =>
        {
            options.PermitLimit = 10;
            options.Window = TimeSpan.FromMinutes(1);
        }));
        builder.Services.AddDbContext<WatchboardDbContext>(options => options.UseSqlite(connectionString));
        builder.Services.Configure<WatchboardOptions>(options => options.EnablePolling = false);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<OperationGate>();
        builder.Services.AddSingleton<SourceHttp>();
        builder.Services.AddSingleton<SteamSaleEnrichment>();
        builder.Services.AddSingleton<RefreshCoordinator>();
        builder.Services.AddScoped<DashboardReader>();
        builder.Services.AddScoped<GameWatchService>();
        builder.Services.AddScoped<ReleaseSources>();
        builder.Services.AddScoped<PriceSources>();
        builder.Services.AddHttpClient("sources").ConfigurePrimaryHttpMessageHandler(() => source);
        builder.Services.AddHostedService<PollingWorker>();

        await using var app = builder.Build();
        app.UseRateLimiter();
        app.MapGroup("/modules/tracking").RequireAuthorization().MapWatchboard();
        await using (var setup = app.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<WatchboardDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(owner, other);
            db.Software.AddRange(
                new SoftwareWatch { OwnerId = owner.Id, Name = "Refreshable", Source = "example/owned" },
                new SoftwareWatch { OwnerId = other.Id, Name = "Private", Source = "example/private" });
            await db.SaveChangesAsync();
        }

        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(5) };
            const string path = "/modules/tracking/refresh";
            var options = new { force = true, scope = "versions", background = true };
            using (var denied = await client.PostAsJsonAsync(path, options))
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Fixture");
            using (var legacy = await client.PostAsJsonAsync(path, new { force = true, scope = "prices" }))
            {
                Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
                Assert.Equal(0, (await legacy.Content.ReadFromJsonAsync<Watchboard.Api.Contracts.RefreshResult>())!.Checked);
            }

            using (var response = await client.PostAsJsonAsync(path, options))
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                Assert.True((await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("queued").GetBoolean());
            }

            var requested = await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("/repos/example/owned/releases/latest", requested.AbsolutePath);
            using (var duplicate = await client.PostAsJsonAsync(path, options))
                Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

            // The provider stays blocked until after the initiating client has disconnected.
            client.Dispose();
            source.Release.TrySetResult();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var verification = app.Services.CreateAsyncScope();
            var saved = verification.ServiceProvider.GetRequiredService<WatchboardDbContext>();
            SoftwareWatch watch;
            do
            {
                watch = await saved.Software.AsNoTracking().SingleAsync(item => item.OwnerId == owner.Id, deadline.Token);
                if (watch.LastSuccessAt is null) await Task.Delay(20, deadline.Token);
            } while (watch.LastSuccessAt is null);

            Assert.Equal("2.0.0", watch.LatestVersion);
            Assert.Null((await saved.Software.AsNoTracking().SingleAsync(item => item.OwnerId == other.Id)).LastAttemptAt);
        }
        finally
        {
            source.Release.TrySetResult();
            await app.StopAsync();
        }
    }

    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, AppUser user) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers.Authorization != "Fixture") return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class SlowReleaseHandler : HttpMessageHandler
    {
        public TaskCompletionSource<Uri> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult(request.RequestUri!);
            await Release.Task.WaitAsync(cancellationToken);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { tag_name = "2.0.0", draft = false, prerelease = false }) };
        }
    }
}
