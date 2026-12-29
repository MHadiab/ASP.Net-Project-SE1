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
