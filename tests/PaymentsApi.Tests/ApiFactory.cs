using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.TestHost;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PaymentsApi.Data;

namespace PaymentsApi.Tests;

/// <summary>Controllable clock so TTL behaviour can be tested without waiting.</summary>
public class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// Hosts the real API on a SQLite file database. A file (not :memory:) is used so concurrent requests,
/// each with its own connection, see the same data and the unique index behaves like it does on SQL Server.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    public const string WebhookSecret = "test-webhook-secret-0123456789";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"payments-{Guid.NewGuid():N}.db");

    public TestClock Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Payments", "Server=unused");
        builder.UseSetting("Idempotency:Ttl", "1.00:00:00");
        builder.UseSetting("Webhooks:Secret", WebhookSecret);
        builder.UseSetting("Auth:Authority", "https://test-issuer.local");
        builder.UseSetting("Auth:Audience", TestTokens.Audience);
        builder.UseSetting("RateLimiting:PermitPerMinute", "100000");
        // Background loops are off in tests; tests call the dispatcher and the processor directly, so nothing depends on timing.
        builder.UseSetting("Outbox:PublisherEnabled", "false");
        builder.UseSetting("Consumer:Enabled", "false");

        builder.ConfigureTestServices(services =>
        {
            // Remove every registration generic over our DbContext (options and options configuration),
            // otherwise the SQL Server provider stays configured next to SQLite.
            var toRemove = services
                .Where(d => d.ServiceType.IsGenericType && d.ServiceType.GetGenericArguments().Contains(typeof(PaymentsDbContext)))
                .ToList();
            foreach (var d in toRemove) services.Remove(d);

            services.AddDbContext<PaymentsDbContext>(o => o.UseSqlite($"Data Source={_dbPath};Default Timeout=30"));

            services.AddSingleton<TimeProvider>(Clock);

            // Trust the test signing key instead of downloading Entra ID metadata.
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                    new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer });
                o.TokenValidationParameters.ValidIssuer = TestTokens.Issuer;
                o.TokenValidationParameters.IssuerSigningKey = TestTokens.Key;
            });
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        return host;
    }

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider);
    }

    public async Task<T> WithDbAsync<T>(Func<PaymentsDbContext, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<PaymentsDbContext>());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }
}
