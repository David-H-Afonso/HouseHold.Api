using Household.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Household.Api.Services;

/// <summary>Names and emails share one namespace, so whatever is typed at sign-in means a single account.</summary>
public static class UserNames
{
    public static Task<bool> IsTakenAsync(
        AppDbContext db, string email, string userName, Guid? exceptUserId, CancellationToken cancellationToken)
    {
        email = email.Trim().ToLower();
        userName = userName.Trim().ToLower();
        return db.Users.AnyAsync(
            user => user.Id != exceptUserId
                && (user.Email.ToLower() == email || user.Email.ToLower() == userName
                    || user.UserName.ToLower() == email || user.UserName.ToLower() == userName),
            cancellationToken);
    }
}
