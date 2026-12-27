using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Ledger_and_Inventory_Service.Security;

public sealed class ServiceTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, IOptionsMonitor<ServiceAuthOptions> serviceAuth)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    // The cause of a rejection goes to the service log only (never the token itself); the 401 body
    // is the same for every cause so a caller cannot tell an expired key from an unknown one.
    private Task<AuthenticateResult> Reject(string reason)
    {
        Logger.LogWarning("Service authentication failed: {Reason}", reason);
        return Task.FromResult(AuthenticateResult.Fail("Invalid service credential"));
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!serviceAuth.CurrentValue.Enabled) return Task.FromResult(AuthenticateResult.NoResult());
        var authorization = Request.Headers.Authorization;
        if (authorization.Count == 0) return Task.FromResult(AuthenticateResult.NoResult());
        var header = authorization.ToString();
        if (authorization.Count != 1 || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Reject("Authorization header is not a single Bearer credential");
        var token = header[7..];
        if (token.Length is < 32 or > 512 || token.Any(char.IsWhiteSpace))
            return Reject("token length is out of range or contains whitespace");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var client = serviceAuth.CurrentValue.Clients.FirstOrDefault(candidate =>
            CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(candidate.TokenSha256)));
        if (client is null) return Reject("unknown token");
        if (client.ExpiresAt.HasValue && client.ExpiresAt <= DateTimeOffset.UtcNow)
            return Reject($"expired token of client {client.ClientId}");
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, client.ClientId) };
        claims.AddRange(client.Scopes.Select(scope => new Claim("scope", scope)));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return WriteProblemAsync(401, "UNAUTHORIZED", "A valid service token is required");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        WriteProblemAsync(403, "FORBIDDEN", "The service token does not grant this operation");

    private Task WriteProblemAsync(int status, string code, string title)
    {
        Response.StatusCode = status;
        var problem = new ProblemDetails
        {
            Status = status, Title = title,
            Type = "https://errors.labbank.example/" + code.ToLowerInvariant()
        };
        problem.Extensions["code"] = code;
        problem.Extensions["correlation_id"] = Context.TraceIdentifier;
        Response.Headers["X-Correlation-ID"] = Context.TraceIdentifier;
        return Response.WriteAsJsonAsync(problem, options: null,
            contentType: "application/problem+json", cancellationToken: Context.RequestAborted);
    }
}
