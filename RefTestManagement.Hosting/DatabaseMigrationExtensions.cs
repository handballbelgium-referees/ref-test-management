using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting;

public static class DatabaseMigrationExtensions
{
    /// <summary>The migration job has no API appsettings. Never assume a class fallback was operator-verified.</summary>
    public static ScoringPolicy ReadScoringUpgradePolicy(this IConfiguration configuration, DateTime nowUtc)
    {
        var section = configuration.GetSection(nameof(ScoreConfiguration));
        string[] fields =
        [
            nameof(ScoreConfiguration.PassingPercentage), nameof(ScoreConfiguration.Correct),
            nameof(ScoreConfiguration.InCorrect), nameof(ScoreConfiguration.NotAnswered),
            nameof(ScoreConfiguration.NegativeScore), nameof(ScoreConfiguration.PenalizeGuessingStrategy)
        ];
        foreach (var field in fields)
            if (string.IsNullOrWhiteSpace(section[field]))
                throw new InvalidOperationException($"Supply the verified ScoreConfiguration:{field} for scoring initialization.");
        try
        {
            return RefTestScoringPolicy.Adopt(section.Get<ScoreConfiguration>()!, nowUtc);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException("Invalid ScoreConfiguration for scoring initialization.");
        }
    }

    public static async Task MigrateRefTestManagementDatabase(
        this IServiceProvider serviceProvider,
        CancellationToken cancellationToken = default,
        ScoringPolicy? initializeScoring = null,
        bool initializePublication = false)
    {
        using var scope = serviceProvider.CreateScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<RefTestManagementContext>>()
            .CreateDbContextAsync(cancellationToken);

        await MailboxReviewMaintenance.CheckUpgradeAsync(context, cancellationToken);
        await context.Database.MigrateAsync(cancellationToken);
        var clock = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        await MailboxReviewMaintenance.ReconcileAsync(context, clock.GetUtcNow().UtcDateTime, cancellationToken);
        if (initializeScoring is not null)
            await ScoringPolicyUpgrade.InitializeAsync(context, initializeScoring, cancellationToken);
        if (initializePublication)
            await PublicationUpgrade.InitializeAsync(context, clock.GetUtcNow().UtcDateTime, cancellationToken);
    }

    /// <summary>Check the privacy schema and completed reconciliation before serving requests or jobs.</summary>
    public static async Task EnsureMailboxReviewReadyAsync(this IServiceProvider serviceProvider,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceProvider.CreateScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<RefTestManagementContext>>()
            .CreateDbContextAsync(cancellationToken);
        await MailboxReviewMaintenance.EnsureReadyAsync(context, cancellationToken);
    }

    public static async Task EnsureScoringReadyAsync(this IServiceProvider serviceProvider,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceProvider.CreateScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<RefTestManagementContext>>()
            .CreateDbContextAsync(cancellationToken);
        await ScoringPolicyUpgrade.EnsureReadyAsync(context, cancellationToken);
    }

    public static async Task EnsurePublicationReadyAsync(this IServiceProvider serviceProvider,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceProvider.CreateScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<RefTestManagementContext>>()
            .CreateDbContextAsync(cancellationToken);
        await PublicationUpgrade.EnsureReadyAsync(context, cancellationToken);
    }
}
