using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Azure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;

await OperationalLogging.RunAsync(HostRole.Worker, async signals =>
{
    var builder = Host.CreateApplicationBuilder(args);
    OperationalLogging.Configure(builder.Logging, HostRole.Worker);
    var initializeScoring = args.Contains("--initialize-scoring", StringComparer.Ordinal);
    var initializePublication = args.Contains("--initialize-publication", StringComparer.Ordinal);
    if (args.Contains("--migrate", StringComparer.Ordinal))
    {
        var policy = initializeScoring ? builder.Configuration.ReadScoringUpgradePolicy(DateTime.UtcNow) : null;
        builder.Services.AddRefTestManagementMigrationServices(builder.Configuration);
        using var migrationHost = builder.Build();
        await migrationHost.Services.MigrateRefTestManagementDatabase(
            initializeScoring: policy, initializePublication: initializePublication);
        migrationHost.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup")
            .LogInformation("Database migration completed");
        return;
    }
    if (initializeScoring)
        throw new InvalidOperationException("--initialize-scoring requires --migrate.");
    if (initializePublication)
        throw new InvalidOperationException("--initialize-publication requires --migrate.");

    var hostingMode = HostingModeConfiguration.GetWorkerMode(builder.Configuration);
    var hostingProvider = HostingProviderConfiguration.Create(
        builder.Configuration,
        builder.Environment,
        [
            new AzureHostingProviderAdapter()
        ]);
    var dataProtectionKeyProtection = hostingProvider.CreateDataProtectionKeyProtection();
    builder.Services.AddRefTestManagementHosting(
        builder.Configuration,
        hostingMode,
        dataProtectionKeyProtection, builder.Environment, hostingProvider.Provider);
    builder.Services.AddIhfRulesQuestionsHttpClient(builder.Configuration["RulesQuestions:Url"]);
    await hostingProvider.ConfigureRedisConnectionAsync(builder.Services);

    using var worker = builder.Build();
    signals.Observe(worker);
    await worker.Services.EnsureMailboxReviewReadyAsync(
        worker.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
    await worker.Services.EnsureScoringReadyAsync();
    await worker.Services.EnsurePublicationReadyAsync();
    await worker.Services.GetRequiredService<SettingsStartup>().InitializeAsync(
        worker.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
    await worker.RunAsync();
});
