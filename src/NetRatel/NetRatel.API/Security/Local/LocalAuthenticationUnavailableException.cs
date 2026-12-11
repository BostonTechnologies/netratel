namespace NetRatel.API.Security.Local;

internal sealed class LocalAuthenticationUnavailableException(Exception? innerException = null)
    : Exception(Title, innerException)
{
    private const string Title = "Local authentication is temporarily unavailable.";

    internal static Task WriteResponseAsync(HttpContext context, string correlationId)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "5";
        context.Response.Headers["X-Correlation-Id"] = correlationId;
        return context.Response.WriteAsJsonAsync(new
        {
            type = "https://httpstatuses.com/503",
            title = Title,
            status = StatusCodes.Status503ServiceUnavailable,
            code = "local_authentication_unavailable",
            traceId = context.TraceIdentifier,
            extensions = new { correlationId }
        }, options: null, contentType: "application/problem+json", cancellationToken: context.RequestAborted);
    }
}
