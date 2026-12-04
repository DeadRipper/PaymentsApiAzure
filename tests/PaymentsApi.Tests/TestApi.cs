using System.Net.Http.Json;
using PaymentsApi.Payments;
using PaymentsApi.Webhooks;

namespace PaymentsApi.Tests;

/// <summary>Small helpers shared by the lifecycle and webhook tests.</summary>
public static class TestApi
{
    /// <summary>Adds a bearer token for the given calling application. Both roles unless specified.</summary>
    public static void Authorize(HttpRequestMessage request, string clientId, params string[] roles) =>
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", TestTokens.Create(clientId, roles.Length == 0 ? null : roles));

    public static async Task<PaymentResponse> CreatePaymentAsync(HttpClient http, string clientId, long amountMinor = 1000)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(new { amountMinor, currency = "USD", reference = "test" })
        };
        Authorize(request, clientId);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PaymentResponse>())!;
    }

    public static Task<HttpResponseMessage> ActAsync(HttpClient http, string clientId, Guid paymentId, string action)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/payments/{paymentId}/{action}");
        Authorize(request, clientId);
        return http.SendAsync(request);
    }

    public static async Task<PaymentResponse> GetAsync(HttpClient http, string clientId, Guid paymentId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/payments/{paymentId}");
        Authorize(request, clientId);
        var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PaymentResponse>())!;
    }

    public static Task<HttpResponseMessage> PostWebhookAsync(HttpClient http, string body, string? signatureHeader)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/bank")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        if (signatureHeader is not null) request.Headers.Add(WebhookSigner.HeaderName, signatureHeader);
        return http.SendAsync(request);
    }

    public static string EventBody(string eventId, string type, Guid paymentId) =>
        $$"""{"eventId":"{{eventId}}","type":"{{type}}","paymentId":"{{paymentId}}"}""";

    public static string Sign(TestClock clock, string body, long? timestamp = null) =>
        WebhookSigner.BuildHeader(ApiFactory.WebhookSecret, timestamp ?? clock.GetUtcNow().ToUnixTimeSeconds(), body);
}
