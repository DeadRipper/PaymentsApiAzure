using Microsoft.EntityFrameworkCore;
using PaymentsApi.Data;
using PaymentsApi.Payments;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<PaymentsDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Payments")
        ?? throw new InvalidOperationException("ConnectionStrings:Payments is not configured."),
        sql => sql.EnableRetryOnFailure()));

builder.Services.Configure<IdempotencyOptions>(builder.Configuration.GetSection("Idempotency"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<PaymentService>();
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

app.Run();

public partial class Program;
