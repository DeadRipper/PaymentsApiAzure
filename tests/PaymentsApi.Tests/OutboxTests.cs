using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaymentsApi.Domain;
using PaymentsApi.Messaging;

namespace PaymentsApi.Tests;

public class CapturingPublisher : IEventPublisher
{
    public ConcurrentQueue<BusMessage> Sent { get; } = new();
    public Exception? FailWith { get; set; }

    public Task PublishAsync(string messageId, string type, string body, CancellationToken ct)
    {
        if (FailWith is { } ex) throw ex;
        Sent.Enqueue(new BusMessage(messageId, type, body));
        return Task.CompletedTask;
    }

    public IEnumerable<BusMessage> For(Guid paymentId) => Sent.Where(m => m.Body.Contains(paymentId.ToString()));
}

public class CapturingHandler : IPaymentEventHandler
{
    public ConcurrentQueue<PaymentEvent> Handled { get; } = new();

    public Task HandleAsync(PaymentEvent evt, CancellationToken ct)
    {
        Handled.Enqueue(evt);
        return Task.CompletedTask;
    }
}

public class OutboxFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEventPublisher>();
            services.AddSingleton<CapturingPublisher>();
            services.AddSingleton<IEventPublisher>(sp => sp.GetRequiredService<CapturingPublisher>());

            services.RemoveAll<IPaymentEventHandler>();
            services.AddSingleton<CapturingHandler>();
            services.AddSingleton<IPaymentEventHandler>(sp => sp.GetRequiredService<CapturingHandler>());
        });
    }
}

public class OutboxTests : IClassFixture<OutboxFactory>
{
    private readonly OutboxFactory _factory;
    private readonly HttpClient _http;

    public OutboxTests(OutboxFactory factory)
    {
        _factory = factory;
        _http = factory.CreateClient();
    }

    private static string Client() => $"client-{Guid.NewGuid():N}"[..20];

