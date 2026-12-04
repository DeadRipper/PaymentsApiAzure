using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace PaymentsApi.Webhooks;

public static class WebhookEndpoints
{
    private const int MaxBodyBytes = 64 * 1024;

    public static void MapWebhooks(this IEndpointRouteBuilder app)
    {
        app.MapPost("/webhooks/bank", async (HttpContext http, WebhookService service, CancellationToken ct) =>
        {
            var limit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = MaxBodyBytes;
            if (http.Request.ContentLength > MaxBodyBytes)
                return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Payload too large");

            // The signature covers the raw bytes, so the body is read as-is before any parsing.
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct);

            var outcome = await service.ProcessAsync(body, http.Request.Headers[WebhookSigner.HeaderName], ct);
            IResult result = outcome switch
            {
                WebhookOutcome.InvalidSignature => Results.Problem(statusCode: 401, title: "Invalid signature"),
                WebhookOutcome.StaleTimestamp => Results.Problem(statusCode: 401, title: "Timestamp outside the allowed window"),
                WebhookOutcome.BadPayload => Results.Problem(statusCode: 400, title: "Invalid payload"),
                WebhookOutcome.Conflict => Results.Problem(statusCode: 409, title: "Conflict, retry later"),
                WebhookOutcome.Applied => Results.Ok(new { status = "applied" }),
                WebhookOutcome.Duplicate => Results.Ok(new { status = "duplicate" }),
                _ => Results.Ok(new { status = "ignored" })
            };
            return result;
        }).AllowAnonymous(); // no bearer token: authenticated by the HMAC signature
    }
}
