using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// A port declared in Application with no Infrastructure registration only fails when the first
/// request reaches it; this catches it at test time instead.
/// </summary>
public sealed class InfrastructureRegistrationTests
{
    [Fact]
    public void EveryApplicationPortHasAnInfrastructureRegistration()
    {
        var registered = new ServiceCollection()
            .AddInfrastructureServices()
            .Select(descriptor => descriptor.ServiceType)
            .ToHashSet();

        var ports = typeof(IEmailService).Assembly.GetExportedTypes()
            .Where(type => type.IsInterface && type != typeof(IJobPayload))
            .ToArray();

        Assert.All(ports, port => Assert.Equal(typeof(IEmailService).Namespace, port.Namespace));
        Assert.All(ports, port => Assert.Contains(port, registered));
    }

    [Fact]
    public void TemplateStoreUsesTheScopedPersistenceAdapter()
    {
        var useCase = Assert.Single(new ServiceCollection().AddInfrastructureServices(),
            d => d.ServiceType == typeof(Application.RefTestTemplates.TemplateService));
        Assert.Equal(ServiceLifetime.Scoped, useCase.Lifetime);
        var descriptor = Assert.Single(new ServiceCollection().AddInfrastructureServices(),
            d => d.ServiceType == typeof(IRefTestTemplateStore));

        Assert.Equal(typeof(EfRefTestTemplateStore), descriptor.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
    }

    [Fact]
    public void SettingsStoreUsesTheScopedPersistenceAdapter()
    {
        var features = Assert.Single(new ServiceCollection().AddInfrastructureServices(),
            d => d.ServiceType == typeof(Application.Settings.FeatureAccess));
        Assert.Equal(ServiceLifetime.Scoped, features.Lifetime);
        var descriptor = Assert.Single(new ServiceCollection().AddInfrastructureServices(),
            d => d.ServiceType == typeof(ISettingsStore));

        Assert.Equal(typeof(EfSettingsStore), descriptor.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
    }

    [Fact]
    public void TheJobExecutionContextIsScopedSoEachWorkerPassSeesItsOwnJob()
    {
        var descriptor = Assert.Single(
            new ServiceCollection().AddInfrastructureServices(),
            d => d.ServiceType == typeof(Handball.Belgium.RefTestManagement.Infrastructure.Jobs.JobExecutionContext));

        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
    }
}
