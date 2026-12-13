using System.Reflection;
using Ledger_and_Inventory_Service.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Ledger.Tests;

public class EndpointSecurityTests
{
    private static List<(Type Controller, MethodInfo Action)> Actions() =>
        typeof(Program).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
                .Select(m => (t, m)))
            .ToList();

    private static bool Has<T>((Type Controller, MethodInfo Action) a) where T : Attribute =>
        a.Action.GetCustomAttributes<T>().Any() || a.Controller.GetCustomAttributes<T>().Any();

    [Fact]
    public void Every_endpoint_declares_its_access_rule()
    {
        var missing = Actions()
            .Where(a => !Has<AuthorizeAttribute>(a) && !Has<AllowAnonymousAttribute>(a))
            .Select(a => $"{a.Controller.Name}.{a.Action.Name}").ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public void Only_health_endpoints_are_anonymous()
    {
        var anonymous = Actions().Where(Has<AllowAnonymousAttribute>)
            .Select(a => a.Controller.Name).Distinct().ToList();

        Assert.Equal(new[] { "HealthController" }, anonymous);
    }

    [Fact]
    public void Policies_refer_to_known_scopes()
    {
        var policies = Actions()
            .SelectMany(a => a.Action.GetCustomAttributes<AuthorizeAttribute>()
                .Concat(a.Controller.GetCustomAttributes<AuthorizeAttribute>()))
            .Select(x => x.Policy).Where(p => p is not null).Distinct();

        Assert.All(policies, p => Assert.Contains(p!, ServicePermissions.All));
    }
}