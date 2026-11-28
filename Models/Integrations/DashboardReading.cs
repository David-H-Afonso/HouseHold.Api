using Household.Api.Models.Auth;

namespace Household.Api.Models.Integrations;

public sealed class DashboardReading
{
    public Guid UserId { get; set; }
    public string WidgetType { get; set; } = "";
    public string InputKey { get; set; } = "";
    public string? PayloadJson { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public string? ErrorCode { get; set; }
    public int Failures { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public User User { get; set; } = null!;
}
