using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Household.Api.Application.Interfaces;
using Household.Api.Application.Services;
using Household.Api.Configuration;
using Household.Api.Data;
using Household.Api.DTOs;
using Household.Api.Models.Auth;
using Household.Api.Models.Integrations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Household.Api.Tests;

public class HouseholdConsumerConnectionServiceTests
{
    [Fact]
    public async Task GetConnections_ReturnsEveryProviderAndIsolatesUsers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var userA = CreateUser("a@example.test");
        var userB = CreateUser("b@example.test");
        db.Users.AddRange(userA, userB);
        db.HouseholdConsumerConnections.AddRange(
            CreateConnection(userA.Id, "Account A", HouseholdConnectionStatus.Connected),
            CreateConnection(userB.Id, "Account B", HouseholdConnectionStatus.Error)
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new HouseholdConsumerConnectionService(
            db,
            CreateRegistry(),
            new HouseholdConnectionCoordinator(),
            new TestHttpClientFactory(),
            new EphemeralDataProtectionProvider()
        );

        var result = await service.GetConnectionsAsync(userA.Id, CancellationToken.None);

        Assert.Equal(6, result.Count);
        Assert.Equal(DateTimeKind.Utc, result.Single(item => item.Provider == "doit").ConnectedAt!.Value.Kind);
        var doIt = result.Single(item => item.Provider == "doit");
        Assert.Equal(HouseholdConnectionStatus.Connected, doIt.Status);
        Assert.Equal("Account A", doIt.AccountDisplayName);
        Assert.DoesNotContain(result, item => item.AccountDisplayName == "Account B");
        Assert.Equal(5, result.Count(item => item.Status == HouseholdConnectionStatus.Disconnected));
    }

