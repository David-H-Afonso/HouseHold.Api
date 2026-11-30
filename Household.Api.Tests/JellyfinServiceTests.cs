using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Household.Api.Application.Exceptions;
using Household.Api.DTOs;
using Household.Api.Infrastructure.Integrations.Jellyfin;
using Household.Api.Models.Auth;
using Microsoft.AspNetCore.DataProtection;

namespace Household.Api.Tests;

public sealed class JellyfinServiceTests
{
    private const string ApiKey = "test,server+key";

    [Fact]
    public async Task EmptyContinueWatching_FallsBackToAllNextUpWithoutExposingApiKey()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await fixture.AddUserAsync("viewer@example.test");
        fixture.Db.UserPreferences.Add(new UserPreference { UserId = user.Id, JellyfinUserId = "jelly-user" });
        await fixture.Db.SaveChangesAsync();
        var handler = new JellyfinHandler();
        var service = new JellyfinService(
            fixture.Db,
            new HttpClient(handler),
            new EphemeralDataProtectionProvider(),
            new JellyfinImageGrants()
        );

        var config = await ConfigureAsync(service);
        var dashboard = await service.GetDashboardAsync(user.Id, CancellationToken.None);

        Assert.True(config.HasApiKey);
        Assert.DoesNotContain(ApiKey, fixture.Db.IntegrationSecrets.Single().ProtectedValue);
        Assert.True(dashboard.UsedNextUpFallback);
        Assert.Equal("https://jelly.example", dashboard.OpenUrl);
        Assert.Equal(4, dashboard.DashboardItems.Count);
        Assert.All(dashboard.DashboardItems, item =>
        {
            Assert.StartsWith("/api/v1/jellyfin/images/", item.ImageUrl);
            Assert.DoesNotContain(ApiKey, item.ImageUrl);
            Assert.Contains($"details?id={item.Id}", item.OpenUrl);
        });
        Assert.DoesNotContain(ApiKey, dashboard.OpenUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task ResumeUsesTheLegacyRouteOnlyWhenTheCurrentRouteReturnsNotFound(HttpStatusCode status, bool expectFallback)
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await fixture.AddUserAsync("viewer@example.test");
        fixture.Db.UserPreferences.Add(new UserPreference { UserId = user.Id, JellyfinUserId = "jelly-user" });
        await fixture.Db.SaveChangesAsync();
        var handler = new JellyfinHandler(status);
        var service = CreateService(fixture, handler, new JellyfinImageGrants());
        await ConfigureAsync(service);

        if (!expectFallback)
        {
            var failure = await Assert.ThrowsAsync<IntegrationGatewayException>(() => service.GetHomeAsync(user.Id, CancellationToken.None));
            Assert.Equal("jellyfin_unavailable", failure.Code);
            Assert.StartsWith("/UserItems/Resume?UserId=jelly-user&Limit=12", Assert.Single(handler.Paths));
            return;
        }

        var dashboard = await service.GetHomeAsync(user.Id, CancellationToken.None);

        Assert.True(dashboard.UsedNextUpFallback);
        Assert.Collection(handler.Paths,
            path => Assert.StartsWith("/UserItems/Resume?UserId=jelly-user&Limit=12", path),
            path => Assert.StartsWith("/Users/jelly-user/Items/Resume?Limit=12", path),
            path => Assert.StartsWith("/Shows/NextUp?UserId=jelly-user&Limit=12", path));
    }

    [Fact]
    public async Task TwoHouseholdUsers_UseOnlyTheirOwnJellyfinMapping()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var userA = await fixture.AddUserAsync("a@example.test");
        var userB = await fixture.AddUserAsync("b@example.test");
        fixture.Db.UserPreferences.AddRange(
            new UserPreference { UserId = userA.Id, JellyfinUserId = "jelly-a" },
            new UserPreference { UserId = userB.Id, JellyfinUserId = "jelly-b" }
        );
        await fixture.Db.SaveChangesAsync();
        var handler = new JellyfinHandler();
        var service = CreateService(fixture, handler, new JellyfinImageGrants());
        await ConfigureAsync(service);

        await service.GetDashboardAsync(userA.Id, CancellationToken.None);
        await service.GetDashboardAsync(userB.Id, CancellationToken.None);

        Assert.Collection(handler.Paths,
            path => Assert.StartsWith("/UserItems/Resume?UserId=jelly-a&Limit=24", path),
            path => Assert.StartsWith("/Shows/NextUp?UserId=jelly-a&Limit=24", path),
            path => Assert.StartsWith("/UserItems/Resume?UserId=jelly-b&Limit=24", path),
            path => Assert.StartsWith("/Shows/NextUp?UserId=jelly-b&Limit=24", path));
    }

    [Fact]
    public async Task ImageGrant_IsDeniedBeforeProviderCallForAnotherUser()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var userA = await fixture.AddUserAsync("a@example.test");
        var userB = await fixture.AddUserAsync("b@example.test");
        fixture.Db.UserPreferences.Add(new UserPreference { UserId = userA.Id, JellyfinUserId = "jelly-a" });
        await fixture.Db.SaveChangesAsync();
        var handler = new JellyfinHandler();
        var grants = new JellyfinImageGrants();
        var service = CreateService(fixture, handler, grants);
        await ConfigureAsync(service);
        await service.GetDashboardAsync(userA.Id, CancellationToken.None);
        var requestsBeforeImage = handler.Paths.Count;

        var denied = await service.GetImageAsync(userB.Id, "one", CancellationToken.None);

        Assert.Null(denied);
        Assert.Equal(requestsBeforeImage, handler.Paths.Count);
    }

    private static JellyfinService CreateService(
        UserSettingsServiceTests.TestDb fixture,
        HttpMessageHandler handler,
        JellyfinImageGrants grants
    ) => new(fixture.Db, new HttpClient(handler), new EphemeralDataProtectionProvider(), grants);

    private static Task<JellyfinConfigDto> ConfigureAsync(JellyfinService service) => service.UpdateConfigAsync(
        new UpdateJellyfinConfigRequest("https://jelly.internal", "https://jelly.example", ApiKey),
        CancellationToken.None
    );

    private sealed class JellyfinHandler(HttpStatusCode resumeStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = Assert.IsType<Uri>(request.RequestUri);
            var authorization = Assert.IsType<AuthenticationHeaderValue>(request.Headers.Authorization);
            Assert.Equal("MediaBrowser", authorization.Scheme);
            Assert.Equal("Token=\"test%2Cserver%2Bkey\"", authorization.Parameter);
            Assert.False(request.Headers.Contains("X-Emby-Token"));
            Assert.DoesNotContain("ApiKey", uri.Query, StringComparison.OrdinalIgnoreCase);
            Paths.Add(uri.PathAndQuery);
            if (uri.AbsolutePath == "/UserItems/Resume" && resumeStatus != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(resumeStatus));

            var json = uri.AbsolutePath.EndsWith("/Resume", StringComparison.Ordinal)
                ? "{\"Items\":[]}"
                : """{"Items":[{"Id":"one","Name":"One"},{"Id":"two","Name":"Two"},{"Id":"three","Name":"Three"},{"Id":"four","Name":"Four"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
