using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.Data;

public static class DatabaseMigrator
{
    private const int MaxAttempts = 10;
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);

    public static async Task MigrateAsync(IServiceProvider services, ILogger logger)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
                logger.LogInformation("Database migrations are up to date.");
                return;
            }
            catch (Exception ex) when (attempt < MaxAttempts && ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Database migration attempt {Attempt}/{Max} failed; retrying.", attempt, MaxAttempts);
                await Task.Delay(Delay);
            }
        }
    }
}