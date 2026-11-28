using System.Security.Claims;
using System.Text.Json;
using Watchboard.Api.Contracts;
using Watchboard.Api.Models;

namespace Watchboard.Api.Services;

internal static class TrackingAccountExtensions
{
    public static Guid UserId(this ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static UserDto ToDto(this AppUser user) => new(user.Id, user.Username, user.DisplayName, user.IsAdmin, user.Enabled);

    public static WidgetPreferences Preferences(this AppUser user) => new(user.OnlyActionable, user.ShowVersions,
        user.ShowGames, user.ShowSales, user.ShowPriceDrops, user.ShowErrors, user.MaxItems,
        user.SoftwareLocationIdsJson is null ? null : JsonSerializer.Deserialize<Guid[]>(user.SoftwareLocationIdsJson), user.SoftwareUpdatesOnly);

    public static void SetPreferences(this AppUser user, WidgetPreferences preferences)
    {
        user.OnlyActionable = preferences.OnlyActionable;
        user.ShowVersions = preferences.ShowVersions;
        user.ShowGames = preferences.ShowGames;
        user.ShowSales = preferences.ShowSales;
        user.ShowPriceDrops = preferences.ShowPriceDrops;
        user.ShowErrors = preferences.ShowErrors;
        user.MaxItems = preferences.MaxItems;
        user.SoftwareLocationIdsJson = preferences.SoftwareLocationIds is null ? null : JsonSerializer.Serialize(preferences.SoftwareLocationIds);
        user.SoftwareUpdatesOnly = preferences.SoftwareUpdatesOnly;
    }
}
