using Household.Api.Application.Interfaces;
using Household.Api.DTOs;

namespace Household.Api.Infrastructure.Integrations.MealAgenda;

public sealed class MealAgendaClient(HttpClient httpClient, IHouseholdProviderAccessService connectionAccess)
    : HouseholdProviderClientBase(httpClient, connectionAccess, "mealagenda", "MealAgenda")
{
    public Task<MealAgendaSummaryDto> GetSummaryAsync(Guid userId, string date, CancellationToken cancellationToken) =>
        GetRequiredAsync<MealAgendaSummaryDto>(userId, "mealplan.read",
            $"/api/integrations/household/v1/summary?date={Uri.EscapeDataString(date)}", cancellationToken);
}
