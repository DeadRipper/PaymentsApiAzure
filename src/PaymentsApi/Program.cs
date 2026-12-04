using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using PaymentsApi.Data;
using PaymentsApi.Payments;
using PaymentsApi.Security;
using PaymentsApi.Webhooks;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(o =>
{
    o.AddServerHeader = false;
    o.Limits.MaxRequestBodySize = 64 * 1024; // payment and webhook bodies are tiny
});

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

// Authentication: Microsoft Entra ID access tokens (JWT). The authority publishes the signing keys.
var authority = builder.Configuration["Auth:Authority"]
    ?? throw new InvalidOperationException("Auth:Authority is not configured.");
var audience = builder.Configuration["Auth:Audience"]
    ?? throw new InvalidOperationException("Auth:Audience is not configured.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.Authority = authority;
        o.Audience = audience;
        o.MapInboundClaims = false; // keep claim names as issued ("roles", "azp")
        o.TokenValidationParameters.RoleClaimType = AuthConstants.RolesClaim;
        o.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
    });

// Authorization: one policy per kind of endpoint, and deny by default for everything else.
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthConstants.ReadPolicy, p => p.RequireRole(AuthConstants.ReadRole))
    .AddPolicy(AuthConstants.WritePolicy, p => p.RequireRole(AuthConstants.WriteRole))
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser().Build());

// Rate limiting: per calling application when authenticated, per IP otherwise.
var permitPerMinute = builder.Configuration.GetValue("RateLimiting:PermitPerMinute", 120);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (context, ct) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString();
        await context.HttpContext.Response.WriteAsJsonAsync(
            new ProblemDetails { Status = StatusCodes.Status429TooManyRequests, Title = "Too many requests" }, ct);
    };
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
    {
        if (http.Request.Path.StartsWithSegments("/health"))
            return RateLimitPartition.GetNoLimiter("health");

        var client = ClientIdentity.GetClientId(http.User);
        var key = client is not null ? $"client:{client}" : $"ip:{http.Connection.RemoteIpAddress}";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
});

// No CORS policy is registered on purpose: this is a server-to-server API, browsers cannot call it cross-origin.

var app = builder.Build();

app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseExceptionHandler(); // ProblemDetails without exception details
app.UseStatusCodePages();

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await DatabaseInitializer.MigrateWithRetryAsync(app.Services, app.Logger);
}

app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
app.MapPayments();
app.MapWebhooks();

app.Run();

public partial class Program;
