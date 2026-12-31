using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Ledger_and_Inventory_Service.Security;

public sealed class ServiceAuthOptions
{
    public bool Enabled { get; set; } = true;
    public List<ServiceClient> Clients { get; set; } = [];
}

public sealed class ServiceClient
{
    public string ClientId { get; set; } = "";
    public string TokenSha256 { get; set; } = "";
    public string[] Scopes { get; set; } = [];
    public DateTimeOffset? ExpiresAt { get; set; }
}

public static class ServicePermissions
{
    public const string Read = "ledger.read";
    public const string Holds = "ledger.holds";
    public const string Reverse = "ledger.reverse";
    public const string Post = "ledger.post";
    public const string Accounts = "ledger.accounts";
    public static readonly string[] All = [Read, Holds, Reverse, Post, Accounts];
}

public static class ServiceAuthentication
{
    public const string S1TokenKey = "S1_TO_S2_SERVICE_TOKEN";
    public const string S3TokenKey = "S3_TO_S2_SERVICE_TOKEN";
    public const string S4TokenKey = "S4_TO_S2_SERVICE_TOKEN";
    public const string S6TokenKey = "S6_TO_S2_SERVICE_TOKEN";

    public static void ApplyS3Token(ServiceAuthOptions options, string? rawToken) =>
        ApplyToken(options, rawToken, S3TokenKey, "S3", [ServicePermissions.Read, ServicePermissions.Holds]);

    public static void ApplyS1Token(ServiceAuthOptions options, string? rawToken) =>
        ApplyToken(options, rawToken, S1TokenKey, "S1", [ServicePermissions.Read, ServicePermissions.Accounts]);

    public static void ApplyS4Token(ServiceAuthOptions options, string? rawToken) =>
        ApplyToken(options, rawToken, S4TokenKey, "S4", [ServicePermissions.Read]);

    public static void ApplyS6Token(ServiceAuthOptions options, string? rawToken) =>
        ApplyToken(options, rawToken, S6TokenKey, "S6", [ServicePermissions.Read, ServicePermissions.Reverse]);

    private static void ApplyToken(ServiceAuthOptions options, string? rawToken, string key,
        string clientId, string[] scopes)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return;
        var token = rawToken.Trim();
        if (token.Length is < 32 or > 512 || token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException(
                $"{key} must be 32-512 characters long and contain no whitespace.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        var existing = options.Clients.FirstOrDefault(client => client.ClientId == clientId);
        if (existing is null)
            options.Clients.Add(new ServiceClient { ClientId = clientId, TokenSha256 = hash, Scopes = scopes });
        else
            existing.TokenSha256 = hash;
    }
    public static IServiceCollection AddServiceAuthentication(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment)
    {
        services.PostConfigure<ServiceAuthOptions>(options =>
        {
            ApplyS1Token(options, configuration[S1TokenKey]);
            ApplyS3Token(options, configuration[S3TokenKey]);
            ApplyS4Token(options, configuration[S4TokenKey]);
            ApplyS6Token(options, configuration[S6TokenKey]);
        });
        services.AddOptions<ServiceAuthOptions>().Bind(configuration.GetSection("ServiceAuth"))
            .Validate(options => options.Enabled || environment.IsDevelopment() || environment.IsEnvironment("Testing"),
                "Service authentication can only be disabled in Development or Testing.")
            .Validate(options => !options.Enabled || options.Clients.Count > 0 && options.Clients.All(client =>
                !string.IsNullOrWhiteSpace(client.ClientId) && client.ClientId.Length <= 64
                && client.TokenSha256 is { Length: 64 } && client.TokenSha256.All(Uri.IsHexDigit)
                && client.Scopes is { Length: > 0 } && client.Scopes.All(ServicePermissions.All.Contains))
                && options.Clients.Select(client => client.TokenSha256).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                    == options.Clients.Count,
                "Configure service identities with unique SHA-256 token hashes and known scopes.")
            .ValidateOnStart();
        services.AddAuthentication("ServiceToken")
            .AddScheme<AuthenticationSchemeOptions, ServiceTokenHandler>("ServiceToken", _ => { });
        services.AddAuthorization(options =>
        {
            bool Disabled() => !configuration.GetValue("ServiceAuth:Enabled", true);
            options.FallbackPolicy = new AuthorizationPolicyBuilder("ServiceToken")
                .RequireAssertion(context => Disabled() || context.User.Identity?.IsAuthenticated == true).Build();
            foreach (var scope in ServicePermissions.All)
                options.AddPolicy(scope, policy => policy.AddAuthenticationSchemes("ServiceToken")
                    .RequireAssertion(context => Disabled() || context.User.HasClaim("scope", scope)
                        && (scope != ServicePermissions.Reverse || context.User.HasClaim(ClaimTypes.NameIdentifier, "S6"))));
        });
        return services;
    }
}
