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
    public async Task GetConnections_ReturnsFiveProvidersAndIsolatesUsers()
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

        var service = new HouseholdConsumerConnectionService(
            db,
            CreateRegistry(),
            new HouseholdConnectionCoordinator(),
            new TestHttpClientFactory(),
            new EphemeralDataProtectionProvider()
        );

        var result = await service.GetConnectionsAsync(userA.Id, CancellationToken.None);

        Assert.Equal(5, result.Count);
        var doIt = result.Single(item => item.Provider == "doit");
        Assert.Equal(HouseholdConnectionStatus.Connected, doIt.Status);
        Assert.Equal("Account A", doIt.AccountDisplayName);
        Assert.DoesNotContain(result, item => item.AccountDisplayName == "Account B");
        Assert.Equal(4, result.Count(item => item.Status == HouseholdConnectionStatus.Disconnected));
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

    [Fact]
    public async Task RenewalIsScheduledWithoutAVisitAndRotatesOnlyTheStoredGrant()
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
        using var handler = new RefreshHandler(row);
        using var client = new HttpClient(handler);
        var service = new HouseholdConsumerConnectionService(fixture.Db, CreateRegistry(), new HouseholdConnectionCoordinator(),
            new TestHttpClientFactory(client), protection);

        Assert.Equal(row.Id, Assert.Single(await service.GetRenewalsDueAsync(CancellationToken.None)));
        await service.RenewAsync(row.Id, CancellationToken.None);

        Assert.Equal(1, handler.Count);
        Assert.Equal("new-refresh", protector.Unprotect(row.ProtectedRefreshToken));
        Assert.Empty(await service.GetRenewalsDueAsync(CancellationToken.None));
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

    private sealed class RefreshHandler(HouseholdConsumerConnection row) : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            Assert.EndsWith("/api/integrations/household/v1/token", request.RequestUri!.AbsolutePath);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("old-refresh", payload.RootElement.GetProperty("refreshToken").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    tokenType = "Bearer", accessToken = "new-access", refreshToken = "new-refresh", expiresIn = 900, refreshExpiresIn = 2592000,
                    scope = row.GrantedScopes, connectionId = row.SourceConnectionId,
                    account = new { id = row.AccountId, displayName = row.AccountDisplayName },
                }),
            };
        }
    }
}
