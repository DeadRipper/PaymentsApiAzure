using System.Net;
using PaymentsApi.Domain;

namespace PaymentsApi.Tests;

public class PaymentLifecycleTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _http;

    public PaymentLifecycleTests(ApiFactory factory)
    {
        _factory = factory;
        _http = factory.CreateClient();
    }

    private static string Client() => $"client-{Guid.NewGuid():N}"[..20];

    [Fact]
    public async Task FullHappyPath_Created_Authorized_Captured_Refunded()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);

        foreach (var (action, expected) in new[] { ("authorize", "Authorized"), ("capture", "Captured"), ("refund", "Refunded") })
        {
            var response = await TestApi.ActAsync(_http, client, payment.Id, action);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, (await TestApi.GetAsync(_http, client, payment.Id)).Status);
        }
    }

    [Theory]
    [InlineData("capture")]   // Created -> Captured is not allowed
    [InlineData("refund")]    // Created -> Refunded is not allowed
    public async Task IllegalTransition_FromCreated_Returns409_AndKeepsStatus(string action)
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);

        var response = await TestApi.ActAsync(_http, client, payment.Id, action);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Created", (await TestApi.GetAsync(_http, client, payment.Id)).Status);
    }

    [Fact]
    public async Task Authorize_Twice_SecondReturns409()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);

        await TestApi.ActAsync(_http, client, payment.Id, "authorize");
        var second = await TestApi.ActAsync(_http, client, payment.Id, "authorize");

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task RefundedPayment_IsFinal()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);
        foreach (var action in new[] { "authorize", "capture", "refund" })
            await TestApi.ActAsync(_http, client, payment.Id, action);

        foreach (var action in new[] { "authorize", "capture", "refund" })
            Assert.Equal(HttpStatusCode.Conflict, (await TestApi.ActAsync(_http, client, payment.Id, action)).StatusCode);
    }

    [Fact]
    public async Task DeclinedAuthorization_MovesPaymentToFailed()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client, amountMinor: 1051); // sandbox: ...51 declines authorize

        var response = await TestApi.ActAsync(_http, client, payment.Id, "authorize");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Failed", (await TestApi.GetAsync(_http, client, payment.Id)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await TestApi.ActAsync(_http, client, payment.Id, "capture")).StatusCode);
    }

    [Fact]
    public async Task DeclinedCapture_MovesPaymentToFailed()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client, amountMinor: 1053); // sandbox: ...53 declines capture

        await TestApi.ActAsync(_http, client, payment.Id, "authorize");
        await TestApi.ActAsync(_http, client, payment.Id, "capture");

        Assert.Equal("Failed", (await TestApi.GetAsync(_http, client, payment.Id)).Status);
    }

    [Fact]
    public async Task DeclinedRefund_Returns422_AndKeepsPaymentCaptured()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client, amountMinor: 1055); // sandbox: ...55 declines refund
        await TestApi.ActAsync(_http, client, payment.Id, "authorize");
        await TestApi.ActAsync(_http, client, payment.Id, "capture");

        var response = await TestApi.ActAsync(_http, client, payment.Id, "refund");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("Captured", (await TestApi.GetAsync(_http, client, payment.Id)).Status);
    }

    [Fact]
    public async Task Action_OnAnotherClientsPayment_Returns404()
    {
        var owner = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, owner);

        var response = await TestApi.ActAsync(_http, Client(), payment.Id, "authorize");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Created", (await TestApi.GetAsync(_http, owner, payment.Id)).Status);
    }

    [Fact]
    public async Task ConcurrentCaptures_ExactlyOneSucceeds()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);
        await TestApi.ActAsync(_http, client, payment.Id, "authorize");

        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 10).Select(async _ =>
        {
            await start.Task;
            return await TestApi.ActAsync(_http, client, payment.Id, "capture");
        }).ToList();
        start.SetResult();
        var responses = await Task.WhenAll(tasks);

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK),
            r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal("Captured", (await TestApi.GetAsync(_http, client, payment.Id)).Status);
    }

    [Theory]
    [InlineData(PaymentStatus.Created, PaymentStatus.Authorized, true)]
    [InlineData(PaymentStatus.Created, PaymentStatus.Failed, true)]
    [InlineData(PaymentStatus.Authorized, PaymentStatus.Captured, true)]
    [InlineData(PaymentStatus.Authorized, PaymentStatus.Failed, true)]
    [InlineData(PaymentStatus.Captured, PaymentStatus.Refunded, true)]
    [InlineData(PaymentStatus.Created, PaymentStatus.Captured, false)]
    [InlineData(PaymentStatus.Created, PaymentStatus.Refunded, false)]
    [InlineData(PaymentStatus.Authorized, PaymentStatus.Refunded, false)]
    [InlineData(PaymentStatus.Captured, PaymentStatus.Failed, false)]
    [InlineData(PaymentStatus.Captured, PaymentStatus.Authorized, false)]
    [InlineData(PaymentStatus.Failed, PaymentStatus.Authorized, false)]
    [InlineData(PaymentStatus.Refunded, PaymentStatus.Captured, false)]
    public void StateMachine_AllowsOnlyDefinedTransitions(PaymentStatus from, PaymentStatus to, bool allowed)
    {
        Assert.Equal(allowed, PaymentStateMachine.CanTransition(from, to));
    }
}
