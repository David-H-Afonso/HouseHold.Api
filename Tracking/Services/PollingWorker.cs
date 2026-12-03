using Microsoft.Extensions.Options;
using Household.Api.Tracking;
using Watchboard.Api.Models;

namespace Watchboard.Api.Services;

public sealed class PollingWorker(RefreshCoordinator refresh, IServiceScopeFactory scopes, IOptions<WatchboardOptions> options,
    TimeProvider clock, ILogger<PollingWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        refresh.ProcessManualRefreshesAsync(stoppingToken), PollAsync(stoppingToken));

    private async Task PollAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.EnablePolling) return;
        // Runs only inside this process. No scheduled tasks, OS services, or external workers.
        await Task.Delay(TimeSpan.FromSeconds(3), clock, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TrackingProfiles>().SynchronizeAsync(stoppingToken);
                await Task.WhenAll(refresh.RefreshAsync(stoppingToken, automatic: true), PollMangaAsync(stoppingToken), PollKomgaAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Polling failed; the next in-process tick will retry"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PollMangaAsync(CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MangaWatches>().PollAsync(token);
    }

    private async Task PollKomgaAsync(CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KomgaLibrary>().PollAsync(token);
    }
}
