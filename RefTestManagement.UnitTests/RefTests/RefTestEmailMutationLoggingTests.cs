using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Email;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class RefTestEmailMutationLoggingTests
{
    [Fact]
    public async Task SendInvitationsAsync_MasksEmailAddressesBeforeLoggingJobFailures()
    {
        var (database, titleId) = await SeedTitleAsync();
        using var _ = database;
        var refTestId = await SeedPendingRefTestAsync(database, titleId);

        using var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = CreateLoggerFactory(loggerProvider);

        await using var context = database.CreateContext();
        var result = await RefTestEmailMutations.SendInvitationsAsync(
            new SendInvitationsInput([refTestId]),
            context,
            ThrowingJobEnqueueService.ForInvitation(new InvalidOperationException("SMTP rejected john.doe@example.com")),
            loggerFactory,
            HttpContextAccessorWith("trace-invite"),
            TestContext.Current.CancellationToken, features: FeatureCreationTests.Access());

        Assert.Equal(1, result.Failed);
        Assert.Single(result.Errors);
        AssertLoggedFailure(loggerProvider, "trace-invite", "SendInvitationsAsync");
    }

    [Fact]
    public async Task SendResultsAsync_MasksEmailAddressesBeforeLoggingJobFailures()
    {
        var (database, titleId) = await SeedTitleAsync();
        using var _ = database;
        var refTestId = await SeedCompletedRefTestAsync(database, titleId);

        using var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = CreateLoggerFactory(loggerProvider);

        await using var context = database.CreateContext();
        var result = await RefTestEmailMutations.SendResultsAsync(
            new SendResultsInput([refTestId]),
            context,
            ThrowingJobEnqueueService.ForResult(new InvalidOperationException("SMTP rejected john.doe@example.com")),
            loggerFactory,
            HttpContextAccessorWith("trace-result"),
            TestContext.Current.CancellationToken, features: FeatureCreationTests.Access());

        Assert.Equal(1, result.Failed);
        Assert.Single(result.Errors);
        AssertLoggedFailure(loggerProvider, "trace-result", "SendResultsAsync");
    }

    [Fact]
    public async Task SendReportAsync_StaleReviewRequestsFreshConfirmationWithoutQueueingOrLogging()
    {
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        using var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = CreateLoggerFactory(loggerProvider);
        var result = await RefTestEmailMutations.SendReportAsync(
            new SendReportInput([Guid.NewGuid()], ["PDF"]),
            new RefTestReportDataSource(context),
            new ThrowingReportEmailJobQueue(new InvalidOperationException("Unexpected queue call")),
            new ReportConfiguration { RecipientEmails = ["staff@example.invalid"] },
            loggerFactory,
            HttpContextAccessorWith("trace-report"),
            TestContext.Current.CancellationToken, features: FeatureCreationTests.Access());

        Assert.False(result.Success);
        Assert.Equal("REPORT_FORMATS_STALE", result.ErrorCode);
        Assert.Contains("request a new report", result.Message);
        Assert.Equal(0, result.RefTestCount);
        Assert.Empty(loggerProvider.Exceptions);
        Assert.Empty(loggerProvider.Messages);
    }

    [Fact]
    public async Task SendReportAsync_MasksEmailAddressesBeforeLoggingJobFailures()
    {
        var (database, titleId) = await SeedTitleAsync();
        using var _ = database;
        var refTestId = await SeedCompletedRefTestAsync(database, titleId);

        using var loggerProvider = new CapturingLoggerProvider();
        using var loggerFactory = CreateLoggerFactory(loggerProvider);

        await using var context = database.CreateContext();
        var result = await RefTestEmailMutations.SendReportAsync(
            new SendReportInput([refTestId]),
            new RefTestReportDataSource(context),
            new ThrowingReportEmailJobQueue(
                new InvalidOperationException("SMTP rejected john.doe@example.com")),
            new ReportConfiguration { RecipientEmails = ["staff@example.org"] },
            loggerFactory,
            HttpContextAccessorWith("trace-report"),
            TestContext.Current.CancellationToken, features: FeatureCreationTests.Access());

        Assert.False(result.Success);
        Assert.Equal("Failed to enqueue report job. Please try again later.", result.Message);
        AssertLoggedFailure(loggerProvider, "trace-report", "SendReportAsync");
    }

    private sealed class ThrowingReportEmailJobQueue(Exception exception) : IReportEmailJobQueue
    {
        public Task EnqueueAsync(ReportEmailPayload payload, CancellationToken cancellationToken) =>
            Task.FromException(exception);
    }

    private static IHttpContextAccessor HttpContextAccessorWith(string traceIdentifier) =>
        new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                TraceIdentifier = traceIdentifier
            }
        };

    private static ILoggerFactory CreateLoggerFactory(CapturingLoggerProvider provider) =>
        LoggerFactory.Create(builder =>
            builder
                .AddProvider(provider)
                .SetMinimumLevel(LogLevel.Trace));

    private static void AssertLoggedFailure(
        CapturingLoggerProvider provider,
        string expectedCorrelationId,
        string expectedOperationName)
    {
        var loggedException = Assert.Single(provider.Exceptions);
        Assert.NotNull(loggedException);
        Assert.DoesNotContain("john.doe@example.com", loggedException.ToString(), StringComparison.Ordinal);
        Assert.Contains("j***@example.com", loggedException.ToString(), StringComparison.Ordinal);

        var message = Assert.Single(provider.Messages);
        Assert.Contains(expectedCorrelationId, message, StringComparison.Ordinal);
        Assert.Contains(expectedOperationName, message, StringComparison.Ordinal);
    }

    private static async Task<(SqliteTestDatabase Database, Guid TitleId)> SeedTitleAsync()
    {
        var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        context.RefTestTitles.Add(RefTestTitle.Create("Season 2026"));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (database, await context.RefTestTitles.Select(t => t.Id).SingleAsync(TestContext.Current.CancellationToken));
    }

    private static RefTest NewRefTest(Guid titleId) =>
        RefTest.Create(
            titleId: titleId,
            firstName: "Ada",
            lastName: "Lovelace",
            email: "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false,
            sendResultsAutomatically: false,
            requiresApproval: false);

    private static async Task<Guid> SeedPendingRefTestAsync(SqliteTestDatabase database, Guid titleId)
    {
        await using var context = database.CreateContext();
        var refTest = NewRefTest(titleId);
        context.RefTests.Add(refTest);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return refTest.Id;
    }

    private static async Task<Guid> SeedCompletedRefTestAsync(SqliteTestDatabase database, Guid titleId)
    {
        await using var context = database.CreateContext();
        var refTest = NewRefTest(titleId);
        refTest.AcceptPrivacyNotice("v1.0");
        refTest.Start("v1.0");
        refTest.Complete(
            questionScore: 8,
            answerScore: 8,
            answerTotal: 10,
            percentage: 80,
            selectedAnswerIds: ["a1"],
            wrongQuestionIds: ["q2"],
            wrongAnswerIds: ["a2"],
            language: "en",
            source: RefTestCompletionSource.Participant);
        var cutover = DateTime.UtcNow;
        refTest.AdoptPublication(new(new(PublicationMode.Immediate, PublicationMode.Manual), false,
            PublicationOrigin.Upgrade, cutover, 1), new(Guid.NewGuid(), new(cutover, PublicationTrigger.Adoption, null)), false);
        context.RefTests.Add(refTest);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return refTest.Id;
    }

    private sealed class ThrowingJobEnqueueService : IJobEnqueueService
    {
        private readonly Exception? _invitationException;
        private readonly Exception? _resultException;
        private readonly Exception? _reportException;

        private ThrowingJobEnqueueService(Exception? invitationException, Exception? resultException, Exception? reportException)
        {
            _invitationException = invitationException;
            _resultException = resultException;
            _reportException = reportException;
        }

        public static ThrowingJobEnqueueService ForInvitation(Exception exception) =>
            new(exception, null, null);

        public static ThrowingJobEnqueueService ForResult(Exception exception) =>
            new(null, exception, null);

        public static ThrowingJobEnqueueService ForReport(Exception exception) =>
            new(null, null, exception);

        public Task EnqueueInvitationEmailAsync(
            RefTest refTest,
            DateTime? executeAfter = null,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            InvitationIntent intent = InvitationIntent.Automatic,
            CancellationToken cancellationToken = default) =>
            Task.FromException(_invitationException ?? new NotSupportedException());

        public Task EnqueueResultEmailAsync(
            ResultEmailPayload payload,
            DateTime? executeAfter = null,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException(_resultException ?? new NotSupportedException());

        public Task EnqueueReportEmailAsync(
            ReportEmailPayload payload,
            DateTime? executeAfter = null,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException(_reportException ?? new NotSupportedException());

        public Task EnqueueRefTestExpirationAsync(
            RefTestExpirationPayload payload,
            DateTime? executeAfter = null,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EnqueueApprovalNotificationAsync(
            ApprovalNotificationEmailPayload payload,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EnqueueApprovalDecisionEmailAsync(
            ApprovalDecisionEmailPayload payload,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EnqueuePersonalDataExportChallengeEmailAsync(
            PersonalDataExportChallengeEmailPayload payload,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EnqueuePersonalDataExportDeliveryEmailAsync(
            PersonalDataExportDeliveryEmailPayload payload,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EnqueuePrivacyWithdrawalChallengeEmailAsync(
            PrivacyWithdrawalChallengeEmailPayload payload,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Guid> EnqueuePrivacyWithdrawalBatchAsync(
            PrivacyWithdrawalBatchPayload payload,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CancelPendingJobsForRefTestAsync(
            Guid refTestId,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CancelPendingResultEmailsAsync(
            Guid refTestId,
            bool saveChanges = true,
            IJobPersistenceContext? unitOfWorkContext = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<Exception?> Exceptions { get; } = [];
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                provider.Exceptions.Add(exception);
                provider.Messages.Add(formatter(state, exception));
            }
        }
    }
}
