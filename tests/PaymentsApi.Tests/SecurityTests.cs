using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.IdentityModel.Tokens;

namespace PaymentsApi.Tests;

public class SecurityTests : IClassFixture<ApiFactory>
{
    private readonly HttpClient _http;

    public SecurityTests(ApiFactory factory) => _http = factory.CreateClient();

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == HttpMethod.Post)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            request.Content = JsonContent.Create(body ?? new { amountMinor = 1000, currency = "USD" });
        }
        return _http.SendAsync(request);
    }

    private static string Client() => $"client-{Guid.NewGuid():N}"[..20];

    // ---- Authentication (401) ----

    [Theory]
    [InlineData("POST", "/payments")]
    [InlineData("GET", "/payments/00000000-0000-0000-0000-000000000001")]
    [InlineData("POST", "/payments/00000000-0000-0000-0000-000000000001/authorize")]
    [InlineData("POST", "/payments/00000000-0000-0000-0000-000000000001/capture")]
    [InlineData("POST", "/payments/00000000-0000-0000-0000-000000000001/refund")]
    public async Task NoToken_Returns401(string method, string path)
    {
        var response = await SendAsync(new HttpMethod(method), path, token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-audience")]
    [InlineData("expired")]
    [InlineData("wrong-signing-key")]
    [InlineData("garbage")]
    public async Task InvalidToken_Returns401(string kind)
    {
        var client = Client();
        var token = kind switch
        {
            "wrong-issuer" => TestTokens.Create(client, issuer: "https://evil.example/"),
            "wrong-audience" => TestTokens.Create(client, audience: "api://another-api"),
            "expired" => TestTokens.Create(client, expires: DateTime.UtcNow.AddHours(-1)),
            "wrong-signing-key" => TestTokens.Create(client, key: new SymmetricSecurityKey(
                System.Text.Encoding.UTF8.GetBytes("another-signing-key-another-signing-key-99"))),
            _ => "not.a.jwt"
        };

        var response = await SendAsync(HttpMethod.Get, "/payments/00000000-0000-0000-0000-000000000001", token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Health_IsAnonymous()
    {
        var response = await SendAsync(HttpMethod.Get, "/health", token: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- Authorization (403) ----

    [Fact]
    public async Task ReadOnlyToken_CannotWrite()
    {
        var token = TestTokens.Create(Client(), [TestTokens.Read]);
        var id = "00000000-0000-0000-0000-000000000001";

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/payments", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"/payments/{id}/authorize", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"/payments/{id}/capture", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"/payments/{id}/refund", token)).StatusCode);
    }

    [Fact]
    public async Task WriteOnlyToken_CannotRead()
    {
        var token = TestTokens.Create(Client(), [TestTokens.Write]);

        var response = await SendAsync(HttpMethod.Get, "/payments/00000000-0000-0000-0000-000000000001", token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TokenWithoutRoles_IsForbiddenEverywhere()
    {
        var token = TestTokens.Create(Client(), roles: []);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/payments", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/payments/00000000-0000-0000-0000-000000000001", token)).StatusCode);
    }

    [Fact]
    public async Task ReadOnlyToken_CanReadOwnPayment()
    {
        var client = Client();
        var created = await TestApi.CreatePaymentAsync(_http, client);

        var response = await SendAsync(HttpMethod.Get, $"/payments/{created.Id}", TestTokens.Create(client, [TestTokens.Read]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ValidToken_WithoutCallerIdentity_IsForbidden()
    {
        var token = TestTokens.Create(clientId: null);

        var response = await SendAsync(HttpMethod.Post, "/payments", token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---- Object-level authorization (IDOR) ----

    [Fact]
    public async Task OtherClient_CannotReadOrChangeMyPayment_AndCannotTellItExists()
    {
        var owner = Client();
        var attacker = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, owner);
        var attackerToken = TestTokens.Create(attacker);

        var missing = await SendAsync(HttpMethod.Get, $"/payments/{Guid.NewGuid()}", attackerToken);
        var foreign = await SendAsync(HttpMethod.Get, $"/payments/{payment.Id}", attackerToken);

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        // A foreign payment is indistinguishable from one that does not exist.
        Assert.Contains("Payment not found", await missing.Content.ReadAsStringAsync());
        Assert.Contains("Payment not found", await foreign.Content.ReadAsStringAsync());
        foreach (var action in new[] { "authorize", "capture", "refund" })
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, $"/payments/{payment.Id}/{action}", attackerToken)).StatusCode);
        Assert.Equal("Created", (await TestApi.GetAsync(_http, owner, payment.Id)).Status);
    }

    // ---- Input handling ----

    [Fact]
    public async Task ExtraFieldsInBody_AreIgnored_NoMassAssignment()
    {
        var client = Client();
        var token = TestTokens.Create(client);

        var response = await SendAsync(HttpMethod.Post, "/payments", token, new
        {
            amountMinor = 1000,
            currency = "USD",
            status = "Captured",
            clientId = "someone-else",
            id = Guid.NewGuid()
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<PaymentsApi.Payments.PaymentResponse>();
        Assert.Equal("Created", created!.Status);
        Assert.Equal("Created", (await TestApi.GetAsync(_http, client, created.Id)).Status); // visible to us, not to "someone-else"
    }

    [Fact]
    public async Task TooLongReference_Returns400()
    {
        var response = await SendAsync(HttpMethod.Post, "/payments", TestTokens.Create(Client()),
            new { amountMinor = 1000, currency = "USD", reference = new string('x', 65) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---- Response hardening ----

    [Theory]
    [InlineData("/health", false)]
    [InlineData("/payments/00000000-0000-0000-0000-000000000001", false)] // a 401 response
    public async Task Responses_CarrySecurityHeaders(string path, bool authenticated)
    {
        var response = await SendAsync(HttpMethod.Get, path, authenticated ? TestTokens.Create(Client()) : null);

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").Single());
        Assert.Contains("default-src 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public async Task NoCorsHeaders_AreSent()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", "https://evil.example");

        var response = await _http.SendAsync(request);

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }
}

public class RateLimitTests : IClassFixture<RateLimitedFactory>
{
    private readonly HttpClient _http;

    public RateLimitTests(RateLimitedFactory factory) => _http = factory.CreateClient();

    private Task<HttpResponseMessage> GetAsync(string clientId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/payments/{Guid.NewGuid()}");
        TestApi.Authorize(request, clientId);
        return _http.SendAsync(request);
    }

    [Fact]
    public async Task ExceedingTheLimit_Returns429_WithRetryAfter_AndOtherClientsAreUnaffected()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync("rl-client-a")).StatusCode);

        var limited = await GetAsync("rl-client-a");
        var other = await GetAsync("rl-client-b");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task Health_IsNotRateLimited()
    {
        for (var i = 0; i < 12; i++)
            Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/health")).StatusCode);
    }
}

public class ErrorLeakTests : IClassFixture<ThrowingBankFactory>
{
    private readonly HttpClient _http;

    public ErrorLeakTests(ThrowingBankFactory factory) => _http = factory.CreateClient();

    [Fact]
    public async Task UnhandledException_Returns500_WithoutInternalDetails()
    {
        var payment = await TestApi.CreatePaymentAsync(_http, "client-boom");

        var response = await TestApi.ActAsync(_http, "client-boom", payment.Id, "authorize");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain(ThrowingBankFactory.SecretMessage, body);
        Assert.DoesNotContain("InvalidOperationException", body);
        Assert.DoesNotContain("   at ", body); // no stack trace
    }
}
