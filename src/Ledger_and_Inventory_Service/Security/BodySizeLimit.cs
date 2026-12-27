using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Security;

// Rejects request bodies above a fixed size with 413 and a Problem Details body (session 12, section 3).
// A declared Content-Length is checked before anything is read; for chunked bodies the server limit applies
// while the body is read (Kestrel then throws BadHttpRequestException, mapped to 413 in GlobalExceptionHandler).
public static class BodySizeLimit
{
    public const long DefaultMaxBytes = 1_048_576; // 1 MiB; JSON requests of this service are a few hundred bytes

    public static IApplicationBuilder UseBodySizeLimit(this IApplicationBuilder app, long maxBytes = DefaultMaxBytes) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.ContentLength is { } declared && declared > maxBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                var problem = new ProblemDetails
                {
                    Status = StatusCodes.Status413PayloadTooLarge,
                    Title = "Request body too large",
                    Type = "https://errors.labbank.example/payload-too-large"
                };
                problem.Extensions["code"] = "PAYLOAD_TOO_LARGE";
                problem.Extensions["correlation_id"] = context.TraceIdentifier;
                await context.Response.WriteAsJsonAsync(problem, options: null,
                    contentType: "application/problem+json", cancellationToken: context.RequestAborted);
                return;
            }

            var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = maxBytes;

            await next(context);
        });
}
