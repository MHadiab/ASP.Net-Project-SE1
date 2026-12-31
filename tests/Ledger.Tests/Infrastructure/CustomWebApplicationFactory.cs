using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ledger.Tests.Infrastructure;

public class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString;
    public FakeApprovalClient Approvals { get; } = new();

    public CustomWebApplicationFactory(string connectionString)
    {
        _connectionString = connectionString;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = _connectionString,
                ["Outbox:Enabled"] = "false",
                ["ServiceAuth:Enabled"] = "false",
                ["S1_TO_S2_SERVICE_TOKEN"] = string.Empty,
                ["S3_TO_S2_SERVICE_TOKEN"] = string.Empty,
                ["S4_TO_S2_SERVICE_TOKEN"] = string.Empty,
                ["S6_TO_S2_SERVICE_TOKEN"] = string.Empty,
                ["HoldExpiry:IntervalSeconds"] = "3600"
            };

            config.AddInMemoryCollection(settings);
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<AppDbContext>>();

            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(_connectionString));
            services.RemoveAll<IApprovalClient>();
            services.AddSingleton<IApprovalClient>(Approvals);
        });
    }
}
