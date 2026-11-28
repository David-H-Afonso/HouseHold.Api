using System.Net;
using Household.Api.Application.Interfaces;

namespace Household.Api.Application.Exceptions;

public sealed class IntegrationGatewayException(
    HttpStatusCode statusCode,
    string message,
    string code = "provider_error",
    bool reconcilable = false
) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public bool Reconcilable { get; } = reconcilable;

    public static IntegrationGatewayException FromProviderAccess(HouseholdProviderAccessStatus status, string name) => status switch
    {
        HouseholdProviderAccessStatus.MissingScope => new(HttpStatusCode.Forbidden, $"{name} permission is missing.", "permission_missing"),
        HouseholdProviderAccessStatus.NotConfigured => new(HttpStatusCode.Conflict, $"{name} is not configured.", "provider_not_configured"),
        HouseholdProviderAccessStatus.HostedOnly => new(HttpStatusCode.Conflict, $"Authorize {name} on the published Household site.", "provider_link_hosted"),
        HouseholdProviderAccessStatus.ProviderUnavailable => new(HttpStatusCode.BadGateway, $"{name} is unavailable.", "provider_unavailable"),
        _ => new(HttpStatusCode.Conflict, $"Connect {name} to continue.", "provider_reconnect_required"),
    };
}
