using Microsoft.EntityFrameworkCore;
using PaymentsApi.Data;
using PaymentsApi.Payments;
using PaymentsApi.Webhooks;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<PaymentsDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Payments")
        ?? throw new InvalidOperationException("ConnectionStrings:Payments is not configured."),
        sql => sql.EnableRetryOnFailure()));

builder.Services.Configure<IdempotencyOptions>(builder.Configuration.GetSection("Idempotency"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<PaymentService>();
builder.Services.AddScoped<PaymentLifecycleService>();
builder.Services.AddSingleton<IBankGateway, FakeBankGateway>();
builder.Services.AddScoped<WebhookService>();
builder.Services.AddOptions<WebhookOptions>()
    .Bind(builder.Configuration.GetSection("Webhooks"))
    .Validate(o => o.Secret.Length >= 16, "Webhooks:Secret must be set and at least 16 characters long.")
    .ValidateOnStart();
builder.Services.AddProblemDetails();

var app = builder.Build();

app.UseExceptionHandler(); // ProblemDetails without exception details
app.UseStatusCodePages();

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await DatabaseInitializer.MigrateWithRetryAsync(app.Services, app.Logger);
}

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapPayments();
app.MapWebhooks();

app.Run();

public partial class Program;
