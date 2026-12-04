using System.Net;
using System.Net.Http.Json;

namespace PaymentsApi.Tests;

public class WebhookTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _http;

    public WebhookTests(ApiFactory factory)
    {
        _factory = factory;
        _http = factory.CreateClient();
    }

    private static string Client() => $"client-{Guid.NewGuid():N}"[..20];
    private static string EventId() => $"evt_{Guid.NewGuid():N}";

    private static async Task<string?> StatusOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>())?["status"];

    private async Task<(string client, Guid id)> CapturedPaymentAsync()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);
        await TestApi.ActAsync(_http, client, payment.Id, "authorize");
        await TestApi.ActAsync(_http, client, payment.Id, "capture");
        return (client, payment.Id);
    }

    [Fact]
    public async Task ValidSignature_AppliesRefundEvent()
    {
        var (client, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.refunded", id);

        var response = await TestApi.PostWebhookAsync(_http, body, TestApi.Sign(_factory.Clock, body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("applied", await StatusOf(response));
        Assert.Equal("Refunded", (await TestApi.GetAsync(_http, client, id)).Status);
    }

    [Fact]
    public async Task MissingSignature_Returns401_AndChangesNothing()
    {
        var (client, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.refunded", id);

        var response = await TestApi.PostWebhookAsync(_http, body, null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Captured", (await TestApi.GetAsync(_http, client, id)).Status);
    }

    [Fact]
    public async Task WrongSecret_Returns401()
    {
        var (client, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.refunded", id);
        var header = PaymentsApi.Webhooks.WebhookSigner.BuildHeader("another-secret-another-secret", _factory.Clock.GetUtcNow().ToUnixTimeSeconds(), body);

        var response = await TestApi.PostWebhookAsync(_http, body, header);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Captured", (await TestApi.GetAsync(_http, client, id)).Status);
    }

    [Fact]
    public async Task TamperedBody_Returns401()
    {
        var (client, id) = await CapturedPaymentAsync();
        var signedBody = TestApi.EventBody(EventId(), "payment.failed", id);
        var header = TestApi.Sign(_factory.Clock, signedBody);
        var tamperedBody = signedBody.Replace("payment.failed", "payment.refunded");

        var response = await TestApi.PostWebhookAsync(_http, tamperedBody, header);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Captured", (await TestApi.GetAsync(_http, client, id)).Status);
    }

    [Fact]
    public async Task OldTimestamp_EvenWithValidSignature_Returns401()
    {
        var (client, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.refunded", id);
        var tenMinutesAgo = _factory.Clock.GetUtcNow().AddMinutes(-10).ToUnixTimeSeconds();

        var response = await TestApi.PostWebhookAsync(_http, body, TestApi.Sign(_factory.Clock, body, tenMinutesAgo));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Captured", (await TestApi.GetAsync(_http, client, id)).Status);
    }

    [Fact]
    public async Task MalformedSignatureHeader_Returns401()
    {
        var (_, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.refunded", id);

        var response = await TestApi.PostWebhookAsync(_http, body, "garbage");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RedeliveredEvent_IsAcknowledgedButNotProcessedTwice()
    {
        var (client, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.refunded", id);
        var header = TestApi.Sign(_factory.Clock, body);

        var first = await TestApi.PostWebhookAsync(_http, body, header);
        var second = await TestApi.PostWebhookAsync(_http, body, header);

        Assert.Equal("applied", await StatusOf(first));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("duplicate", await StatusOf(second));
        Assert.Equal("Refunded", (await TestApi.GetAsync(_http, client, id)).Status);
    }

    [Fact]
    public async Task ConcurrentRedelivery_AppliesExactlyOnce()
    {
        var (_, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.refunded", id);
        var header = TestApi.Sign(_factory.Clock, body);

        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 10).Select(async _ =>
        {
            await start.Task;
            return await TestApi.PostWebhookAsync(_http, body, header);
        }).ToList();
        start.SetResult();
        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var statuses = await Task.WhenAll(responses.Select(StatusOf));
        Assert.Equal(1, statuses.Count(s => s == "applied"));
        Assert.All(statuses.Where(s => s != "applied"), s => Assert.Equal("duplicate", s));
    }

    [Fact]
    public async Task EventThatCannotApply_IsIgnored_AndStatusIsKept()
    {
        var (client, id) = await CapturedPaymentAsync();
        var body = TestApi.EventBody(EventId(), "payment.failed", id); // Captured -> Failed is not allowed

        var response = await TestApi.PostWebhookAsync(_http, body, TestApi.Sign(_factory.Clock, body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ignored", await StatusOf(response));
        Assert.Equal("Captured", (await TestApi.GetAsync(_http, client, id)).Status);
    }

    [Fact]
    public async Task UnknownPayment_IsAcknowledgedAsIgnored()
    {
        var body = TestApi.EventBody(EventId(), "payment.refunded", Guid.NewGuid());

        var response = await TestApi.PostWebhookAsync(_http, body, TestApi.Sign(_factory.Clock, body));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ignored", await StatusOf(response));
    }

    [Fact]
    public async Task InvalidJson_WithValidSignature_Returns400()
    {
        const string body = "{not json";

        var response = await TestApi.PostWebhookAsync(_http, body, TestApi.Sign(_factory.Clock, body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