    [Fact]
    public void ConnectionDto_DoesNotExposeTokenOrAuthorizationSecrets()
    {
        var forbidden = new[] { "token", "secret", "verifier", "code", "protected" };
        var propertyNames = typeof(HouseholdConnectionDto).GetProperties().Select(property => property.Name).ToList();

        Assert.DoesNotContain(
            propertyNames,
            name => forbidden.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase))
        );

        var json = JsonSerializer.Serialize(
            new HouseholdConnectionDto(
                "doit",
                "DoIt",
                true,
                "https://doit.example",
                HouseholdConnectionStatus.Disconnected,
                null,
                null,
                [],
                null,
                null,
                null
            ),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
        );
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetAccess_ReturnsOnlyTheCurrentUsersTokenAndEnforcesScope()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var userA = CreateUser("a@example.test");
        var userB = CreateUser("b@example.test");
        var dataProtection = new EphemeralDataProtectionProvider();
        var tokenProtector = dataProtection.CreateProtector("Household.ConsumerConnections.Tokens.v1");
        db.Users.AddRange(userA, userB);
        db.HouseholdConsumerConnections.Add(
            new HouseholdConsumerConnection
            {
                UserId = userA.Id,
                Provider = "games-database",
                ProtectedAccessToken = tokenProtector.Protect("gdi_user_a"),
                AccessTokenExpiresAt = DateTime.UtcNow.AddMinutes(10),
                ProtectedRefreshToken = tokenProtector.Protect("gdr_user_a"),
                RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(10),
                SourceConnectionId = Guid.NewGuid().ToString(),
                AccountId = "account-a",
                AccountDisplayName = "Account A",
                GrantedScopes = "profile.read games.read",
                Status = HouseholdConnectionStatus.Connected,
                ConnectedAt = DateTime.UtcNow,
            }
        );
        await db.SaveChangesAsync();

        var service = new HouseholdConsumerConnectionService(
            db,
            CreateRegistry(),
            new HouseholdConnectionCoordinator(),
            new TestHttpClientFactory(),
            dataProtection
        );

        var allowed = await service.GetAccessAsync(
            userA.Id,
            "games-database",
            "games.read",
            false,
            null,
            CancellationToken.None
        );
        var otherUser = await service.GetAccessAsync(
            userB.Id,
            "games-database",
            "games.read",
            false,
            null,
            CancellationToken.None
        );
        var missingScope = await service.GetAccessAsync(
            userA.Id,
            "games-database",
            "games.status.write",
            false,
            null,
            CancellationToken.None
        );

        Assert.Equal(HouseholdProviderAccessStatus.Success, allowed.Status);
        Assert.Equal("gdi_user_a", allowed.AccessToken);
        Assert.Equal(HouseholdProviderAccessStatus.ConnectionRequired, otherUser.Status);
        Assert.Equal(HouseholdProviderAccessStatus.MissingScope, missingScope.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewalIsScheduledWithoutAVisitAndKeepsTheProvidersGrant(bool persistent)
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await fixture.AddUserAsync("idle@example.test");
        var row = CreateConnection(user.Id, "Idle account", HouseholdConnectionStatus.Connected);
        var protection = new EphemeralDataProtectionProvider();
        var protector = protection.CreateProtector("Household.ConsumerConnections.Tokens.v1");
        row.ProtectedAccessToken = protector.Protect("old-access");
        row.ProtectedRefreshToken = protector.Protect("old-refresh");
        row.AccessTokenExpiresAt = DateTime.UtcNow.AddDays(-2);
        fixture.Db.HouseholdConsumerConnections.Add(row);
        await fixture.Db.SaveChangesAsync();
        using var handler = new RefreshHandler(row, persistent);
        using var client = new HttpClient(handler);
        var service = new HouseholdConsumerConnectionService(fixture.Db, CreateRegistry(), new HouseholdConnectionCoordinator(),
            new TestHttpClientFactory(client), protection);

        Assert.Equal(row.Id, Assert.Single(await service.GetRenewalsDueAsync(CancellationToken.None)));
        await service.RenewAsync(row.Id, CancellationToken.None);

        Assert.Equal(1, handler.Count);
        Assert.Equal(persistent ? "old-refresh" : "new-refresh", protector.Unprotect(row.ProtectedRefreshToken));
        Assert.Equal(persistent, row.RefreshTokenExpiresAt == DateTime.MaxValue);
        Assert.Equal(persistent, (await service.GetConnectionsAsync(user.Id, CancellationToken.None)).Single(item => item.Provider == "doit").PersistentRefreshGrant);
        Assert.Empty(await service.GetRenewalsDueAsync(CancellationToken.None));

        if (persistent)
        {
            row.AccessTokenExpiresAt = DateTime.UtcNow.AddDays(-90);
            await fixture.Db.SaveChangesAsync();
            fixture.Db.ChangeTracker.Clear();
            var restarted = new HouseholdConsumerConnectionService(fixture.Db, CreateRegistry(), new HouseholdConnectionCoordinator(),
                new TestHttpClientFactory(client), protection);
            var access = await restarted.GetAccessAsync(user.Id, "doit", "tasks.read", false, null, CancellationToken.None);
            Assert.Equal(HouseholdProviderAccessStatus.Success, access.Status);
            Assert.Equal(2, handler.Count);
        }
    }

    [Theory]
    [InlineData("invalid_grant")]
    [InlineData("refresh_token_reuse")]
    public async Task ARejectedPersistentGrantRequiresConsentRatherThanBeingRetried(string providerError)
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await fixture.AddUserAsync("revoked@example.test");
        var row = CreateConnection(user.Id, "Revoked account", HouseholdConnectionStatus.Connected);
        var protection = new EphemeralDataProtectionProvider();
        row.ProtectedRefreshToken = protection.CreateProtector("Household.ConsumerConnections.Tokens.v1").Protect("old-refresh");
        row.AccessTokenExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        row.RefreshTokenExpiresAt = DateTime.MaxValue;
        fixture.Db.HouseholdConsumerConnections.Add(row);
        await fixture.Db.SaveChangesAsync();
        using var handler = new RefreshHandler(row, persistent: true, failure: providerError);
        using var client = new HttpClient(handler);
        var service = new HouseholdConsumerConnectionService(fixture.Db, CreateRegistry(), new HouseholdConnectionCoordinator(),
            new TestHttpClientFactory(client), protection);

        var access = await service.GetAccessAsync(user.Id, "doit", "tasks.read", false, null, CancellationToken.None);
        Assert.Equal(HouseholdProviderAccessStatus.ConnectionRequired, access.Status);
        Assert.Equal("provider_grant_invalid", row.LastError);
        Assert.Empty(await service.GetRenewalsDueAsync(CancellationToken.None));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task AnUnreachableProviderIsRetriedSoonAndNotAfterADay()
    {
        await using var link = await Link.CreateAsync(new StubHandler(_ => throw new HttpRequestException("down")));
        link.Row.AccessTokenExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await link.Fixture.Db.SaveChangesAsync();

        var access = await link.Service.GetAccessAsync(link.UserId, "doit", "tasks.read", false, null, CancellationToken.None);
        Assert.Equal(HouseholdProviderAccessStatus.ProviderUnavailable, access.Status);
        Assert.Empty(await link.Service.GetRenewalsDueAsync(CancellationToken.None));

        link.Row.LastValidatedAt = DateTime.UtcNow.AddMinutes(-6);
        await link.Fixture.Db.SaveChangesAsync();
        Assert.Equal(link.Row.Id, Assert.Single(await link.Service.GetRenewalsDueAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task ALinkCanBeForgottenHereWhenTheProviderIsDown()
    {
        await using var link = await Link.CreateAsync(new StubHandler(_ => throw new HttpRequestException("down")));

        Assert.Equal(HouseholdDisconnectResult.UpstreamFailure,
            await link.Service.DisconnectAsync(link.UserId, "doit", false, CancellationToken.None));
        Assert.Equal("provider_unavailable", link.Row.LastError);
        Assert.Equal(HouseholdDisconnectResult.Success,
            await link.Service.DisconnectAsync(link.UserId, "doit", true, CancellationToken.None));
        Assert.Empty(await link.Fixture.Db.HouseholdConsumerConnections.ToListAsync());
    }

    [Fact]
    public async Task ALinkWithAnUnreadableTokenCanBeForgottenWithoutCallingTheProvider()
    {
        await using var link = await Link.CreateAsync(new StubHandler(_ => throw new InvalidOperationException("must not be called")));
        link.Row.ProtectedRefreshToken = "written with a lost key";
        await link.Fixture.Db.SaveChangesAsync();

        Assert.Equal(HouseholdDisconnectResult.UpstreamFailure,
            await link.Service.DisconnectAsync(link.UserId, "doit", false, CancellationToken.None));
        Assert.Equal("token_unavailable", link.Row.LastError);
        Assert.Equal(HouseholdDisconnectResult.Success,
            await link.Service.DisconnectAsync(link.UserId, "doit", true, CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task LinkingAgainAddsNewPermissionsAndClosesTheReplacedGrant(HttpStatusCode revocation)
    {
        var revoked = new List<string>();
        const string scopes = "calendar.read profile.read tasks.complete tasks.create tasks.read tasks.undo";
        var handler = new StubHandler(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
            if (request.RequestUri!.AbsolutePath.EndsWith("/revoke"))
            {
                revoked.Add(body.RootElement.GetProperty("token").GetString()!);
                return new HttpResponseMessage(revocation);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    tokenType = "Bearer", accessToken = "new-access", refreshToken = "new-refresh", expiresIn = 900,
                    refreshExpiresIn = 2592000, persistentRefreshGrant = true, scope = scopes, connectionId = "new-connection",
                    account = new { id = "account", displayName = "Account" },
                }),
            };
        });
        await using var link = await Link.CreateAsync(handler);
        link.Fixture.Db.HouseholdAuthorizationAttempts.Add(new HouseholdAuthorizationAttempt
        {
            UserId = link.UserId, Provider = "doit", StateHash = "old", ProtectedCodeVerifier = "old", RedirectUri = "https://old.example",
            RequestedScopes = "profile.read", ExpiresAt = DateTime.UtcNow.AddDays(-2),
        });
        await link.Fixture.Db.SaveChangesAsync();

        var before = (await link.Service.GetConnectionsAsync(link.UserId, CancellationToken.None)).Single(item => item.Provider == "doit");
        Assert.Equal(["calendar.read", "tasks.complete", "tasks.create", "tasks.undo"], before.MissingScopes!.Order());

        var started = await link.Service.AuthorizeAsync(link.UserId, "doit", CancellationToken.None);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(started.AuthorizationUrl!).Query)["state"].ToString();
        Assert.DoesNotContain(await link.Fixture.Db.HouseholdAuthorizationAttempts.AsNoTracking().ToListAsync(), item => item.StateHash == "old");
        var result = await link.Service.HandleCallbackAsync("doit", "code", state, null, CancellationToken.None);

        Assert.Contains("connection=connected", result.RedirectUrl);
        Assert.Equal(["old-refresh"], revoked);
        var after = (await link.Service.GetConnectionsAsync(link.UserId, CancellationToken.None)).Single(item => item.Provider == "doit");
        Assert.Equal(HouseholdConnectionStatus.Connected, after.Status);
        Assert.Empty(after.MissingScopes!);
    }

    private sealed class Link : IAsyncDisposable
    {
        public required UserSettingsServiceTests.TestDb Fixture { get; init; }
        public required HouseholdConsumerConnection Row { get; init; }
        public required HouseholdConsumerConnectionService Service { get; init; }
        public Guid UserId => Row.UserId;

        public static async Task<Link> CreateAsync(HttpMessageHandler handler)
        {
            var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
            var user = await fixture.AddUserAsync("linked@example.test");
            var protection = new EphemeralDataProtectionProvider();
            var protector = protection.CreateProtector("Household.ConsumerConnections.Tokens.v1");
            var row = CreateConnection(user.Id, "Linked account", HouseholdConnectionStatus.Connected);
            row.ProtectedAccessToken = protector.Protect("old-access");
            row.ProtectedRefreshToken = protector.Protect("old-refresh");
            row.RefreshTokenExpiresAt = DateTime.MaxValue;
            fixture.Db.HouseholdConsumerConnections.Add(row);
            await fixture.Db.SaveChangesAsync();
            return new Link
            {
                Fixture = fixture, Row = row,
                Service = new HouseholdConsumerConnectionService(fixture.Db, CreateRegistry(), new HouseholdConnectionCoordinator(),
                    new TestHttpClientFactory(new HttpClient(handler)), protection),
            };
        }

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private static User CreateUser(string email) =>
        new() { Email = email, UserName = email, PasswordHash = "test", IsActive = true };

    private static HouseholdConsumerConnection CreateConnection(
        Guid userId,
        string displayName,
        HouseholdConnectionStatus status
    ) =>
        new()
        {
            UserId = userId,
            Provider = "doit",
            ProtectedAccessToken = "protected-access",
            AccessTokenExpiresAt = DateTime.UtcNow.AddMinutes(10),
            ProtectedRefreshToken = "protected-refresh",
            RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(10),
            SourceConnectionId = Guid.NewGuid().ToString(),
            AccountId = Guid.NewGuid().ToString(),
            AccountDisplayName = displayName,
            GrantedScopes = "profile.read tasks.read",
            Status = status,
            ConnectedAt = DateTime.UtcNow,
        };

    private static HouseholdProviderRegistry CreateRegistry() =>
        new(
            Options.Create(
                new HouseholdConnectionSettings
                {
                    PublicUrl = "https://household.example",
                    ApiPublicUrl = "https://api.household.example",
                    DoItBaseUrl = "https://doit-api.example",
                    DoItOpenUrl = "https://doit.example",
                    GamesDatabaseBaseUrl = "https://games-api.example",
                    GamesDatabaseOpenUrl = "https://games.example",
                }
            )
        );

    private sealed class TestHttpClientFactory(HttpClient? client = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client ?? new();
    }

    private sealed class RefreshHandler(HouseholdConsumerConnection row, bool persistent, string? failure = null) : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            Assert.EndsWith("/api/integrations/household/v1/token", request.RequestUri!.AbsolutePath);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("old-refresh", payload.RootElement.GetProperty("refreshToken").GetString());
            Assert.True(payload.RootElement.GetProperty("persistentRefreshGrant").GetBoolean());
            if (failure is not null)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = failure }) };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    tokenType = "Bearer", accessToken = "new-access", refreshToken = persistent ? "old-refresh" : "new-refresh", expiresIn = 900, refreshExpiresIn = 2592000,
                    persistentRefreshGrant = persistent,
                    scope = row.GrantedScopes, connectionId = row.SourceConnectionId,
                    account = new { id = row.AccountId, displayName = row.AccountDisplayName },
                }),
            };
        }
    }
}
