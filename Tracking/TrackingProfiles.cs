using Household.Api.Data;
using Microsoft.EntityFrameworkCore;
using Watchboard.Api.Data;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tracking;

public sealed class TrackingProfiles(AppDbContext household, WatchboardDbContext tracking, OperationGate gate)
{
    public async Task<bool> EnsureAsync(Guid id, CancellationToken ct)
    {
        if (id == DefaultAccount.AdminId) return false;
        var account = await household.Users.AsNoTracking().Where(user => user.Id == id && user.IsActive && !user.RequiresPasswordChange)
            .Select(user => new { user.UserName, user.IsAdmin }).SingleOrDefaultAsync(ct);
        if (account is null) return false;
        var profile = await tracking.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
        if (profile is { Enabled: true } && profile.Username == account.UserName && profile.IsAdmin == account.IsAdmin) return true;

        using var lease = await gate.AcquireAsync(ct);
        if (lease is null) return false;
        profile = await tracking.Users.SingleOrDefaultAsync(item => item.Id == id, ct);
        if (profile is null)
        {
            profile = new AppUser { Id = id, NormalizedUsername = id.ToString("N") };
            tracking.Users.Add(profile);
        }
        profile.Username = account.UserName;
        profile.DisplayName = account.UserName;
        profile.IsAdmin = account.IsAdmin;
        profile.Enabled = true;
        await tracking.SaveChangesAsync(ct);
        // Request handlers may subsequently track and update the same profile.
        tracking.Entry(profile).State = EntityState.Detached;
        return true;
    }

    public async Task SynchronizeAsync(CancellationToken ct)
    {
        var active = await household.Users.AsNoTracking().Where(user => user.IsActive && !user.RequiresPasswordChange && user.Id != DefaultAccount.AdminId)
            .Select(user => user.Id).ToListAsync(ct);
        await tracking.Users.Where(user => user.Enabled && !active.Contains(user.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.Enabled, false), ct);
        await tracking.Users.Where(user => !user.Enabled && active.Contains(user.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.Enabled, true), ct);
    }
}
