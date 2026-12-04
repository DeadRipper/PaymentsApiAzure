using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaymentsApi.Domain;
using PaymentsApi.Payments;

namespace PaymentsApi.Tests;

/// <summary>Same API, but only 5 requests per minute per caller.</summary>
public class RateLimitedFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("RateLimiting:PermitPerMinute", "5");
    }
}

/// <summary>Same API, but the bank throws an exception that carries a distinctive message.</summary>
public class ThrowingBankFactory : ApiFactory
{
    public const string SecretMessage = "secret-internal-detail-12345";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IBankGateway>();
            services.AddSingleton<IBankGateway, ThrowingBank>();
        });
    }

    private class ThrowingBank : IBankGateway
    {
        public Task<BankResult> AuthorizeAsync(Payment payment, CancellationToken ct) => throw new InvalidOperationException(SecretMessage);
        public Task<BankResult> CaptureAsync(Payment payment, CancellationToken ct) => throw new InvalidOperationException(SecretMessage);
        public Task<BankResult> RefundAsync(Payment payment, CancellationToken ct) => throw new InvalidOperationException(SecretMessage);
    }
}
