using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Ledger.Tests;

public class S1ContractTests
{
    [Fact]
    public void StartupReplacesConfiguredHashWithoutAddingPrivileges()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var options = new ServiceAuthOptions { Clients = [new ServiceClient { ClientId = "S1", Scopes = [ServicePermissions.Accounts] }] };
        ServiceAuthentication.ApplyS1Token(options, token);
        var client = Assert.Single(options.Clients);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant(), client.TokenSha256);
        Assert.Equal(ServicePermissions.Accounts, Assert.Single(client.Scopes));
        Assert.Throws<InvalidOperationException>(() => ServiceAuthentication.ApplyS1Token(options, "short"));
    }

    private sealed class Writer : IProblemDetailsService
    {
        public ValueTask WriteAsync(ProblemDetailsContext context) => ValueTask.CompletedTask;
        public ValueTask<bool> TryWriteAsync(ProblemDetailsContext context) => ValueTask.FromResult(true);
    }

    [Theory]
    [InlineData("/api/v1/accounts", "40001", 503)]
    [InlineData("/api/v1/accounts/123/status", "40P01", 503)]
    [InlineData("/api/v1/accounts", "23505", 500)]
    [InlineData("/api/v1/holds", "40001", 409)]
    public async Task DatabaseConflict(string path, string state, int expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        var handler = new GlobalExceptionHandler(new Writer(), NullLogger<GlobalExceptionHandler>.Instance);
        var error = new Exception("wrapped", new PostgresException("test", "ERROR", "ERROR", state));
        await handler.TryHandleAsync(ctx, error, default);
        Assert.Equal(expected, ctx.Response.StatusCode);
    }
}
