using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using PaymentsApi.Payments;

namespace PaymentsApi.Tests;

public class IdempotencyTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public IdempotencyTests(ApiFactory factory) => _factory = factory;

    private static HttpRequestMessage Post(string? key, object body, string client = "client-a")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Client-Id", client);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private static object Body(long amount = 1000, string currency = "USD", string? reference = "order-1") =>
        new { amountMinor = amount, currency, reference };

    private static string NewKey() => Guid.NewGuid().ToString();

    private Task<int> CountPaymentsAsync(string client) =>
        _factory.WithDbAsync(db => db.Payments.CountAsync(p => p.ClientId == client));

    [Fact]
    public async Task Create_ReturnsCreated_WithLocationAndNotReplayed()
    {
        var client = _factory.CreateClient();

        var response = await client.SendAsync(Post(NewKey(), Body()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("false", response.Headers.GetValues("Idempotent-Replayed").Single());
        var payment = await response.Content.ReadFromJsonAsync<PaymentResponse>();
        Assert.NotNull(payment);
        Assert.Equal("Created", payment.Status);
        Assert.Equal($"/payments/{payment.Id}", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Create_WithoutIdempotencyKey_Returns400()
    {
        var response = await _factory.CreateClient().SendAsync(Post(null, Body()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(0, "USD")]
    [InlineData(-5, "USD")]
    [InlineData(100, "US")]
    [InlineData(100, "US1")]
    public async Task Create_WithInvalidBody_Returns400(long amount, string currency)
    {
        var response = await _factory.CreateClient().SendAsync(Post(NewKey(), Body(amount, currency)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SameKeySameBody_ReplaysStoredResponse_AndCreatesOnePayment()
    {
        var client = _factory.CreateClient();
        var key = NewKey();
        const string owner = "client-replay";

        var first = await client.SendAsync(Post(key, Body(), owner));
        var second = await client.SendAsync(Post(key, Body(), owner));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(1, await CountPaymentsAsync(owner));
    }

    [Fact]
    public async Task SameKey_CurrencyCaseDifference_IsTheSameRequest()
    {
        var client = _factory.CreateClient();
        var key = NewKey();

        await client.SendAsync(Post(key, Body(currency: "USD")));
        var second = await client.SendAsync(Post(key, Body(currency: "usd")));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
    }

    [Fact]
    public async Task SameKeyDifferentBody_Returns422_AndDoesNotCreateSecondPayment()
    {
        var client = _factory.CreateClient();
        var key = NewKey();
        const string owner = "client-422";

        await client.SendAsync(Post(key, Body(1000), owner));
        var second = await client.SendAsync(Post(key, Body(2000), owner));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal(1, await CountPaymentsAsync(owner));
    }

    [Fact]
    public async Task SameKey_DifferentClients_AreIndependent()
    {
        var client = _factory.CreateClient();
        var key = NewKey();

        var a = await client.SendAsync(Post(key, Body(), "client-x"));
        var b = await client.SendAsync(Post(key, Body(), "client-y"));

        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);
        Assert.Equal("false", b.Headers.GetValues("Idempotent-Replayed").Single());
    }

    [Fact]
    public async Task ExpiredKey_CanBeReused_AndCreatesNewPayment()
    {
        var client = _factory.CreateClient();
        var key = NewKey();
        const string owner = "client-ttl";

        var first = await client.SendAsync(Post(key, Body(), owner));
        _factory.Clock.Advance(TimeSpan.FromHours(25));
        var second = await client.SendAsync(Post(key, Body(), owner));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("false", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.NotEqual(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(2, await CountPaymentsAsync(owner));
    }

    [Fact]
    public async Task ConcurrentDuplicates_CreateExactlyOnePayment()
    {
        var client = _factory.CreateClient();
        var key = NewKey();
        const string owner = "client-race";

        // All requests are released at the same moment to maximise the chance of a real race.
        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            await start.Task;
            return await client.SendAsync(Post(key, Body(), owner));
        }).ToList();
        start.SetResult();
        var responses = await Task.WhenAll(tasks);

        // Every response is a success, a replay or a conflict. Never a 5xx and never a second payment.
        Assert.All(responses, r => Assert.True(
            r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict,
            $"Unexpected status {(int)r.StatusCode}"));
        var created = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.Headers.GetValues("Idempotent-Replayed").Single() == "false");
        Assert.Equal(1, created);
        Assert.Equal(1, await CountPaymentsAsync(owner));
    }

    [Fact]
    public async Task GetPayment_OfAnotherClient_Returns404()
    {
        var client = _factory.CreateClient();
        var create = await client.SendAsync(Post(NewKey(), Body(), "client-owner"));
        var payment = await create.Content.ReadFromJsonAsync<PaymentResponse>();

        var own = new HttpRequestMessage(HttpMethod.Get, $"/payments/{payment!.Id}");
        own.Headers.Add("X-Client-Id", "client-owner");
        var other = new HttpRequestMessage(HttpMethod.Get, $"/payments/{payment.Id}");
        other.Headers.Add("X-Client-Id", "client-other");

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(own)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(other)).StatusCode);
    }
}
