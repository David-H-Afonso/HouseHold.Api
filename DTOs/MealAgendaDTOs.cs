namespace Household.Api.DTOs;

public record MealAgendaSummaryDto(DateOnly Date, IReadOnlyList<MealAgendaMealDto>? Meals, int? ToBuy);

/// <summary>Type is "meal", or "prep" for something to cook ahead.</summary>
public record MealAgendaMealDto(int Id, string Title, string? Time, string Type, double Servings, bool Done);
