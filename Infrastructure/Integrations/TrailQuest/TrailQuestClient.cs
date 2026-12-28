using Household.Api.Application.Interfaces;
using Household.Api.DTOs;

namespace Household.Api.Infrastructure.Integrations.TrailQuest;

public sealed class TrailQuestClient(HttpClient httpClient, IHouseholdProviderAccessService connectionAccess)
    : HouseholdProviderClientBase(httpClient, connectionAccess, "trailquest", "TrailQuest")
{
    public Task<TrailQuestSummaryDto> GetSummaryAsync(Guid userId, CancellationToken cancellationToken) =>
        GetRequiredAsync<TrailQuestSummaryDto>(userId, "steps.read", "/api/integrations/household/v1/summary", cancellationToken);
}
