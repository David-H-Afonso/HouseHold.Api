namespace Household.Api.Application.Services;

public sealed class DashboardReadingsWorker(IServiceScopeFactory scopes, ILogger<DashboardReadingsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                await using var selection = scopes.CreateAsyncScope();
                var due = await selection.ServiceProvider.GetRequiredService<DashboardReadingsService>().GetDueAsync(stoppingToken);
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken },
                    async (plan, token) =>
                    {
                        try
                        {
                            await using var job = scopes.CreateAsyncScope();
                            await job.ServiceProvider.GetRequiredService<DashboardReadingsService>().RefreshOneAsync(plan, token);
                        }
                        catch (Exception exception) when (!token.IsCancellationRequested)
                        {
                            logger.LogWarning("Dashboard job {WidgetType} failed ({ErrorType})", plan.WidgetType, exception.GetType().Name);
                        }
                    });
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not schedule dashboard readings ({ErrorType})", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