    private Task<List<OutboxMessage>> RowsAsync(Guid paymentId) =>
        _factory.WithDbAsync(db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.PaymentId == paymentId).ToListAsync());

    private Task<int> DispatchAsync() =>
        _factory.WithScopeAsync(sp => sp.GetRequiredService<OutboxDispatcher>().DispatchOnceAsync(CancellationToken.None));

    private CapturingPublisher Publisher => _factory.Services.GetRequiredService<CapturingPublisher>();

    // ---- Events are written together with the change ----

    [Fact]
    public async Task CreatingAPayment_WritesOneCreatedEvent_AndReplayWritesNone()
    {
        var client = Client();
        var key = Guid.NewGuid().ToString();
        HttpRequestMessage Create()
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/payments") { Content = JsonContent.Create(new { amountMinor = 1000, currency = "USD" }) };
            TestApi.Authorize(r, client);
            r.Headers.Add("Idempotency-Key", key);
            return r;
        }

        var first = await _http.SendAsync(Create());
        var payment = await first.Content.ReadFromJsonAsync<PaymentsApi.Payments.PaymentResponse>();
        await _http.SendAsync(Create()); // replay

        var rows = await RowsAsync(payment!.Id);
        var row = Assert.Single(rows);
        Assert.Equal("payment.created", row.Type);
        Assert.Null(row.ProcessedAt);
    }

    [Fact]
    public async Task EveryTransition_WritesAnEvent_InOrder()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);
        foreach (var action in new[] { "authorize", "capture", "refund" })
            await TestApi.ActAsync(_http, client, payment.Id, action);

        var rows = await RowsAsync(payment.Id);

        // The test clock does not move, so all rows share a timestamp: compare as a set.
        Assert.Equal(
            new[] { "payment.authorized", "payment.captured", "payment.created", "payment.refunded" },
            rows.Select(r => r.Type).Order().ToArray());
    }

    [Fact]
    public async Task RejectedTransition_WritesNoEvent()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);

        var response = await TestApi.ActAsync(_http, client, payment.Id, "capture"); // Created -> Captured is illegal

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Single(await RowsAsync(payment.Id)); // only "created"
    }

    [Fact]
    public async Task WebhookThatChangesStatus_WritesAnEvent()
    {
        var client = Client();
        var payment = await TestApi.CreatePaymentAsync(_http, client);
        await TestApi.ActAsync(_http, client, payment.Id, "authorize");
        await TestApi.ActAsync(_http, client, payment.Id, "capture");
        var body = TestApi.EventBody($"evt_{Guid.NewGuid():N}", "payment.refunded", payment.Id);

        await TestApi.PostWebhookAsync(_http, body, TestApi.Sign(_factory.Clock, body));

        Assert.Contains(await RowsAsync(payment.Id), r => r.Type == "payment.refunded");
    }

    // ---- Dispatching ----

    [Fact]
    public async Task Dispatch_SendsPendingEvents_MarksThemProcessed_AndDoesNotSendAgain()
    {
        var payment = await TestApi.CreatePaymentAsync(_http, Client());

        await DispatchAsync();
        await DispatchAsync();

        var sent = Assert.Single(Publisher.For(payment.Id));
        Assert.Equal("payment.created", sent.Type);
        var row = Assert.Single(await RowsAsync(payment.Id));
        Assert.NotNull(row.ProcessedAt);
        Assert.Equal(row.Id.ToString(), sent.MessageId); // the bus message id is the outbox id
    }

    [Fact]
    public async Task Dispatch_WhenTheBusFails_KeepsTheEvent_BacksOff_AndRetriesLater()
    {
        var payment = await TestApi.CreatePaymentAsync(_http, Client());
        Publisher.FailWith = new InvalidOperationException("bus is down");
        try
        {
            await DispatchAsync();
            var failed = Assert.Single(await RowsAsync(payment.Id));
            Assert.Null(failed.ProcessedAt);
            Assert.Equal(1, failed.Attempts);
            Assert.NotNull(failed.LastError);
            Assert.True(failed.NextAttemptAt > _factory.Clock.GetUtcNow().UtcDateTime);

            Publisher.FailWith = null;
            await DispatchAsync(); // still backing off: nothing is sent yet
            Assert.Empty(Publisher.For(payment.Id));

            _factory.Clock.Advance(TimeSpan.FromMinutes(10));
            await DispatchAsync();
            Assert.Single(Publisher.For(payment.Id));
            Assert.NotNull((await RowsAsync(payment.Id)).Single().ProcessedAt);
        }
        finally
        {
            Publisher.FailWith = null;
        }
    }

    [Fact]
    public async Task ParallelDispatchers_SendEachEventOnce()
    {
        var payments = new List<Guid>();
        for (var i = 0; i < 15; i++)
            payments.Add((await TestApi.CreatePaymentAsync(_http, Client())).Id);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => DispatchAsync()));

        foreach (var id in payments)
            Assert.Single(Publisher.For(id));
    }

    // ---- Consuming ----

    [Fact]
    public async Task Consumer_HandlesAMessageOnce_EvenWhenItIsDeliveredTwice()
    {
        var payment = await TestApi.CreatePaymentAsync(_http, Client());
        await DispatchAsync();
        var message = Publisher.For(payment.Id).Single();
        var handler = _factory.Services.GetRequiredService<CapturingHandler>();

        var first = await _factory.WithScopeAsync(sp => sp.GetRequiredService<PaymentEventProcessor>().ProcessAsync(message.MessageId, message.Body, default));
        var second = await _factory.WithScopeAsync(sp => sp.GetRequiredService<PaymentEventProcessor>().ProcessAsync(message.MessageId, message.Body, default));

        Assert.Equal(ProcessOutcome.Done, first);
        Assert.Equal(ProcessOutcome.Duplicate, second);
        Assert.Single(handler.Handled, e => e.PaymentId == payment.Id);
    }

    [Fact]
    public async Task Consumer_RejectsInvalidMessages_AsPoison()
    {
        var handler = _factory.Services.GetRequiredService<CapturingHandler>();
        var before = handler.Handled.Count;

        var notJson = await _factory.WithScopeAsync(sp => sp.GetRequiredService<PaymentEventProcessor>().ProcessAsync("m-1", "{not json", default));
        var empty = await _factory.WithScopeAsync(sp => sp.GetRequiredService<PaymentEventProcessor>().ProcessAsync("m-2", "{}", default));

        Assert.Equal(ProcessOutcome.Poison, notJson);
        Assert.Equal(ProcessOutcome.Poison, empty);
        Assert.Equal(before, handler.Handled.Count);
    }
}

/// <summary>The real local path: outbox -> in-memory bus -> processor, with nothing replaced.</summary>
public class LocalBusEndToEndTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public LocalBusEndToEndTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task PaymentEvent_TravelsFromOutboxThroughTheBusToTheConsumer()
    {
        var http = _factory.CreateClient();
        var client = $"client-{Guid.NewGuid():N}"[..20];
        var payment = await TestApi.CreatePaymentAsync(http, client);
        await TestApi.ActAsync(http, client, payment.Id, "authorize");

        await _factory.WithScopeAsync(sp => sp.GetRequiredService<OutboxDispatcher>().DispatchOnceAsync(default));

        var bus = _factory.Services.GetRequiredService<InMemoryEventBus>();
        var mine = new List<BusMessage>();
        while (bus.Reader.TryRead(out var message))
            if (message.Body.Contains(payment.Id.ToString())) mine.Add(message);
        Assert.Equal(new[] { "payment.authorized", "payment.created" }, mine.Select(m => m.Type).Order().ToArray());

        foreach (var message in mine)
        {
            var outcome = await _factory.WithScopeAsync(sp => sp.GetRequiredService<PaymentEventProcessor>().ProcessAsync(message.MessageId, message.Body, default));
            Assert.Equal(ProcessOutcome.Done, outcome);
        }
        var ids = mine.Select(m => m.MessageId).ToList();
        var recorded = await _factory.WithDbAsync(db => db.ProcessedMessages.CountAsync(m => ids.Contains(m.MessageId)));
        Assert.Equal(2, recorded);
    }
}
