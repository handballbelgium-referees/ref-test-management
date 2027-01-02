using System.Collections.Immutable;
using System.Reflection;
using System.Text.RegularExpressions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Auth0;
using Handball.Belgium.RefTestManagement.Auth0.Services;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Keycloak;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Require review when a new output path or job writer is added. Source checks inventory
/// the boundaries. The other tests exercise the registered providers and persisted values.
/// </summary>
public sealed class DiagnosticCoverageTests
{
    private static string Root
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "RefTestManagement.slnx")))
                root = root.Parent;
            Assert.NotNull(root);
            return root.FullName;
        }
    }

    private static IEnumerable<string> ProductionSources(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs"))
            yield return file;
        foreach (var child in Directory.EnumerateDirectories(folder))
            if (Path.GetFileName(child) is not ("bin" or "obj"))
                foreach (var file in ProductionSources(child))
                    yield return file;
    }

    [Fact]
    public void ChangesToEmissionBoundariesAndJobWritersRequireReview()
    {
        const string prefix = "RefTestManagement.";
        var root = Root;
        var sources = Directory.EnumerateDirectories(root, prefix + "*")
            .Where(folder => !Path.GetFileName(folder).StartsWith(prefix + "Migrations.", StringComparison.Ordinal)
                && Path.GetFileName(folder) is not ("RefTestManagement.Ui" or "RefTestManagement.UnitTests"))
            .SelectMany(ProductionSources)
            .ToDictionary(file => Path.GetRelativePath(root, file).Replace('\\', '/')[prefix.Length..^3], file => File.ReadAllText(file));

        // Only paths are reported on drift, never the source text or a sample log record.
        void Inventory(string pattern, params string[] expected)
        {
            var actual = sources.Where(pair => Regex.IsMatch(pair.Value, pattern)).Select(pair => pair.Key);
            Assert.Equal(expected.Order(), actual.Order());
        }

        Inventory(@"\bConsole\s*\.|\.ClearProviders\b|\.AddProvider\b|\bILoggerProvider\b",
            "Api/Program", "Api/Services/PrivacyNoticePublicationCommand",
            "Hosting/OperationalLogging", "Hosting/OperationalConsoleProvider");
        Inventory(@"\bOperationalLogging\.(CreateApiBuilder|Configure)\s*\(", "Api/Program", "Worker/Program");
        Inventory(@"\b(EnableSensitiveDataLogging|LogTo|UseHttpLogging|AddHttpLogging|AddLogger|AddDefaultLogger|AddConsole|AddSimpleConsole|AddJsonConsole|AddDebug|AddEventSourceLogger|AddEventLog|AddOpenTelemetry)\s*\(");
        Inventory(@"\.(AddHttpClient|ConfigureHttpClient|RemoveAllLoggers)\b",
            "Auth0/Auth0ServiceExtensions", "Keycloak/Extensions/KeycloakServiceCollectionExtensions",
            "Infrastructure/Extensions/InfrastructureServiceCollectionExtensions");
        foreach (var source in sources.Values)
            Assert.Equal(Regex.Count(source, @"\.(AddHttpClient|ConfigureHttpClient)\b"),
                Regex.Count(source, @"\.RemoveAllLoggers\s*\("));

        Inventory(@"\bLoggerMessage(Attribute)?\b", "Api/Identity/OidcTokenRefresher",
            "Auth0/Services/Auth0ManagementService", "Hosting/BackgroundServices/PrivacyRetentionService",
            "Hosting/BackgroundServices/SessionPublicationService", "Hosting/BackgroundServices/SettingsObservationService",
            "Infrastructure/Logging/OperationalDiagnostic", "Infrastructure/Logging/ServiceLoggerMessages",
            "Keycloak/Services/KeycloakPermissionSyncService", "Security/Authorization/LivePermissionVerifier");
        const string direct = @"\.Log(Information|Warning|Debug|Error|Critical|Trace)?\s*\(";
        Inventory(direct, "Api/Program", "Api/Services/PrivacyChallengeRateLimiter", "Auth0/Services/Auth0ManagementService",
            "Hosting/OperationalLogging", "Hosting/BackgroundServices/PermissionSyncService",
            "Hosting/BackgroundServices/PersonalDataExportRequestCleanupService",
            "Hosting/BackgroundServices/PrivacyWithdrawalCleanupService",
            "Hosting/BackgroundServices/JobHandlers/ApprovalNotificationEmailJobHandler",
            "Infrastructure/Privacy/PersonalDataExportRequestService", "Worker/Program");
        // These remaining aggregate calls start with a literal template, never an exception.
        Inventory(direct + "(?!\\s*\")");
        Inventory(@"\b(OperationalDiagnostic\.Write|ServiceLoggerMessages\.)",
            "Api/Graphql/ConcurrencyErrorFilter", "Api/Graphql/UnhandledExceptionLoggingErrorFilter",
            "Api/Graphql/Mutations/Creation/RefTestCreationMutations", "Api/Graphql/Mutations/ExamSessions/ExamSessionMutations",
            "Api/Graphql/Mutations/Shared/MutationErrorHandling", "Api/Identity/OidcTokenRefresher",
            "Api/Program", "Api/Services/PermissionSnapshotService",
            "Hosting/BackgroundServices/AuditLogCleanupService", "Hosting/BackgroundServices/BackgroundJobService",
            "Hosting/BackgroundServices/JobHandlers/ApprovalNotificationEmailJobHandler",
            "Hosting/BackgroundServices/PrivacyRetentionService", "Hosting/BackgroundServices/RefTestExpirationService",
            "Hosting/OperationalLogging", "Hosting/Services/RedisRefTestSessionService",
            "Infrastructure/IhfRules/IhfRulesQuestionsService", "Infrastructure/Jobs/EfJobQueueStore",
            "Infrastructure/Jobs/Handlers/ApprovalDecisionEmailJobHandler",
            "Infrastructure/Jobs/Handlers/PersonalDataExportChallengeEmailJobHandler",
            "Infrastructure/Jobs/Handlers/PrivacyWithdrawalBatchJobHandler",
            "Infrastructure/Jobs/Handlers/PrivacyWithdrawalChallengeEmailJobHandler",
            "Infrastructure/Jobs/Handlers/ReportEmailJobHandler", "Infrastructure/Privacy/PrivacyWithdrawalRequestService",
            "Infrastructure/Services/Email/EmailService", "Infrastructure/Services/Reports/RefTestReportService",
            "Infrastructure/Services/Reports/RefTestSubscriptionService", "Infrastructure/Services/Shared/JobEnqueueService",
            "Infrastructure/Services/Shared/LogoService");

        Inventory(@"\b[jJ]ob\.Cancel\(|\.(MarkAsPermanentlyFailed|MarkAsFailed|RetireDelivery|RecordDispatchUncertainty|MarkAsFailedAfterAttemptsExhausted)\s*\(",
            "Hosting/BackgroundServices/BackgroundJobService", "Hosting/BackgroundServices/JobHandlers/ApprovalNotificationEmailJobHandler",
            "Application/RefTests/RescheduleRefTestsHandler", "Infrastructure/Jobs/EfJobQueueStore",
            "Infrastructure/Jobs/FeatureDispatchPolicy", "Infrastructure/Jobs/MailDispatchReceiptStore",
            "Infrastructure/Jobs/Handlers/ResultEmailJobHandler", "Infrastructure/Jobs/Handlers/ReportEmailJobHandler",
            "Infrastructure/Jobs/Handlers/PersonalDataExportDeliveryEmailJobHandler",
            "Infrastructure/Jobs/Handlers/InvitationEmailJobHandler", "Infrastructure/Jobs/Handlers/ApprovalDecisionEmailJobHandler",
            "Infrastructure/Persistence/RecipientInvitationWork", "Infrastructure/Privacy/PrivacyWithdrawalRequestService",
            "Infrastructure/Services/Privacy/RefTestPrivacyErasureService", "Infrastructure/Services/Privacy/MailboxPrivacyCleanup",
            "Infrastructure/Services/Shared/JobEnqueueService");
        const string directWrite =
            @"\.ErrorMessage\s*=(?!=)|\.SetProperty\s*\([^,]*\bErrorMessage\b|\bSET\s+\W*ErrorMessage\b";
        Inventory(directWrite, "Hosting/SettingsStartup");
        Assert.Equal(1, Regex.Count(sources["Hosting/SettingsStartup"], directWrite));
        Assert.Equal(1, Regex.Count(sources["Hosting/SettingsStartup"],
            @"\.SetProperty\(\s*job\s*=>\s*job\.ErrorMessage,\s*JobDiagnosticCode\.ReportReissueRequired\s*\)"));
        Assert.Equal(7, Regex.Count(sources["Domain/Jobs/Job"], @"\bErrorMessage\s*=(?!=)"));
        Assert.Equal(0, Regex.Count(sources["Domain/Jobs/Job"],
            @"\bErrorMessage\s*=(?!\s*(null\s*;|JobDiagnosticCode\.(Normalize\(|DispatchUncertain\s*;)))"));

        var ui = Path.Combine(root, prefix + "Ui", "src");
        var client = Directory.EnumerateFiles(ui, "*.ts", SearchOption.AllDirectories)
            .Where(file => !file.EndsWith(".spec.ts", StringComparison.Ordinal))
            .ToDictionary(file => Path.GetRelativePath(ui, file).Replace('\\', '/'), file => File.ReadAllText(file));
        var boundaries = client.Where(item => Regex.IsMatch(item.Value,
            @"\b(console\s*[.\[]|ErrorReporter|reportBootstrapFailure)")).Select(item => item.Key);
        Assert.Equal(["app/app.config.ts", "app/ref-tests/detail/services/ref-test-detail-data.ts",
            "app/services/error-reporter.ts", "app/services/global-error-handler.ts", "main.ts"], boundaries.Order());
        Assert.Equal(1, client.Values.Sum(text => Regex.Count(text, @"\bconsole\s*[.\[]")));
        Assert.Equal(1, Regex.Count(client["app/services/error-reporter.ts"], @"\bconsole\.error\(code\);"));
    }

    [Fact]
    public void ServiceLoggingMethodsCannotAcceptExceptionsOrUnreviewedText()
    {
        var type = typeof(ServiceLoggerMessages);
        var methods = type.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public).Append(type)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(m => m.Name.StartsWith("Log", StringComparison.Ordinal) || m.IsDefined(typeof(LoggerMessageAttribute)));
        Assert.NotEmpty(methods);
        foreach (var method in methods)
        foreach (var parameter in method.GetParameters())
        {
            var value = parameter.ParameterType;
            Assert.True(value == typeof(ILogger) || value == typeof(int) || value == typeof(JobType)
                || value == typeof(MailSignal) || value == typeof(string) && parameter.Name is "serviceName" or "resourceType",
                $"{method.Name} has an unreviewed logging parameter.");
        }
    }

    [Fact]
    public void QueueReasonsMatchTheClosedCatalogAndEveryRestoreCheck()
    {
        string[] allowed =
        [
            "DEPENDENCY_UNAVAILABLE", "DEPENDENCY_TIMEOUT", "CONCURRENCY_CONFLICT", "PERSISTENCE_FAILED", "WRITE_UNCONFIRMED",
            "MAIL_REJECTED", "MAIL_FAILED", "DISPATCH_UNCERTAIN", "REPORT_REISSUE_REQUIRED", "DELIVERY_OBSOLETE", "RESULT_INCOMPLETE",
            "PAYLOAD_INVALID", "REPORT_UNBOUND", "RESULT_UNBOUND", "HANDLER_UNAVAILABLE", "LEASE_EXHAUSTED",
            "JOB_FAILED", "JOB_CANCELLED", "JOB_SUPERSEDED", "LEGACY_REVIEW", "VERIFICATION_FAILED",
            "EXPORT_FAILED", "EXPORT_LIMIT", "PRIVACY_PROCESSING_FAILED", "PRIVACY_REVIEW_REQUIRED", "RETENTION_FAILED",
            "QUESTIONS_UNAVAILABLE", "SCORING_UNAVAILABLE", "CLEANUP_FAILED"
        ];
        var constants = typeof(JobDiagnosticCode).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!);
        Assert.Equal(allowed.Order(), constants.Order());
        Assert.Equal(allowed.Order(), Enum.GetValues<DiagnosticCode>().Select(OperationalDiagnostic.NameOf)
            .Where(JobDiagnosticCode.IsKnown).Order());
        foreach (var code in allowed)
        {
            var job = Job.Create(JobType.InvitationEmail, "{}");
            job.MarkAsFailed(code, 2);
            Assert.Equal(code, job.ErrorMessage);
            job.MarkAsPermanentlyFailed(code + DiagnosticCapture.Marker);
            Assert.True(job.ErrorMessage == JobDiagnosticCode.JobFailed);
        }

        foreach (var provider in new[] { "MySQL", "PostgreSQL", "SQLite", "SqlServer" })
        {
            var script = File.ReadAllText(Path.Combine(Root, "docs", "operations", "job-diagnostics", provider + ".sql"));
            var sections = script.Split("-- BEGIN REPAIR", StringSplitOptions.None);
            Assert.Equal(2, sections.Length);
            foreach (var section in sections)
            {
                var codes = Regex.Matches(section, @"'([A-Z]+_[A-Z_]+)'").Select(match => match.Groups[1].Value);
                Assert.Equal(allowed.Order(), codes.Distinct().Order());
            }
        }
    }

    [Fact]
    public void BothIdentityClientsExcludeDefaultHttpLoggers()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddSingleton<IConfiguration>(configuration)
            .AddAuth0ManagementServices(configuration).AddKeycloakPermissionSync(configuration)
            .BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpMessageHandlerFactory>();
        foreach (var name in new[] { nameof(IAuth0ManagementService), nameof(KeycloakPermissionSyncService) })
        {
            using var root = factory.CreateHandler(name);
            var active = root;
            while (active is DelegatingHandler handler)
            {
                Assert.NotEqual("Microsoft.Extensions.Http.Logging", handler.GetType().Namespace);
                Assert.NotNull(handler.InnerHandler);
                active = handler.InnerHandler;
            }
        }
    }

    [Theory]
    [InlineData(SettingSource.Code)]
    [InlineData(SettingSource.Saved)]
    [InlineData(SettingSource.Deployment)]
    [InlineData(SettingSource.Locked)]
    public async Task MandatoryDiagnosticsRespectDeploymentAndSavedSelections(SettingSource source)
    {
        const SettingId dispatch = SettingId.FeatureDispatchReports;
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(4, FeatureCatalog.Version);
        Assert.Equal(48, FeatureCatalog.All.Length);
        Assert.Equal(45, FeatureCatalog.All.Count(feature => feature.DefaultEnabled));
        var allOff = FeatureCatalog.All.Aggregate(FeatureSelection.Defaults, (flags, entry) => flags.With(entry.Id, false));
        var baseline = SettingsBaseline.Default;
        if (source != SettingSource.Code)
        {
            baseline = baseline with
            {
                Values = baseline.Values with { Features = allOff },
                Sources = baseline.Sources.Add(dispatch, SettingSource.Deployment),
                Locks = source == SettingSource.Locked ? [dispatch] : []
            };
        }

        // A saved enable wins over inherited defaults but cannot override a locked pause.
        var saved = ImmutableDictionary<SettingId, SettingValue>.Empty;
        if (source is SettingSource.Locked or SettingSource.Saved)
            saved = FeatureCatalog.All.ToImmutableDictionary(feature => feature.Id, _ => new SettingValue(Flag: true));
        var settings = SettingsResolver.Resolve(baseline, 1, saved);
        Assert.Equal(source, settings.Source(dispatch));
        var paused = source is SettingSource.Deployment or SettingSource.Locked;
        Assert.Equal(!paused, settings.Values.Features[dispatch]);
        if (source == SettingSource.Deployment) Assert.Equal(allOff, settings.Values.Features);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        using var capture = new DiagnosticCapture();
        await using var provider = new ServiceCollection()
            .AddLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace).AddProvider(capture);
                OperationalLogging.Configure(logging, HostRole.Worker, capture.Stdout, capture.Stderr);
            })
            .AddSingleton<ISettingsReader>(new Reader(settings))
            .AddSingleton(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()))
            .AddRefTestDatabase((_, options) => options.UseSqlite(connection))
            .BuildServiceProvider();
        Assert.IsType<OperationalConsoleProvider>(Assert.Single(provider.GetServices<ILoggerProvider>()));
        var factory = provider.GetRequiredService<IDbContextFactory<RefTestManagementContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        Assert.False(db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()!.IsSensitiveDataLoggingEnabled);
        await db.Database.EnsureCreatedAsync(ct);
        var report = Job.Create(JobType.ReportEmail, DiagnosticCapture.Marker);
        var invitation = Job.Create(JobType.InvitationEmail, "{}");
        invitation.MarkAsFailed(DiagnosticCapture.Marker, 3);
        db.Jobs.AddRange(report, invitation);
        await db.SaveChangesAsync(ct);
        var events = await db.AuditEvents.CountAsync(ct);

        var startup = new SettingsStartup(provider.GetRequiredService<IServiceScopeFactory>(), HostingMode.Worker);
        await startup.InitializeAsync(ct);
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
        logger.LogError(new InvalidOperationException(DiagnosticCapture.Marker), "Unreviewed");
        OperationalDiagnostic.Write(logger, (DiagnosticCode)(-1), DiagnosticOperation.Queue);

        var rows = await db.Jobs.AsNoTracking().ToDictionaryAsync(job => job.Id, ct);
        Assert.Equal(2, rows.Count);
        Assert.True(rows[invitation.Id].ErrorMessage == JobDiagnosticCode.JobFailed);
        Assert.Equal(1, rows[invitation.Id].Attempts);
        Assert.Equal(paused ? JobStatus.Cancelled : JobStatus.Pending, rows[report.Id].Status);
        Assert.True(rows[report.Id].ErrorMessage == (paused ? JobDiagnosticCode.ReportReissueRequired : null));
        Assert.Equal(events, await db.AuditEvents.CountAsync(ct));
        Assert.Empty(capture.Entries);
        Assert.False(capture.Leaked);
        Assert.Equal(1, Regex.Count(capture.Error, "event=93801 category=runtime code=UNEXPECTED operation=Queue"));
    }

    private sealed class Reader(SettingsSnapshot settings) : ISettingsReader
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(settings);
    }
}
