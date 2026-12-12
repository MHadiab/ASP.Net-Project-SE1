using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Ledger_and_Inventory_Service.BackgroundServices;

public class HoldExpiryWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<HoldExpiryOptions> options,
    ILogger<HoldExpiryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(o.IntervalSeconds));

        try
        {
            do
            {
                try
                {
                    int n;
                    do
                    {
                        using var scope = scopeFactory.CreateScope();
                        var svc = scope.ServiceProvider.GetRequiredService<IHoldExpiryService>();
                        n = await svc.ExpireBatchAsync(o.BatchSize, stoppingToken);
                    }
                    while (n == o.BatchSize && !stoppingToken.IsCancellationRequested);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Hold expiry cycle failed");   // Worker نباید بمیره
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* خاموش‌شدن عادی */ }
    }
}