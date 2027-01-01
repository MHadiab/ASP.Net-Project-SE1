using Ledger_and_Inventory_Service.Data;
using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.BackgroundServices;

public sealed class IdempotencyRetentionWorker(IServiceScopeFactory scopes, ILogger<IdempotencyRetentionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                int count;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    count = await PruneBatchAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), stoppingToken);
                } while (count == 500 && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error) { logger.LogError(error, "Idempotency response retention failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public static Task<int> PruneBatchAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH expired AS (
                SELECT operation, key FROM idempotency_keys AS receipt
                WHERE retain_until <= {DateTimeOffset.UtcNow} AND response_json IS NOT NULL
                  AND NOT (operation = 'reverse-journal' AND EXISTS (
                      SELECT 1 FROM reversal_approval_operations AS approval
                      WHERE approval.idempotency_key = receipt.key AND approval.completed_at IS NULL))
                ORDER BY retain_until, operation, key
                LIMIT 500 FOR UPDATE SKIP LOCKED
            )
            UPDATE idempotency_keys AS receipt SET response_json = NULL
            FROM expired WHERE receipt.operation = expired.operation AND receipt.key = expired.key
            """, ct);
}
