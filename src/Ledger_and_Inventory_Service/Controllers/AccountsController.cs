using FluentValidation;
using FluentValidation.Results;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Services;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Ledger_and_Inventory_Service.Validators;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

// Calls made by S1 (contract s2-ledger.openapi.yaml).
// No [ApiController] on purpose: binding problems (bad uuid, wrong type, unknown
// property) must become the S1 contract error VALIDATION_ERROR, which the global
// exception handler produces for FluentValidation's ValidationException.
[Route("api/v1/accounts")]
[Microsoft.AspNetCore.Authorization.Authorize(Policy = Ledger_and_Inventory_Service.Security.ServicePermissions.Accounts)]
public class AccountsController(
    ILedgerAccountService accounts,
    IdempotencyService idempotency) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Register(
        [FromBody] RegisterAccountRequest? request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId,
        CancellationToken ct)
    {
        UseCorrelationId(correlationId);
        EnsureBound(request);
        new RegisterAccountValidator().ValidateAndThrow(request!);

        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw Failure("Idempotency-Key", "Idempotency-Key header is required (max 128 characters).");

        // Same key + same body: stored answer. Same key + other body: 409 IDEMPOTENCY_KEY_REUSED.
        await idempotency.ExecuteAsync(
            "register-account",
            idempotencyKey,
            request!,
            204,
            async () =>
            {
                await accounts.RegisterAsync(request!.AccountId, ct);
                return true;
            },
            ct);

        return NoContent();
    }

    [HttpPatch("{accountId}/status")]
    public async Task<IActionResult> SetStatus(
        Guid accountId,
        [FromBody] AccountStatusRequest? request,
        [FromHeader(Name = "X-Correlation-ID")] string? correlationId,
        CancellationToken ct)
    {
        UseCorrelationId(correlationId);
        EnsureBound(request);

        if (accountId == Guid.Empty)
            throw Failure("account_id", "account_id must be a valid UUID.");

        new AccountStatusValidator().ValidateAndThrow(request!);

        // Absolute value, so repeating the call is harmless.
        await accounts.SetActiveAsync(accountId, request!.Active!.Value, ct);
        return NoContent();
    }

    private void EnsureBound(object? request)
    {
        if (ModelState.IsValid && request is not null) return;

        var failures = ModelState
            .Where(kv => kv.Value?.Errors.Count > 0)
            .SelectMany(kv => kv.Value!.Errors.Select(e => new ValidationFailure(
                kv.Key,
                string.IsNullOrEmpty(e.ErrorMessage) ? "Invalid value." : e.ErrorMessage)))
            .ToList();

        if (failures.Count == 0)
            failures.Add(new ValidationFailure("body", "A request body is required."));

        throw new ValidationException(failures);
    }

    private static ValidationException Failure(string field, string message) =>
        new([new ValidationFailure(field, message)]);

    private void UseCorrelationId(string? correlationId)
    {
        var id = string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 64
            ? HttpContext.TraceIdentifier
            : correlationId;

        HttpContext.TraceIdentifier = id;

        Response.OnStarting(() =>
        {
            Response.Headers["X-Correlation-ID"] = id;
            return Task.CompletedTask;
        });
    }
}