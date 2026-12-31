using Ledger_and_Inventory_Service.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Ledger.Tests;

[Trait("Category", "Unit")]
public class ServiceAuthConfigurationTests
{
    [Theory]
    [InlineData("S1_TO_S2_SERVICE_TOKEN", "S1", "ledger.accounts", "ledger.read")]
    [InlineData("S3_TO_S2_SERVICE_TOKEN", "S3", "ledger.holds", "ledger.read")]
    [InlineData("S4_TO_S2_SERVICE_TOKEN", "S4", "ledger.read", null)]
    [InlineData("S6_TO_S2_SERVICE_TOKEN", "S6", "ledger.read", "ledger.reverse")]
    public void Runtime_token_creates_client_with_expected_scopes(string key, string clientId, string firstScope, string? secondScope)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production, DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [key] = new string('a', 32) });
        builder.Services.AddServiceAuthentication(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        var client = Assert.Single(host.Services.GetRequiredService<IOptions<ServiceAuthOptions>>().Value.Clients);
        Assert.Equal(clientId, client.ClientId);
        Assert.Equal(64, client.TokenSha256.Length);
        Assert.Equal(secondScope is null ? [firstScope] : new[] { firstScope, secondScope }.Order(), client.Scopes.Order());
    }

    [Theory]
    [InlineData("S4_TO_S2_SERVICE_TOKEN")]
    [InlineData("S6_TO_S2_SERVICE_TOKEN")]
    public void Invalid_runtime_token_is_rejected(string key)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production, DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [key] = "short" });
        builder.Services.AddServiceAuthentication(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<IOptions<ServiceAuthOptions>>().Value);
    }

    [Fact]
    public void Duplicate_runtime_tokens_are_rejected()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production, DisableDefaults = true });
        var token = new string('a', 32);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["S4_TO_S2_SERVICE_TOKEN"] = token, ["S6_TO_S2_SERVICE_TOKEN"] = token });
        builder.Services.AddServiceAuthentication(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<ServiceAuthOptions>>().Value);
    }

    [Fact]
    public void Runtime_s6_token_preserves_explicit_scopes()
    {
        var options = new ServiceAuthOptions { Clients = [new ServiceClient { ClientId = "S6", Scopes = [ServicePermissions.Reverse] }] };
        ServiceAuthentication.ApplyS6Token(options, new string('a', 32));
        Assert.Equal(ServicePermissions.Reverse, Assert.Single(Assert.Single(options.Clients).Scopes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Production_rejects_disabled_authentication_or_missing_credentials(bool enabled)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production,
            DisableDefaults = true // No process credentials or appsettings in this negative test.
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            { ["ServiceAuth:Enabled"] = enabled.ToString() });
        builder.Services.AddServiceAuthentication(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<IOptions<ServiceAuthOptions>>().Value);
    }
}
