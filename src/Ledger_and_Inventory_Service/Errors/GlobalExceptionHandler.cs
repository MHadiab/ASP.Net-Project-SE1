using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Ledger_and_Inventory_Service.Errors;

using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

public class GlobalExceptionHandler(
    IProblemDetailsService problems,
    ILogger<GlobalExceptionHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext ctx, Exception ex, CancellationToken ct)
    {
        var correlationId =
            ctx.Request.Headers["X-Correlation-ID"].FirstOrDefault()
            ?? ctx.TraceIdentifier;

        object? errors = null;
        string? detail = null;

        int status;
        string code, title;

        switch (ex)
        {
            case ValidationException v:
                // S1 account endpoints use a distinct validation error code.
                var validationCode = ctx.Request.Path.StartsWithSegments("/api/v1/accounts")
                    ? "VALIDATION_ERROR"
                    : "ERROR_VALIDATION";

                (status, code, title) = (400, validationCode, "Validation failed");
                detail = "The request body or parameters are invalid.";
                errors = v.Errors
                    .Select(e => new { field = e.PropertyName, message = e.ErrorMessage })
                    .ToList();
                break;

            case AppException a:
                (status, code, title) = (a.Status, a.Code, a.Title);
                detail = a.Message;
                break;
            case BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }:
                (status, code, title) = (413, "PAYLOAD_TOO_LARGE", "Request body too large");
                break;
            // S1 never retries 409. Only explicit AppException conflicts are final.
            // Expected duplicates already use ON CONFLICT; unknown constraints are server errors.
            case Exception error when ctx.Request.Path.StartsWithSegments("/api/v1/accounts")
                && FindPostgres(error) is { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure
                    or Npgsql.PostgresErrorCodes.DeadlockDetected }:
                (status, code, title) = (503, "SERVICE_UNAVAILABLE", "Concurrent database change");
                detail = "Retry the same request with backoff. Preserve the Idempotency-Key for POST.";
                break;
            case Exception conflict when !ctx.Request.Path.StartsWithSegments("/api/v1/accounts")
                && FindPostgres(conflict) is
            { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation
                or Npgsql.PostgresErrorCodes.SerializationFailure
                or Npgsql.PostgresErrorCodes.DeadlockDetected }:
                (status, code, title) = (409, "CONFLICT", "Conflict");
                detail = "The request conflicted with a concurrent change. Retry the request.";
                break;
            
            case Exception databaseError when databaseError is Npgsql.NpgsqlException { IsTransient: true }
                or Microsoft.EntityFrameworkCore.DbUpdateException { InnerException: Npgsql.NpgsqlException { IsTransient: true } }
                or InvalidOperationException { InnerException: Npgsql.NpgsqlException { IsTransient: true } }:
                (status, code, title) = (503, "SERVICE_UNAVAILABLE", "Database temporarily unavailable");
                detail = "Retry the identical request with the same Idempotency-Key or use operation inquiry.";
                break;

            default:
                (status, code, title) = (500, "INTERNAL_ERROR", "Unexpected error");
                break;
        }

        if (status >= 500) log.LogError(ex, "Unhandled exception");

        ctx.Response.StatusCode = status;
        ctx.Response.Headers["X-Correlation-ID"] = correlationId;

        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Type = "https://errors.labbank.example/" + code.ToLower().Replace('_', '-')
        };
        problem.Extensions["code"] = code;
        problem.Extensions["correlation_id"] = correlationId;
        if (errors is not null) problem.Extensions["errors"] = errors;

        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = ctx,
            ProblemDetails = problem
        });
    }
    private static Npgsql.PostgresException? FindPostgres(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is Npgsql.PostgresException pg) return pg;
        return null;
    }
}
