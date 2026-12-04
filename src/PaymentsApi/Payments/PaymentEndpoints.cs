using Microsoft.AspNetCore.Mvc;
using PaymentsApi.Security;

namespace PaymentsApi.Payments;

public static class PaymentEndpoints
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    public static void MapPayments(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/payments");

        group.MapPost("/", async (
            HttpContext http,
            [FromBody] CreatePaymentRequest? request,
            PaymentService service,
            CancellationToken ct) =>
        {
            var clientId = ClientIdentity.GetClientId(http.User);
            if (clientId is null) return NoClient();

            var key = http.Request.Headers[IdempotencyKeyHeader].ToString().Trim();
            if (key.Length == 0 || key.Length > CreatePaymentValidator.MaxIdempotencyKeyLength)
                return Problem(StatusCodes.Status400BadRequest, "Invalid idempotency key",
                    $"The {IdempotencyKeyHeader} header is required (1-{CreatePaymentValidator.MaxIdempotencyKeyLength} characters).");

            var errors = CreatePaymentValidator.Validate(request);
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);

            var result = await service.CreateAsync(clientId, key, request!, ct);
            switch (result.Outcome)
            {
                case CreatePaymentOutcome.KeyReusedWithDifferentBody:
                    return Problem(StatusCodes.Status422UnprocessableEntity, "Idempotency key reused",
                        "This Idempotency-Key was already used with a different request body.");

                case CreatePaymentOutcome.ConcurrentDuplicate:
                    return Problem(StatusCodes.Status409Conflict, "Request in progress",
                        "A request with this Idempotency-Key was just processed. Retry to get the stored response.");

                default:
                    var replayed = result.Outcome == CreatePaymentOutcome.Replayed;
                    http.Response.Headers[ReplayedHeader] = replayed ? "true" : "false";
                    http.Response.Headers.Location = $"/payments/{result.PaymentId}";
                    return Results.Content(result.Body!, "application/json", statusCode: result.StatusCode);
            }
        }).RequireAuthorization(AuthConstants.WritePolicy);

        group.MapGet("/{id:guid}", async (HttpContext http, Guid id, PaymentService service, CancellationToken ct) =>
        {
            var clientId = ClientIdentity.GetClientId(http.User);
            if (clientId is null) return NoClient();

            var payment = await service.GetAsync(clientId, id, ct);
            return payment is null
                ? Problem(StatusCodes.Status404NotFound, "Not found", "Payment not found.")
                : Results.Ok(PaymentResponse.From(payment));
        }).RequireAuthorization(AuthConstants.ReadPolicy);

        MapAction(group, "authorize", (s, c, id, ct) => s.AuthorizeAsync(c, id, ct));
        MapAction(group, "capture", (s, c, id, ct) => s.CaptureAsync(c, id, ct));
        MapAction(group, "refund", (s, c, id, ct) => s.RefundAsync(c, id, ct));
    }

    private static void MapAction(
        RouteGroupBuilder group, string name,
        Func<PaymentLifecycleService, string, Guid, CancellationToken, Task<TransitionResult>> action)
    {
        group.MapPost($"/{{id:guid}}/{name}", async (
            HttpContext http, Guid id, PaymentLifecycleService service, CancellationToken ct) =>
        {
            var clientId = ClientIdentity.GetClientId(http.User);
            if (clientId is null) return NoClient();

            var result = await action(service, clientId, id, ct);
            return result.Outcome switch
            {
                TransitionOutcome.Done => Results.Ok(PaymentResponse.From(result.Payment!)),
                TransitionOutcome.NotFound => Problem(StatusCodes.Status404NotFound, "Not found", "Payment not found."),
                TransitionOutcome.BankDeclined => Problem(StatusCodes.Status422UnprocessableEntity, "Bank declined", result.Detail ?? "Declined."),
                _ => Problem(StatusCodes.Status409Conflict, "Invalid state", result.Detail ?? "The payment state does not allow this action.")
            };
        }).RequireAuthorization(AuthConstants.WritePolicy);
    }

    private static IResult NoClient() =>
        Problem(StatusCodes.Status403Forbidden, "Forbidden", "The access token does not identify a calling application.");

    private static IResult Problem(int status, string title, string detail) =>
        Results.Problem(statusCode: status, title: title, detail: detail);
}
