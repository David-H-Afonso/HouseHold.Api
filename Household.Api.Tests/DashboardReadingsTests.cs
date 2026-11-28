using System.Net;
using Household.Api.Application.Exceptions;
using Household.Api.Application.Interfaces;
using Household.Api.Application.Services;
using Household.Api.Configuration;
using Household.Api.DTOs;
using Household.Api.Models.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Household.Api.Tests;

public sealed class DashboardReadingsTests
{
    [Fact]
    public async Task ServerReadsOnlyVisibleWidgetsAndKeepsLastSuccessAcrossAnOutage()
    {
        await using var fixture = await UserSettingsServiceTests.TestDb.CreateAsync();
        var db = fixture.Db;
        var owner = await fixture.AddUserAsync("dashboard@example.test");
        var other = await fixture.AddUserAsync("other-dashboard@example.test");
        var settings = new UserSettingsService(db);
        var layout = await settings.GetLayoutAsync(owner.Id, CancellationToken.None);
        var onlyToday = layout.Widgets.Select(widget => widget with { Visible = widget.Type == "doit" }).ToArray();
        await settings.UpdateLayoutAsync(owner.Id, new(1, onlyToday), CancellationToken.None);
        var grant = new HouseholdConsumerConnection
        {
            UserId = owner.Id, Provider = "doit", AccountId = "owner", SourceConnectionId = "connection", GrantedScopes = "tasks.read calendar.read",
        };
        db.HouseholdConsumerConnections.Add(grant);
        await db.SaveChangesAsync();

        var doit = new FakeDoIt();
        await using var deps = new ServiceCollection().AddSingleton<IDoItClient>(doit).BuildServiceProvider();
        var registry = new HouseholdProviderRegistry(Options.Create(new HouseholdConnectionSettings
        {
            PublicUrl = "https://home.example.test", ApiPublicUrl = "https://api.example.test",
            DoItBaseUrl = "https://doit-api.example.test", DoItOpenUrl = "https://doit.example.test",
        }));
        DashboardReadingsService FreshService() => new(db, settings, registry, deps, NullLogger<DashboardReadingsService>.Instance);
        var service = FreshService();
        var pending = await service.ReadAsync(owner.Id, CancellationToken.None);
        Assert.Equal("pending", Assert.Single(pending).Value.State);
        Assert.Equal(0, doit.Requests);

        // The worker can fill the database before any browser asks for the widget.
        var plans = await service.GetDueAsync(CancellationToken.None);
        var plan = Assert.Single(plans, candidate => candidate.UserId == owner.Id);
        await service.RefreshOneAsync(plan, CancellationToken.None);
        var ready = (await FreshService().ReadAsync(owner.Id, CancellationToken.None))["doit"];
        Assert.Equal("ready", ready.State);
        Assert.Equal(1, ready.Data!.Value.GetProperty("progress").GetProperty("done").GetInt32());
        Assert.Equal(1, doit.Requests);
        Assert.Null((await FreshService().ReadAsync(other.Id, CancellationToken.None))["doit"].Data);

        doit.Offline = true;
        await service.RequestRefreshAsync(owner.Id, CancellationToken.None, "doit");
        await FreshService().RefreshOneAsync(plan, CancellationToken.None);
        var stale = (await FreshService().ReadAsync(owner.Id, CancellationToken.None))["doit"];
        Assert.Equal("stale", stale.State);
        Assert.Equal("provider_unavailable", stale.ErrorCode);
        Assert.Equal(ready.LastSuccessAt, stale.LastSuccessAt);
        Assert.Equal(1, stale.Data!.Value.GetProperty("progress").GetProperty("done").GetInt32());
        Assert.DoesNotContain(await service.GetDueAsync(CancellationToken.None), candidate => candidate.UserId == owner.Id);

        doit.Offline = false;
        await service.RequestRefreshAsync(owner.Id, CancellationToken.None, "doit");
        await FreshService().RefreshOneAsync(plan, CancellationToken.None);
        Assert.Equal("ready", (await FreshService().ReadAsync(owner.Id, CancellationToken.None))["doit"].State);

        await db.HouseholdConsumerConnections.Where(connection => connection.Id == grant.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(connection => connection.Status, HouseholdConnectionStatus.Disconnected));
        var revoked = (await FreshService().ReadAsync(owner.Id, CancellationToken.None))["doit"];
        Assert.Null(revoked.Data);
        Assert.Equal("provider_reconnect_required", revoked.ErrorCode);
    }

    private sealed class FakeDoIt : IDoItClient
    {
        public int Requests { get; private set; }
        public bool Offline { get; set; }

        public Task<DoItNowDto> GetNowAsync(Guid userId, string date, string timeZoneId, CancellationToken ct)
        {
            Requests++;
            if (Offline) throw new IntegrationGatewayException(HttpStatusCode.ServiceUnavailable, "Down for testing", "provider_unavailable");
            return Task.FromResult(new DoItNowDto(date, "all", new(2, 1, 0, 0, 1), []));
        }

        public Task<IReadOnlyList<DoItCalendarEventDto>> GetCalendarEventsAsync(Guid userId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) => throw new NotSupportedException();
        public Task<DoItOccurrenceActionDto> CompleteOccurrenceAsync(Guid userId, Guid occurrenceId, string? date, string timeZoneId, CancellationToken ct) => throw new NotSupportedException();
        public Task<DoItOccurrenceActionDto> UndoOccurrenceAsync(Guid userId, Guid occurrenceId, string? date, string timeZoneId, CancellationToken ct) => throw new NotSupportedException();
    }
}
