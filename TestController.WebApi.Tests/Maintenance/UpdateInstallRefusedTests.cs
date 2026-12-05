using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using TestController.Api;
using TestController.Api.Controllers;

namespace TestController.WebApi.Tests.Maintenance;

/// <summary>
/// Windows updates are installed by IT. The REST surface may report and recheck, but must offer no way to install.
/// </summary>
public sealed class UpdateInstallRefusedTests
{
    [Fact]
    public void Api_Should_ExposeNoInstallRoute_When_UpdatesAreReportOnly()
    {
        var offenders = typeof(MaintenanceController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Select(m => (Type: t, Method: m)))
            .Where(x => x.Method.Name.Contains("Install", StringComparison.OrdinalIgnoreCase)
                || x.Method.GetCustomAttributes<HttpMethodAttribute>()
                    .Any(a => a.Template?.Contains("install", StringComparison.OrdinalIgnoreCase) == true))
            .Select(x => $"{x.Type.Name}.{x.Method.Name}")
            .ToList();

        Assert.True(offenders.Count == 0, "Install must stay off the REST API: " + string.Join(", ", offenders));
    }

    [Fact]
    public void FleetServices_Should_LeaveGoldenImageRefreshUnregistered_When_Added()
    {
        // Golden-image refresh installs updates without the AllowUpdateInstall gate; it is safe only while unreachable.
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddFleetMaintenanceServices(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(TestControllerGrpc.Core.Maintenance.IGoldenImageRefreshOperation));
        Assert.False(services.Count == 0, "AddFleetMaintenanceServices registered nothing; this test is not looking at the real registrations.");
    }
}
