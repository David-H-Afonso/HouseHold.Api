namespace Household.Api.DTOs;

public record TrailQuestSummaryDto(DateOnly Date, TrailQuestStepsDto? Steps, TrailQuestJourneyDto? Journey);

public record TrailQuestStepsDto(int Today, int Goal, double DistanceKm);

public record TrailQuestJourneyDto(
    string Name,
    string Region,
    double DistanceKm,
    double TotalKm,
    double ProgressPercent,
    string? NextCheckpoint,
    double NextCheckpointRemainingKm
);
