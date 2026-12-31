using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Azure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;

var builder = Host.CreateApplicationBuilder(args);
var initializeScoring = args.Contains("--initialize-scoring", StringComparer.Ordinal);
if (args.Contains("--migrate", StringComparer.Ordinal))
{
    var policy = initializeScoring ? builder.Configuration.ReadScoringUpgradePolicy(DateTime.UtcNow) : null;
    builder.Services.AddRefTestManagementMigrationServices(builder.Configuration);
    using var migrationHost = builder.Build();
    await migrationHost.Services.MigrateRefTestManagementDatabase(initializeScoring: policy);
    return;
}
if (initializeScoring)
    throw new InvalidOperationException("--initialize-scoring requires --migrate.");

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
    dataProtectionKeyProtection);
builder.Services.AddIhfRulesQuestionsHttpClient(builder.Configuration["RulesQuestions:Url"]);
await hostingProvider.ConfigureRedisConnectionAsync(builder.Services);

using var worker = builder.Build();
await worker.Services.EnsureScoringReadyAsync();
await worker.RunAsync();
