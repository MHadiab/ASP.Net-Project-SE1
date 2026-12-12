using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Security;
using Ledger_and_Inventory_Service.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ledger_and_Inventory_Service.Controllers;

[ApiController]
[Authorize(Policy = ServicePermissions.Read)]
public class OperationsController(OperationInquiryService inquiry) : ControllerBase
{
    [HttpGet("api/v1/transfers/{transferId}/operations")]
    public async Task<IActionResult> Transfer(string transferId, CancellationToken ct)
    {
        if (!Guid.TryParseExact(transferId, "D", out var parsed) || parsed == Guid.Empty)
            throw new AppException("ERROR_VALIDATION", 400, "transferId must be a non-empty UUID");
        return Ok(await inquiry.GetTransferAsync(parsed, ct));
    }

    [HttpGet("api/v1/operations")]
    public async Task<IActionResult> ByKey([FromQuery] string operation,
        [FromQuery(Name = "idempotency_key")] string key, CancellationToken ct) =>
        Ok(await inquiry.GetByKeyAsync(operation, key, ct));
}
