using Microsoft.EntityFrameworkCore;

namespace PaymentsApi.Data;

public static class DatabaseInitializer
{
    /// <summary>Applies migrations, waiting for the database to accept connections (SQL Server in a container starts slowly).</summary>
    public static async Task MigrateWithRetryAsync(IServiceProvider services, ILogger logger, int attempts = 30)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
                await db.Database.MigrateAsync();
                return;
            }
            catch (Exception ex) when (attempt < attempts)
            {
                logger.LogWarning("Database not ready (attempt {Attempt}/{Max}): {Type}", attempt, attempts, ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }
}
