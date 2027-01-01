using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// A port declared in Application with no Infrastructure registration only fails when the first
/// request reaches it; this catches it at test time instead.
/// </summary>
public sealed class InfrastructureRegistrationTests
{
    [Fact]
    public void RecipientCorrectionsUseAnIsolatedTransactionOwner()
    {
        var descriptor = Assert.Single(new ServiceCollection().AddInfrastructureServices(),
            d => d.ServiceType == typeof(IRecipientCorrectionUnitOfWork));
        Assert.Equal(typeof(EfRecipientCorrectionUnitOfWork), descriptor.ImplementationType);
        Assert.Equal(ServiceLifetime.Transient, descriptor.Lifetime);
    }

    [Fact]
    public void DatabaseDiagnosticsKeepContactValuesPrivateInEveryConfiguration()
    {
        var services = new ServiceCollection()
            .AddSingleton(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()))
            .AddRefTestDatabase((_, options) => options.UseSqlite("Data Source=:memory:"));
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<IDbContextFactory<RefTestManagementContext>>().CreateDbContext();
        var options = context.GetService<IDbContextOptions>();
        Assert.False(options.FindExtension<CoreOptionsExtension>()!.IsSensitiveDataLoggingEnabled);
    }

    [Fact]
    public void EveryApplicationPortHasAnInfrastructureRegistration()
    {
        var services = new ServiceCollection().AddInfrastructureServices();
        var registered = services.Select(descriptor => descriptor.ServiceType).ToHashSet();

        var ports = typeof(IEmailService).Assembly.GetExportedTypes()
            .Where(type => type.IsInterface && type != typeof(IJobPayload))
            .ToArray();

        Assert.All(ports, port => Assert.Equal(typeof(IEmailService).Namespace, port.Namespace));
        Assert.All(ports, port =>
        {
            if (port == typeof(IGroupRosterAdmission))
            {
                // A separately resolved guard could validate against a different context.
                Assert.DoesNotContain(port, registered);
                foreach (var owner in new[] { typeof(IRefTestUnitOfWork), typeof(IExamSessionUnitOfWork) })
                {
                    var unit = Assert.Single(services, descriptor => descriptor.ServiceType == owner);
                    Assert.True(port.IsAssignableFrom(unit.ImplementationType));
                }
            }
            else
                Assert.Contains(port, registered);
        });
    }

    [Fact]
    public void MailboxReviewUsesScopedDecisionsWithoutOptionalFeatures()
    {
        using var provider = new ServiceCollection().AddInfrastructureServices()
            .AddDbContextFactory<RefTestManagementContext>(options => options.UseSqlite("Data Source=:memory:"))
            .BuildServiceProvider(validateScopes: true);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var store = first.ServiceProvider.GetRequiredService<IMailboxReviewStore>();
        Assert.IsType<EfMailboxReviewStore>(store);
        Assert.Same(store, first.ServiceProvider.GetRequiredService<IMailboxReviewStore>());
        Assert.NotSame(store, second.ServiceProvider.GetRequiredService<IMailboxReviewStore>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<Application.Privacy.MailboxReviewHandler>(),
            second.ServiceProvider.GetRequiredService<Application.Privacy.MailboxReviewHandler>());
        var maintenance = first.ServiceProvider.GetRequiredService<MailboxReviewMaintenance>();
        Assert.Same(maintenance, first.ServiceProvider.GetRequiredService<MailboxReviewMaintenance>());
        Assert.NotSame(maintenance, second.ServiceProvider.GetRequiredService<MailboxReviewMaintenance>());
    }

    [Fact]
    public void ParticipantGroupStoreResolvesOncePerScopeWithTheRegisteredClockAndContextFactory()
    {
        var services = new ServiceCollection()
            .AddInfrastructureServices()
            .AddDbContextFactory<RefTestManagementContext>(options => options.UseSqlite("Data Source=:memory:"));
        var library = Assert.Single(services,
            d => d.ServiceType == typeof(Application.ParticipantGroups.ParticipantGroupService));
        Assert.Equal(ServiceLifetime.Scoped, library.Lifetime);
        var descriptor = Assert.Single(services, d => d.ServiceType == typeof(IParticipantGroupStore));
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var store = first.ServiceProvider.GetRequiredService<IParticipantGroupStore>();
        Assert.IsType<EfParticipantGroupStore>(store);
        Assert.Same(store, first.ServiceProvider.GetRequiredService<IParticipantGroupStore>());
        Assert.NotSame(store, second.ServiceProvider.GetRequiredService<IParticipantGroupStore>());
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
