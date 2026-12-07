using Microsoft.Extensions.Options;

namespace Ledger_and_Inventory_Service.Events;

public class OutboxRelay(IServiceScopeFactory scopes, IOptions<OutboxOptions> options,
    ILogger<OutboxRelay> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Outbox relay disabled; events remain stored in PostgreSQL");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                for (var count = 0; count < 100; count++)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    if (!await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>()
                            .DispatchNextAsync(stoppingToken)) break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogWarning("Outbox delivery failed ({ErrorType}); retrying after polling interval",
                    error.GetType().Name);
            }

            try { await Task.Delay(options.Value.PollIntervalMs, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
