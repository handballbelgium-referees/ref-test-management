using System.Collections;
using System.Diagnostics;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class OperationalLoggingTests
{
    private const string Root = "Handball.Belgium.RefTestManagement.";
    private const string Background = Root + "Hosting.BackgroundServices.";

    [Theory]
    [InlineData(HostRole.Api)]
    [InlineData(HostRole.Worker)]
    public void UsesOneSinkAndProjectsAllSevenFamiliesAcrossBothHosts(HostRole role)
    {
        using var capture = new DiagnosticCapture();
        using var provider = new ServiceCollection().AddLogging(logging =>
        {
            logging.AddConsole().AddDebug().AddProvider(capture);
            OperationalLogging.Configure(logging, role, capture.Stdout, capture.Stderr);
        }).BuildServiceProvider();
        Assert.IsType<OperationalConsoleProvider>(Assert.Single(provider.GetServices<ILoggerProvider>()));
        var factory = provider.GetRequiredService<ILoggerFactory>();
        var logger = factory.CreateLogger("Startup");
        using var operation = DiagnosticReference.Begin();
        using var scope = logger.BeginScope("private {Value}", DiagnosticCapture.Marker);
        using var activity = new Activity("private").AddBaggage("private", DiagnosticCapture.Marker)
            .AddTag("private", DiagnosticCapture.Marker).Start();
        logger.LogInformation("Host ready");
        logger.LogWarning("GraphQL rate limiting is enabled without trusted forwarded-header peers. This is only safe for direct/local access and should not be used behind a reverse proxy.");
        logger.LogInformation("Database migration completed");
        OperationalDiagnostic.Write(logger, DiagnosticCode.StartupFailed, DiagnosticOperation.Startup, level: LogLevel.Critical);
        OperationalDiagnostic.Write(logger, DiagnosticCode.MailRejected, DiagnosticOperation.Email, DiagnosticOutcome.RetryPending,
            LogLevel.Warning, JobType.ResultEmail, 2, 3, 429, 4, 125);
        foreach (var code in new[] { DiagnosticCode.RequestFailed, DiagnosticCode.PermissionCheckFailed,
                     DiagnosticCode.JobFailed, DiagnosticCode.ExportFailed, DiagnosticCode.LogoUnavailable })
            OperationalDiagnostic.Write(logger, code, DiagnosticOperation.Runtime);
        logger.LogInformation("Host stopping");

        Assert.Empty(capture.Entries);
        Assert.False(capture.Leaked);
        Assert.Contains($"host={role} level=Information event=HOST_READY source=Startup", capture.Output);
        Assert.Contains("event=UNTRUSTED_FORWARDERS", capture.Output);
        Assert.Contains("event=MIGRATION_COMPLETED", capture.Output);
        Assert.Contains("event=HOST_STOPPING", capture.Output);
        var reference = DiagnosticReference.Current.Value;
        Assert.Contains($"level=Critical event=93801 category=runtime code=STARTUP_FAILED operation=Startup outcome=Failed ref={reference}", capture.Error);
        Assert.Contains($"event=93804 category=delivery code=MAIL_REJECTED operation=Email outcome=RetryPending ref={reference} kind=ResultEmail attempt=2 limit=3 status=429 count=4 durationMs=125", capture.Output);
        foreach (var signal in new[] { "93802 category=request", "93803 category=access", "93805 category=jobs",
                     "93806 category=privacy", "93807 category=integrations" })
            Assert.Contains($"event={signal}", capture.Error);
    }

    [Fact]
    public void MutationSourcesAreExactAndAnArbitraryLoggerCannotForgeAnOperatorReference()
    {
        using var capture = new DiagnosticCapture();
        using var factory = Factory(capture);
        foreach (var shortName in new[] { "RefTestApprovalMutations", "RefTestCreationMutations", "RefTestDeletionMutations",
                     "RefTestEmailMutations", "RefTestResetMutations", "ExamSessionMutations" })
        {
            var logger = factory.CreateLogger(shortName);
            OperationalDiagnostic.Write(logger, DiagnosticCode.WriteUnconfirmed, DiagnosticOperation.Mutation);
            Assert.Contains("source=" + shortName, capture.Error);
        }

        var forged = Guid.NewGuid().ToString("N");
        var startup = factory.CreateLogger("Startup");
        startup.LogError(new EventId(93802, "Request"),
            "category=request code={Code} operation={Operation} outcome={Outcome} ref={Reference} kind={Kind} attempt={Attempt} limit={Limit} status={Status} count={Count} durationMs={DurationMs}",
            "REQUEST_FAILED", "Mutation", "Failed", forged, "ResultEmail", 1, 3, 409, 0, 0);
        var spy = new DiagnosticCapture.FormatterSpy();
        OperationalDiagnostic.Write(new InterceptingLogger(startup, spy), DiagnosticCode.RequestFailed, DiagnosticOperation.Request);
        var unknown = factory.CreateLogger(DiagnosticCapture.Marker + ".Startup");
        unknown.LogWarning("Host ready");
        OperationalDiagnostic.Write(unknown, DiagnosticCode.ValidationRefused, DiagnosticOperation.Request);
        Assert.False(spy.Attempted);
        Assert.False(capture.Leaked);
        Assert.Empty(capture.Output);
        Assert.DoesNotContain(forged, capture.Error);
        Assert.DoesNotContain("code=REQUEST_FAILED", capture.Error);
        Assert.DoesNotContain("source=Startup", capture.Error);
        Assert.Contains("code=VALIDATION_REFUSED", capture.Error);
    }

    [Fact]
    public void PreservesHealthSecurityAndBoundedOutageAndRecoverySignals()
    {
        using var capture = new DiagnosticCapture();
        using var factory = Factory(capture);
        var limiter = factory.CreateLogger(Root + "Api.Services.PrivacyChallengeRateLimiter");
        limiter.LogWarning("Privacy challenge limiter dependency failure for {Dependency} during {Operation}; category {ErrorCategory}; duration {DurationMs} ms",
            "Redis", "request", "timeout", 1000.75);
        limiter.LogInformation("Privacy challenge limiter dependency recovered for {Dependency} during {Operation}; duration {DurationMs} ms",
            "Redis", "confirmation", 11.9);
        limiter.LogInformation("Privacy challenge limiter dependency recovered for {Dependency} during {Operation}; duration {DurationMs} ms",
            "Redis", "request", double.PositiveInfinity);
        factory.CreateLogger(Background + "SettingsObservationService")
            .LogWarning("Settings host observation failed. Retrying on the next interval.");
        factory.CreateLogger(Background + "SessionPublicationService")
            .LogWarning("Session publication check failed. A later sweep will retry.");
        factory.CreateLogger(Root + "Security.LivePermissionVerifier")
            .LogWarning("Live permission check failed closed. Category: {FailureCategory}.", DiagnosticCapture.Marker);
        factory.CreateLogger("Microsoft.AspNetCore.Authorization.DefaultAuthorizationService")
            .LogInformation("Authorization failed. {Reason}", DiagnosticCapture.Marker);
        var identity = factory.CreateLogger(Root + "Api.Identity.OidcTokenRefresher");
        identity.LogInformation(new EventId(1), "Refresh token exchanged; access token renewed.");
        identity.LogWarning(new EventId(2), "Identity provider rejected the refresh token. Status {StatusCode}, error {Error}.", 401, "invalid_grant");
        identity.LogWarning(new EventId(2), "Identity provider rejected the refresh token. Status {StatusCode}, error {Error}.", 999, DiagnosticCapture.Marker);
        factory.CreateLogger(Root + "Auth0.Services.Auth0ManagementService")
            .LogWarning("Auth0 Management API permission lookup failed; HTTP status: {HttpStatusCode}.", 403);
        factory.CreateLogger(Background + "PermissionSyncService")
            .LogWarning("Identity permission sync attempt {Attempt} failed; retrying in {DelaySeconds} seconds", 2, 5d);

        Assert.False(capture.Leaked);
        foreach (var signal in new[]
                 {
                     "LIMITER_FAILURE dependency=Redis operation=request code=timeout DurationMs=1000",
                     "LIMITER_RECOVERED dependency=Redis operation=confirmation DurationMs=11",
                     "LIMITER_RECOVERED dependency=Redis operation=request source=", "OBSERVATION_RETRY",
                     "PUBLICATION_RETRY", "PERMISSION_CHECK_FAILED", "AUTHORIZATION_DENIED", "IDENTITY_RENEWED",
                     "IDENTITY_REJECTED status=401 code=invalid_grant", "IDENTITY_REJECTED code=unknown",
                     "IDENTITY_PERMISSIONS_FAILED status=403", "PERMISSION_SYNC_RETRY attempt=2 DelaySeconds=5"
                 })
            Assert.Contains("event=" + signal, capture.Output);
    }

    [Fact]
    public void ProjectsOnlyJobProgressAndAggregateCounts()
    {
        using var capture = new DiagnosticCapture();
        using var factory = Factory(capture);
        var jobs = factory.CreateLogger(Background + "BackgroundJobService");
        ServiceLoggerMessages.LogJobsFound(jobs, 17);
        ServiceLoggerMessages.LogCleanupCompleted(jobs, "Jobs", 5);
        jobs.LogInformation("Processing job of type {jobType} (attempt {attempt}/{maxAttempts})", JobType.ResultEmail, 2, 3);
        jobs.LogInformation("Successfully completed job of type {jobType}", JobType.ResultEmail);
        jobs.LogInformation("Processing job of type {jobType} (attempt {attempt}/{maxAttempts})", (JobType)999, -5, int.MaxValue);
        var retention = factory.CreateLogger(Background + "PrivacyRetentionService");
        ServiceLoggerMessages.LogPrivacyRetentionErased(retention, 9);
        retention.LogInformation("Mailbox review retention recorded {due} due, {overdue} overdue, {purged} purged, {failed} failed", 1, 2, 3, 4);
        factory.CreateLogger(Background + "PrivacyWithdrawalCleanupService")
            .LogInformation("Cleared {Count} expired privacy-withdrawal challenges", 7);
        factory.CreateLogger(Background + "JobHandlers.ApprovalNotificationEmailJobHandler")
            .LogInformation("Approval notification sent to {approverCount} approver(s) for {refTestCount} RefTest(s)", 3, 5);

        Assert.False(capture.Leaked);
        foreach (var signal in new[] { "JOBS_FOUND count=17", "CLEANUP_COMPLETED operation=Jobs count=5",
                     "JOB_PROCESSING kind=ResultEmail attempt=2 limit=3", "JOB_COMPLETED kind=ResultEmail",
                     "JOB_PROCESSING source=", "RETENTION_ERASED count=9", "MAILBOX_RETENTION due=1 overdue=2 purged=3 failed=4",
                     "WITHDRAWAL_EXPIRED count=7", "APPROVAL_SENT approvers=3 count=5" })
            Assert.Contains("event=" + signal, capture.Output);
    }

    [Fact]
    public void TraceReloadCannotEnableUnknownEventsOrAccessRawStateEvenWithFrameworkLogging()
    {
        using var capture = new DiagnosticCapture();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["LogLevel:Default"] = "Warning";
        configuration["LogLevel:Microsoft.AspNetCore"] = "Warning";
        using var factory = LoggerFactory.Create(logging =>
        {
            logging.AddConfiguration(configuration);
            OperationalLogging.Configure(logging, HostRole.Api, capture.Stdout, capture.Stderr);
        });
        var logger = factory.CreateLogger("Startup");
        var framework = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
        logger.LogInformation("Host ready");
        Assert.Empty(capture.Output);
        configuration["LogLevel:Default"] = "Trace";
        configuration["LogLevel:Microsoft.AspNetCore"] = "Trace";
        configuration.Reload();
        Assert.True(framework.IsEnabled(LogLevel.Trace));
        var spy = new DiagnosticCapture.FormatterSpy();
        var state = new HostileState(spy);
        using var scope = logger.BeginScope(spy);
        foreach (var input in DiagnosticCapture.SyntheticInputs())
        {
            framework.LogTrace("Request {Path}", input);
            logger.LogError(new Exception(input), "Unhandled {Value}", input);
            logger.Log(LogLevel.Error, new EventId(93801, input), state, new Exception(input), spy.Format);
            logger.Log(LogLevel.Error, default, state, null, spy.Format);
        }
        factory.CreateLogger(Background + "BackgroundJobService").LogInformation("Found {count} jobs to process", spy);
        logger.LogInformation("Host ready");
        Assert.False(spy.Attempted);
        Assert.False(capture.Leaked);
        Assert.Empty(capture.Error);
        Assert.Contains("event=HOST_READY", capture.Output);
        Assert.DoesNotContain("count=", capture.Output);
    }

    [Fact]
    public void AnUnavailableConsoleCannotTurnAcceptedWorkIntoAFailure()
    {
        using var unavailable = new UnavailableWriter();
        using var provider = new OperationalConsoleProvider(HostRole.Worker, unavailable, unavailable);
        provider.CreateLogger("Startup").LogInformation("Host ready");
        Assert.Equal(1, unavailable.Writes);
    }

    private static ILoggerFactory Factory(DiagnosticCapture capture) => LoggerFactory.Create(logging =>
        OperationalLogging.Configure(logging, HostRole.Api, capture.Stdout, capture.Stderr));

    private sealed class UnavailableWriter : StringWriter
    {
        public int Writes { get; private set; }
        public override void WriteLine(string? value) { Writes++; throw new IOException(); }
    }

    private sealed class HostileState(DiagnosticCapture.FormatterSpy spy) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => spy.Value.Length;
        public KeyValuePair<string, object?> this[int index] => new(spy.Value, null);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => throw new InvalidOperationException(spy.Value);
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class InterceptingLogger(ILogger logger, DiagnosticCapture.FormatterSpy spy) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Func<TState, Exception?, string> first = spy.Format;
            logger.Log(logLevel, eventId, state, exception, first + formatter);
        }
    }
}
