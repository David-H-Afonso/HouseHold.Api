namespace Household.Api.Application.Services;

public sealed class ProviderRenewalWorker(IServiceScopeFactory scopes, ILogger<ProviderRenewalWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await using var selection = scopes.CreateAsyncScope();
                var due = await selection.ServiceProvider.GetRequiredService<HouseholdConsumerConnectionService>().GetRenewalsDueAsync(stoppingToken);
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = stoppingToken },
                    async (id, ct) =>
                    {
                        try
                        {
                            await using var job = scopes.CreateAsyncScope();
                            await job.ServiceProvider.GetRequiredService<HouseholdConsumerConnectionService>().RenewAsync(id, ct);
                        }
                        catch (Exception exception) when (!ct.IsCancellationRequested)
                        {
                            logger.LogWarning("A provider grant could not be renewed ({ErrorType})", exception.GetType().Name);
                        }
                    });
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Provider renewal could not be scheduled ({ErrorType})", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
