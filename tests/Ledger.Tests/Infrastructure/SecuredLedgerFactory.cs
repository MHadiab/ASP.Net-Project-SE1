using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Ledger.Tests.Infrastructure;

// Same host as CustomWebApplicationFactory, but with service authentication switched ON.
// Every key is generated inside the test run; only its SHA-256 hash reaches the service,
// exactly like production. No real key and no env file is used (session 12, section 5).
public sealed class SecuredLedgerFactory(string connectionString) : CustomWebApplicationFactory(connectionString)
{
    public sealed record TestKey(string ClientId, string Token, string[] Scopes, DateTimeOffset? ExpiresAt = null);

    private static TestKey NewKey(string clientId, DateTimeOffset? expiresAt, params string[] scopes) =>
        new(clientId, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(), scopes, expiresAt);

    // One key per kind of caller. The scopes mirror what each real caller is granted.
    public TestKey S3Holds { get; } = NewKey("S3", null, "ledger.read", "ledger.holds");
    public TestKey S1Accounts { get; } = NewKey("S1", null, "ledger.accounts", "ledger.read");
    public TestKey S4ReadOnly { get; } = NewKey("S4", null, "ledger.read");
    public TestKey S6Reverse { get; } = NewKey("S6", null, "ledger.reverse");
    public TestKey Poster { get; } = NewKey("OPERATOR", null, "ledger.post");
    // Has the scope but not the S6 identity that the reverse policy also requires.
    public TestKey ReverseNotS6 { get; } = NewKey("S3-WITH-REVERSE", null, "ledger.reverse");
    public TestKey Expired { get; } = NewKey("OLD", DateTimeOffset.UtcNow.AddDays(-1), "ledger.read");

    private IEnumerable<TestKey> AllKeys =>
        [S3Holds, S1Accounts, S4ReadOnly, S6Reverse, Poster, ReverseNotS6, Expired];

    public const string FrontendOrigin = "http://localhost:5200";
    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
        {
            // Added after the base factory's settings, so ServiceAuth:Enabled=true wins.
            var settings = new Dictionary<string, string?>
            {
                ["ServiceAuth:Enabled"] = "true",
                ["Cors:AllowedOrigins:0"] = FrontendOrigin   // the Blazor frontend of this test run
            };            var index = 0;
            foreach (var key in AllKeys)
            {
                var prefix = $"ServiceAuth:Clients:{index++}";
                settings[$"{prefix}:ClientId"] = key.ClientId;
                settings[$"{prefix}:TokenSha256"] = Hash(key.Token);
                for (var i = 0; i < key.Scopes.Length; i++) settings[$"{prefix}:Scopes:{i}"] = key.Scopes[i];
                if (key.ExpiresAt is { } expires) settings[$"{prefix}:ExpiresAt"] = expires.ToString("O");
            }
            config.AddInMemoryCollection(settings);
        });
    }
}
