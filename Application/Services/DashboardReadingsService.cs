using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Household.Api.Application.Exceptions;
using Household.Api.Application.Interfaces;
using Household.Api.Data;
using Household.Api.DTOs;
using Household.Api.Infrastructure.Integrations.MealAgenda;
using Household.Api.Infrastructure.Integrations.TrailQuest;
using Household.Api.Models.Integrations;
using Household.Api.Tracking;
using Microsoft.EntityFrameworkCore;
using Watchboard.Api.Services;

namespace Household.Api.Application.Services;

public sealed record DashboardReadingDto(string State, JsonElement? Data, DateTime? LastSuccessAt, DateTime? LastAttemptAt, string? ErrorCode);

internal sealed record DashboardReadingPlan(
    Guid UserId, string WidgetType, string InputKey, string TimeZone, string Date,
    int[] GameStatuses, string SpriteSource, string PokemonMode, int? PokemonTag, string? UnavailableReason);

public sealed class DashboardReadingsService(
    AppDbContext db, IUserSettingsService settings, HouseholdProviderRegistry providers, IServiceProvider services,
    ILogger<DashboardReadingsService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly IReadOnlyDictionary<string, (string Provider, string Scope)> Grants =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["doit"] = ("doit", "tasks.read"),
            ["calendar"] = ("doit", "calendar.read"),
            ["games"] = ("games-database", "games.read"),
            ["jellywatch"] = ("jellywatch", "activity.read"),
            ["warcraft"] = ("warcraft-archive", "dashboard.read"),
            ["pokemon"] = ("beast-vault", "pokemon.read"),
            ["mealagenda"] = ("mealagenda", "mealplan.read"),
            ["trailquest"] = ("trailquest", "steps.read"),
        };

    public async Task<IReadOnlyDictionary<string, DashboardReadingDto>> ReadAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var plans = await GetPlansAsync(userId, now, ct);
        var entries = await GetStoredAsync(userId, ct);
        return plans.ToDictionary(plan => plan.WidgetType, plan =>
        {
            if (plan.UnavailableReason == "no_filters")
                return new DashboardReadingDto("ready", JsonSerializer.SerializeToElement(Array.Empty<object>()), null, null, null);
            if (plan.UnavailableReason is { } reason)
                return new DashboardReadingDto("unavailable", null, null, null, reason);
            if (!entries.TryGetValue(plan.WidgetType, out var entry) || entry.InputKey != plan.InputKey)
                return new DashboardReadingDto("pending", null, null, null, null);

            var payload = entry.PayloadJson is { } json ? JsonSerializer.Deserialize<JsonElement>(json) : (JsonElement?)null;
            var stale = entry.ErrorCode is not null || entry.LastSuccessAt < now.AddSeconds(-2 * IntervalFor(plan.WidgetType));
            var state = payload is null ? (entry.ErrorCode is null ? "pending" : "unavailable") : (stale ? "stale" : "ready");
            return new DashboardReadingDto(state, payload, Utc(entry.LastSuccessAt), Utc(entry.LastAttemptAt), entry.ErrorCode);
        }, StringComparer.Ordinal);
    }

    public async Task RequestRefreshAsync(Guid userId, CancellationToken ct, string? widgetType = null)
    {
        var now = DateTime.UtcNow;
        var due = now.AddSeconds(-20);
        var query = db.DashboardReadings.Where(entry => entry.UserId == userId);
        if (widgetType is not null)
        {
            await query.Where(entry => entry.WidgetType == widgetType)
                .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.NextAttemptAt, now)
                    .SetProperty(entry => entry.LeaseId, (Guid?)null).SetProperty(entry => entry.LeaseUntil, (DateTime?)null), ct);
            return;
        }
        await query.Where(entry => entry.LeaseId == null && (entry.LastAttemptAt == null || entry.LastAttemptAt < due))
            .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.NextAttemptAt, now), ct);
    }

    public async Task PatchTodayAsync(Guid userId, DoItOccurrenceActionDto occurrence, CancellationToken ct)
    {
        try
        {
            await ApplyOccurrenceAsync(userId, occurrence, ct);
        }
        catch (Exception exception) when (exception is DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The upstream mutation is already committed. A failed cache update must not turn it into a failed action.
            logger.LogWarning("Could not reconcile the saved Today widget ({ErrorType})", exception.GetType().Name);
        }
    }

    private async Task ApplyOccurrenceAsync(Guid userId, DoItOccurrenceActionDto occurrence, CancellationToken ct)
    {
        var plan = (await GetPlansAsync(userId, DateTime.UtcNow, ct)).FirstOrDefault(candidate =>
            candidate.WidgetType == "doit" && candidate.Date == occurrence.OccurrenceDate && candidate.UnavailableReason == null);
        if (plan is null) return;
        var row = await db.DashboardReadings.AsNoTracking().FirstOrDefaultAsync(entry =>
            entry.UserId == userId && entry.WidgetType == "doit" && entry.InputKey == plan.InputKey, ct);
        if (row?.PayloadJson is not { } payload) return;
        var current = JsonSerializer.Deserialize<DoItNowDto>(payload, JsonOptions);
        var task = current?.Tasks.FirstOrDefault(item => item.OccurrenceId == occurrence.OccurrenceId);
        if (current is null || task is null) return;
        var progress = AdjustProgress(AdjustProgress(current.Progress, task.OccurrenceStatus, -1), occurrence.OccurrenceStatus, 1);
        var updated = current with
        {
            Progress = progress,
            Tasks = current.Tasks.Select(item => item.OccurrenceId == occurrence.OccurrenceId
                ? item with { OccurrenceStatus = occurrence.OccurrenceStatus } : item).ToArray(),
        };
        await db.DashboardReadings.Where(entry => entry.UserId == userId && entry.WidgetType == "doit"
                && entry.InputKey == plan.InputKey && entry.PayloadJson == payload)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.PayloadJson, JsonSerializer.Serialize(updated, JsonOptions))
                .SetProperty(entry => entry.LeaseId, (Guid?)null)
                .SetProperty(entry => entry.LeaseUntil, (DateTime?)null)
                .SetProperty(entry => entry.NextAttemptAt, DateTime.UtcNow.AddSeconds(5)), ct);
    }

    private static DoItProgressDto AdjustProgress(DoItProgressDto value, string status, int delta) =>
        status.Replace("_", "").Replace(" ", "").ToLowerInvariant() switch
        {
            "done" or "completed" => value with { Done = Math.Max(0, value.Done + delta) },
            "missed" => value with { Missed = Math.Max(0, value.Missed + delta) },
            "notapplicable" => value with { NotApplicable = Math.Max(0, value.NotApplicable + delta) },
            "pending" => value with { Pending = Math.Max(0, value.Pending + delta) },
            _ => value,
        };

    internal async Task<IReadOnlyList<DashboardReadingPlan>> GetDueAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var activeUsers = await db.Users.Where(user => user.IsActive && !user.RequiresPasswordChange).Select(user => user.Id).ToListAsync(ct);
        var due = new List<DashboardReadingPlan>();
        foreach (var userId in activeUsers)
        {
            var plans = await GetPlansAsync(userId, now, ct);
            var stored = await db.DashboardReadings.AsNoTracking().Where(entry => entry.UserId == userId)
                .Select(entry => new { entry.WidgetType, entry.InputKey, entry.NextAttemptAt, entry.LeaseUntil })
                .ToDictionaryAsync(entry => entry.WidgetType, ct);
            due.AddRange(plans.Where(plan => plan.UnavailableReason is null &&
                (!stored.TryGetValue(plan.WidgetType, out var row) ||
                    ((row.LeaseUntil is null || row.LeaseUntil <= now) && (row.InputKey != plan.InputKey || row.NextAttemptAt <= now)))));
        }
        return due;
    }

    internal async Task RefreshOneAsync(DashboardReadingPlan plan, CancellationToken stoppingToken)
    {
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO DashboardReadings (UserId, WidgetType, InputKey, NextAttemptAt, Failures)
            SELECT {plan.UserId}, {plan.WidgetType}, {plan.InputKey}, {now}, 0
            WHERE EXISTS (SELECT 1 FROM Users WHERE Id = {plan.UserId} AND IsActive = 1)
            ON CONFLICT (UserId, WidgetType) DO NOTHING
            """, stoppingToken);

        var lease = Guid.NewGuid();
        var row = db.DashboardReadings.Where(entry => entry.UserId == plan.UserId && entry.WidgetType == plan.WidgetType);
        var started = await row.Where(entry => (entry.LeaseUntil == null || entry.LeaseUntil <= now)
                && (entry.InputKey != plan.InputKey || entry.NextAttemptAt <= now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.PayloadJson, entry => entry.InputKey == plan.InputKey ? entry.PayloadJson : null)
                .SetProperty(entry => entry.LastSuccessAt, entry => entry.InputKey == plan.InputKey ? entry.LastSuccessAt : null)
                .SetProperty(entry => entry.Failures, entry => entry.InputKey == plan.InputKey ? entry.Failures : 0)
                .SetProperty(entry => entry.InputKey, plan.InputKey)
                .SetProperty(entry => entry.LastAttemptAt, now)
                .SetProperty(entry => entry.LeaseId, lease)
                .SetProperty(entry => entry.LeaseUntil, now.AddMinutes(1)), stoppingToken);
        if (started == 0) return;

        var claim = row.Where(entry => entry.LeaseId == lease);
        string? json = null;
        string? error = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var result = await FetchAsync(plan, budget.Token);
            json = JsonSerializer.Serialize(result, JsonOptions);
        }
        catch (IntegrationGatewayException exception)
        {
            error = exception.Code;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            error = "provider_timeout";
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            error = "provider_unavailable";
            logger.LogWarning("Dashboard reading {WidgetType} failed ({ErrorType})", plan.WidgetType, exception.GetType().Name);
        }

        var finished = DateTime.UtcNow;
        if (error is null)
        {
            var interval = IntervalFor(plan.WidgetType);
            await claim.ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.PayloadJson, json)
                .SetProperty(entry => entry.LastSuccessAt, finished)
                .SetProperty(entry => entry.NextAttemptAt, finished.AddSeconds(interval))
                .SetProperty(entry => entry.ErrorCode, (string?)null)
                .SetProperty(entry => entry.Failures, 0)
                .SetProperty(entry => entry.LeaseId, (Guid?)null)
                .SetProperty(entry => entry.LeaseUntil, (DateTime?)null), stoppingToken);
        }
        else
        {
            var failures = await claim.Select(entry => (int?)entry.Failures).SingleOrDefaultAsync(stoppingToken);
            if (failures is null) return;
            var attempts = Math.Min(6, failures.Value + 1);
            var next = finished.AddSeconds(Math.Min(900, 30 * (1 << attempts)));
            var hidePrivateData = error is "provider_reconnect_required" or "provider_link_hosted" or "provider_not_configured"
                or "permission_missing" or "jellyfin_user_not_mapped" or "jellyfin_not_configured";
            await claim.ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.PayloadJson, entry => hidePrivateData ? null : entry.PayloadJson)
                .SetProperty(entry => entry.ErrorCode, error)
                .SetProperty(entry => entry.Failures, attempts)
                .SetProperty(entry => entry.NextAttemptAt, next)
                .SetProperty(entry => entry.LeaseId, (Guid?)null)
                .SetProperty(entry => entry.LeaseUntil, (DateTime?)null), stoppingToken);
        }
    }

    private async Task<IReadOnlyList<DashboardReadingPlan>> GetPlansAsync(Guid userId, DateTime now, CancellationToken ct)
    {
        var savedLayout = await db.DashboardWidgets.AsNoTracking().Where(widget => widget.UserId == userId).ToListAsync(ct);
        var visible = settings.GetWidgetCatalog().Where(widget =>
            savedLayout.FirstOrDefault(item => item.WidgetType == widget.Type)?.Enabled ?? widget.DefaultVisible).ToArray();
        if (visible.Length == 0) return [];

        var prefs = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(pref => pref.UserId == userId, ct);
        var zone = prefs?.TimeZoneId ?? "UTC";
        var date = TimeZoneInfo.ConvertTimeFromUtc(now, TimeZoneInfo.FindSystemTimeZoneById(zone)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var statuses = JsonSerializer.Deserialize<int[]>(prefs?.GamesStatusOrderJson ?? "[]") ?? [];
        var (pokemonMode, pokemonTag) = ReadPokemonSettings(savedLayout.FirstOrDefault(item => item.WidgetType == "pokemon")?.SettingsJson);
        var grants = await db.HouseholdConsumerConnections.AsNoTracking().Where(item => item.UserId == userId)
            .Select(item => new { item.Provider, item.Id, item.SourceConnectionId, item.AccountId, item.GrantedScopes, item.Status })
            .ToDictionaryAsync(item => item.Provider, ct);
        var jellyfinConfig = visible.Any(widget => widget.Type == "jellyfin")
            ? await db.Integrations.AsNoTracking().Where(item => item.Type == IntegrationType.Jellyfin && item.Enabled)
                .Select(item => (Guid?)item.ConfigurationVersion).FirstOrDefaultAsync(ct)
            : null;

        return visible.Select(widget =>
        {
            string? reason = null;
            string? accountKey = null;
            if (Grants.TryGetValue(widget.Type, out var requirement))
            {
                if (!providers.TryGet(requirement.Provider, out var provider) || !provider.Configured)
                    reason = "provider_not_configured";
                else if (!grants.TryGetValue(requirement.Provider, out var grant) || grant.Status is HouseholdConnectionStatus.Disconnected or HouseholdConnectionStatus.Expired)
                    reason = provider.HostedSettingsUrl is null ? "provider_reconnect_required" : "provider_link_hosted";
                else if (!grant.GrantedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(requirement.Scope, StringComparer.Ordinal))
                    reason = "provider_scope_missing";
                else
                    accountKey = $"{provider.BaseUrl}:{grant.Id}:{grant.SourceConnectionId}:{grant.AccountId}:{grant.GrantedScopes}";
            }
            if (widget.Type == "jellyfin")
                reason = string.IsNullOrEmpty(prefs?.JellyfinUserId) ? "jellyfin_user_not_mapped" : jellyfinConfig is null ? "jellyfin_not_configured" : null;
            if (reason is null && (widget.Type == "games" && statuses.Length == 0 || widget.Type == "pokemon" && pokemonMode == "tag" && pokemonTag is null))
                reason = "no_filters";

            var input = widget.Type switch
            {
                "doit" => $"{zone}:{date}",
                "jellywatch" => zone,
                "games" => string.Join(',', statuses),
                "pokemon" => $"{prefs?.PokemonSpriteSource}:{pokemonMode}:{pokemonTag}",
                "jellyfin" => $"{prefs?.JellyfinUserId}:{jellyfinConfig}",
                "github-actions" => prefs?.HiddenGitHubReposJson,
                _ => null,
            };
            var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { "1", widget.Type, input, accountKey })));
            return new DashboardReadingPlan(userId, widget.Type, key, zone, date, statuses, prefs?.PokemonSpriteSource ?? "home", pokemonMode, pokemonTag, reason);
        }).ToArray();
    }

    private Task<Dictionary<string, DashboardReading>> GetStoredAsync(Guid userId, CancellationToken ct) =>
        db.DashboardReadings.AsNoTracking().Where(entry => entry.UserId == userId).ToDictionaryAsync(entry => entry.WidgetType, ct);

    private async Task<object> FetchAsync(DashboardReadingPlan plan, CancellationToken ct)
    {
        var id = plan.UserId;
        var now = DateTimeOffset.UtcNow;
        return plan.WidgetType switch
        {
            "doit" => await services.GetRequiredService<IDoItClient>().GetNowAsync(id, plan.Date, plan.TimeZone, ct),
            "calendar" => (await services.GetRequiredService<IDoItClient>().GetCalendarEventsAsync(id, now, now.AddDays(31), ct)).Take(20).ToArray(),
            "games" => await FetchGamesAsync(plan, ct),
            "jellywatch" => (await services.GetRequiredService<IJellywatchClient>().GetDashboardAsync(id, plan.TimeZone, ct)).Upcoming.Take(24).ToArray(),
            "warcraft" => await services.GetRequiredService<IWarcraftArchiveClient>().GetWeeklyAsync(id, ct),
            "pokemon" => (await services.GetRequiredService<IBeastVaultClient>().GetPokemonAsync(id, null,
                plan.PokemonMode == "tag" && plan.PokemonTag is { } tag ? [tag] : [], plan.SpriteSource, 0, 12,
                plan.PokemonMode == "favorites" ? true : null, ct)).Items,
            "mealagenda" => await services.GetRequiredService<MealAgendaClient>().GetSummaryAsync(id, plan.Date, ct),
            "trailquest" => await services.GetRequiredService<TrailQuestClient>().GetSummaryAsync(id, ct),
            "jellyfin" => await services.GetRequiredService<IJellyfinService>().GetHomeAsync(id, ct),
            "apps" => await services.GetRequiredService<IAppCatalogService>().GetDashboardAppsAsync(id, ct),
            "github-actions" => await services.GetRequiredService<IGitHubActionsMonitor>().GetForUserAsync(id, ct),
            "tracking" => await FetchTrackingAsync(id, ct),
            _ => throw new IntegrationGatewayException(HttpStatusCode.ServiceUnavailable, "Unsupported widget."),
        };
    }

    private async Task<object> FetchTrackingAsync(Guid userId, CancellationToken ct)
    {
        if (!await services.GetRequiredService<TrackingProfiles>().EnsureAsync(userId, ct))
            return Array.Empty<Watchboard.Api.Contracts.WidgetItem>();
        return (await services.GetRequiredService<DashboardReader>().WidgetAsync(userId, ct)).Items;
    }

    private async Task<IReadOnlyList<GameModuleItemDto>> FetchGamesAsync(DashboardReadingPlan plan, CancellationToken ct)
    {
        var client = services.GetRequiredService<IGamesDatabaseClient>();
        var list = new Dictionary<int, GameModuleItemDto>();
        foreach (var status in plan.GameStatuses)
        {
            var response = await client.GetGamesAsync(plan.UserId, null, status, 1, 12, ct);
            foreach (var item in response.Items) list.TryAdd(item.Id, item);
            if (list.Count >= 24) break;
        }
        return list.Values.Take(24).ToArray();
    }

    private static (string Mode, int? Tag) ReadPokemonSettings(string? value)
    {
        if (value is null) return ("recent", null);
        using var json = JsonDocument.Parse(value);
        if (json.RootElement.ValueKind != JsonValueKind.Object) return ("recent", null);
        var mode = json.RootElement.TryGetProperty("dashboardMode", out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        var tag = json.RootElement.TryGetProperty("dashboardTagId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var result) && result > 0 ? (int?)result : null;
        return (mode is "tag" or "favorites" ? mode : "recent", tag);
    }

    private static DateTime? Utc(DateTime? date) => date is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;

    private static int IntervalFor(string widgetType) => widgetType switch
    {
        "doit" or "github-actions" or "tracking" => 60,
        "jellyfin" => 120,
        "apps" => 180,
        _ => 300,
    };
}
