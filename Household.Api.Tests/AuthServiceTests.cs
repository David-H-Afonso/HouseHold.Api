using Household.Api.Configuration;
using Household.Api.Models.Auth;
using Household.Api.Services;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Household.Api.Tests;

public sealed class AuthServiceTests
{
    private const string CurrentPassword = "Current!Password9";

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_DoesNotChangeCredentialsOrSessions()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await AddUserAsync(fixture, CurrentPassword);
        var session = await AddSessionAsync(fixture, user.Id, "wrong-current-session");
        var originalHash = user.PasswordHash;
        var service = CreateService(fixture);

        var error = await service.ChangePasswordAsync(
            user.Id,
            null,
            "Wrong!Password9",
            "Replacement!Password8",
            CancellationToken.None
        );

        Assert.Equal("invalid_current_password", error);
        Assert.Equal(originalHash, user.PasswordHash);
        Assert.Equal(0, user.SessionVersion);
        Assert.Null(session.RevokedAt);
        Assert.Empty(fixture.Db.AuditEvents);
    }

    [Fact]
    public async Task ChangePassword_EmptyNewPassword_DoesNotChangeCredentialsOrSessions()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await AddUserAsync(fixture, CurrentPassword);
        var session = await AddSessionAsync(fixture, user.Id, "weak-password-session");
        var originalHash = user.PasswordHash;
        var service = CreateService(fixture);

        var error = await service.ChangePasswordAsync(
            user.Id,
            null,
            CurrentPassword,
            "",
            CancellationToken.None
        );

        Assert.Equal("invalid_password", error);
        Assert.Equal(originalHash, user.PasswordHash);
        Assert.Equal(0, user.SessionVersion);
        Assert.Null(session.RevokedAt);
        Assert.Empty(fixture.Db.AuditEvents);
    }

    [Fact]
    public async Task ChangePassword_Success_ChangesHashAndRevokesTheOtherSessions()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await AddUserAsync(fixture, CurrentPassword);
        user.RequiresPasswordChange = true;
        user.SessionVersion = 4;
        var activeSession = await AddSessionAsync(fixture, user.Id, "active-session");
        var expiredSession = await AddSessionAsync(fixture, user.Id, "expired-session", DateTime.UtcNow.AddMinutes(-1));
        var originalHash = user.PasswordHash;
        var service = CreateService(fixture);
        const string newPassword = "1";

        var error = await service.ChangePasswordAsync(
            user.Id,
            null,
            CurrentPassword,
            newPassword,
            CancellationToken.None
        );

        Assert.Null(error);
        Assert.NotEqual(originalHash, user.PasswordHash);
        Assert.True(BCrypt.Net.BCrypt.Verify(newPassword, user.PasswordHash));
        Assert.False(BCrypt.Net.BCrypt.Verify(CurrentPassword, user.PasswordHash));
        Assert.False(user.RequiresPasswordChange);
        Assert.Equal(4, user.SessionVersion);
        Assert.NotNull(activeSession.RevokedAt);
        Assert.NotNull(expiredSession.RevokedAt);

        var audit = Assert.Single(fixture.Db.AuditEvents);
        Assert.Equal(user.Id, audit.ActorUserId);
        Assert.Equal(user.Id, audit.TargetUserId);
        Assert.Equal("user.password_changed", audit.Action);
        Assert.Null(audit.SummaryJson);
    }

    [Fact]
    public async Task Login_ReportsAndClaimsRequiredPasswordChange()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await AddUserAsync(fixture, CurrentPassword);
        user.RequiresPasswordChange = true;
        await fixture.Db.SaveChangesAsync();
        var service = CreateService(fixture);

        var result = await service.LoginAsync(user.Email, CurrentPassword, null, null);

        Assert.NotNull(result);
        Assert.True(result.RequiresPasswordChange);
        var token = new JwtSecurityTokenHandler().ReadJwtToken(result.AccessToken);
        Assert.Equal("true", token.Claims.Single(claim => claim.Type == "requiresPasswordChange").Value);
    }

    [Fact]
    public async Task Refresh_RequiredPasswordChange_DoesNotIssueOrRotateTokens()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await AddUserAsync(fixture, CurrentPassword);
        user.RequiresPasswordChange = true;
        const string rawRefreshToken = "required-change-refresh-token";
        var session = await AddSessionAsync(fixture, user.Id, AuthService.HashToken(rawRefreshToken));
        await fixture.Db.SaveChangesAsync();
        var service = CreateService(fixture);

        var result = await service.RefreshAsync(rawRefreshToken, null, null);

        Assert.Null(result);
        Assert.Null(session.RevokedAt);
        Assert.Single(fixture.Db.RefreshTokens);
    }

    [Fact]
    public async Task Login_AcceptsTheNameButNeverGuessesBetweenTwoAccounts()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await AddUserAsync(fixture, "1");
        user.UserName = "Ana";
        await fixture.Db.SaveChangesAsync();
        var service = CreateService(fixture);

        Assert.Equal(user.Id, (await service.LoginAsync(" ANA ", "1", null, null))?.UserId);
        Assert.Equal(user.Id, (await service.LoginAsync(user.Email.ToUpperInvariant(), "1", null, null))?.UserId);
        Assert.Null(await service.CreateUserAsync("other@example.test", "ana", "1", false));

        var other = await AddUserAsync(fixture, "1");
        other.UserName = "ana";
        await fixture.Db.SaveChangesAsync();
        Assert.Null(await service.LoginAsync("ana", "1", null, null));
        Assert.Equal(other.Id, (await service.LoginAsync(other.Email, "1", null, null))?.UserId);
    }

    [Fact]
    public async Task Sessions_SurviveRenewalAndCloseOneByOne()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var user = await AddUserAsync(fixture, "1");
        var service = CreateService(fixture);
        var phone = (await service.LoginAsync(user.Email, "1", "phone", null))!;
        var pc = (await service.LoginAsync(user.Email, "1", "pc", null))!;
        var pcSession = SessionOf(pc.AccessToken);
        var renewed = await service.RefreshAsync(pc.RefreshToken, "pc", null);
        Assert.Equal(pcSession, SessionOf(renewed!.AccessToken));

        var sessions = await service.GetSessionsAsync(user.Id, pcSession, CancellationToken.None);
        Assert.Equal(2, sessions.Count);
        Assert.Equal("pc", Assert.Single(sessions, session => session.IsCurrent).Device);

        var phoneSession = SessionOf(phone.AccessToken);
        Assert.False(await service.CloseSessionAsync(Guid.NewGuid(), phoneSession, CancellationToken.None));
        Assert.True(await service.CloseSessionAsync(user.Id, phoneSession, CancellationToken.None));
        fixture.Db.ChangeTracker.Clear(); // Every request works with its own context.
        Assert.False(await service.IsSessionActiveAsync(user.Id, phoneSession, CancellationToken.None));
        Assert.Null(await service.RefreshAsync(phone.RefreshToken, null, null));
        Assert.True(await service.IsSessionActiveAsync(user.Id, pcSession, CancellationToken.None));

        var tablet = SessionOf((await service.LoginAsync(user.Email, "1", "tablet", null))!.AccessToken);
        Assert.Null(await service.ChangePasswordAsync(user.Id, pcSession, "1", "2", CancellationToken.None));
        Assert.False(await service.IsSessionActiveAsync(user.Id, tablet, CancellationToken.None));
        Assert.True(await service.IsSessionActiveAsync(user.Id, pcSession, CancellationToken.None));
    }

    private static Guid SessionOf(string accessToken) => Guid.Parse(
        new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Claims.Single(claim => claim.Type == HouseholdClaimTypes.SessionId).Value);

    private static AuthService CreateService(UserSettingsServiceTests.TestDb fixture) =>
        new(
            fixture.Db,
            Options.Create(
                new JwtSettings
                {
                    SecretKey = "test-secret-key-that-is-at-least-32-characters",
                }
            ),
            NullLogger<AuthService>.Instance
        );

    private static async Task<User> AddUserAsync(UserSettingsServiceTests.TestDb fixture, string password)
    {
        var user = new User
        {
            Email = $"{Guid.NewGuid():N}@example.test",
            UserName = "Auth Test User",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 4),
        };
        fixture.Db.Users.Add(user);
        await fixture.Db.SaveChangesAsync();
        return user;
    }

    private static async Task<RefreshToken> AddSessionAsync(
        UserSettingsServiceTests.TestDb fixture,
        Guid userId,
        string tokenHash,
        DateTime? expiresAt = null
    )
    {
        var session = new RefreshToken
        {
            UserId = userId,
            TokenHash = tokenHash,
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddDays(1),
        };
        fixture.Db.RefreshTokens.Add(session);
        await fixture.Db.SaveChangesAsync();
        return session;
    }
}
