using System.Text.Json.Serialization;

namespace Ledger_and_Inventory_Service.DTOs;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record RegisterAccountRequest(Guid AccountId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record AccountStatusRequest(bool? Active);