using Household.Api.DTOs;
using Household.Api.Models.Auth;

namespace Household.Api.Services;

public interface IAuthService
{
    Task<LoginResponse?> LoginAsync(string userNameOrEmail, string password, string? userAgent, string? deviceName);
    Task<RefreshResponse?> RefreshAsync(string rawRefreshToken, string? userAgent, string? deviceName);
    Task<bool> LogoutAsync(string rawRefreshToken);
    Task<int> LogoutAllAsync(Guid userId);
    Task<bool> IsSessionActiveAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    Task<List<UserSessionDto>> GetSessionsAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken);
    Task<bool> CloseSessionAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    Task CloseOtherSessionsAsync(Guid userId, Guid? currentSessionId, CancellationToken cancellationToken);
    Task<string?> ChangePasswordAsync(
        Guid userId,
        Guid? currentSessionId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken
    );
    Task<User?> CreateUserAsync(string email, string userName, string password, bool isAdmin);
    string HashPassword(string password);
    bool VerifyPassword(string password, string hash);
}
