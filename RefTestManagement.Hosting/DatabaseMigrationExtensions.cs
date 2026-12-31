using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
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
        ScoringPolicy? initializeScoring = null)
    {
        using var scope = serviceProvider.CreateScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<RefTestManagementContext>>()
            .CreateDbContextAsync(cancellationToken);

        await context.Database.MigrateAsync(cancellationToken);
        if (initializeScoring is not null)
            await ScoringPolicyUpgrade.InitializeAsync(context, initializeScoring, cancellationToken);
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
}
