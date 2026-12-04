namespace PaymentsApi.Security;

/// <summary>Adds defensive headers to every response, including error responses.</summary>
public class SecurityHeadersMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        // OnStarting: the exception handler clears headers, this runs just before the response is sent.
        context.Response.OnStarting(() =>
        {
            var h = context.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["Cache-Control"] = "no-store";
            h["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
            h["Referrer-Policy"] = "no-referrer";
            h["X-Frame-Options"] = "DENY";
            return Task.CompletedTask;
        });
        return next(context);
    }
}
