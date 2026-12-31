using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Email;

/// <summary>
/// RefTest email mutations (send invitations, results, and reports)
/// </summary>
[MutationType]
public static partial class RefTestEmailMutations
{
    /// <summary>
    /// Request a new invitation. Each accepted request replaces the previous link and
    /// respects any planned dispatch time.
    /// </summary>
    /// <param name="input">The input containing the IDs of the RefTests to send invitations for.</param>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <param name="jobEnqueueService">Service for enqueuing job notifications.</param>
    /// <param name="loggerFactory">The logger factory for creating loggers.</param>
    /// <param name="httpContextAccessor">The HTTP context accessor for accessing the current HTTP context.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="timeProvider">Server clock used to check the start deadline.</param>
    /// <param name="expiration">Validity for legacy attempts without a stored cutoff.</param>
    /// <param name="features">Installation-wide admission and delivery restrictions.</param>
    /// <returns></returns>
    [Authorize(Policy = "live:" + Permissions.RefTests.SendInvitations)]
    public static async Task<SendInvitationsResult> SendInvitationsAsync(
        SendInvitationsInput input,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        [Service] ILoggerFactory loggerFactory,
        [Service] IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] RefTestExpirationConfiguration? expiration = null,
        [Service] FeatureAccess? features = null)
    {
        // Every manual invitation invalidates the old link, so a safe replacement must be possible.
        await MutationErrorHandling.RequireFeaturesAsync(features, input.Ids.Count, cancellationToken,
            SettingId.FeatureRequestInvitations, SettingId.FeatureDispatchInvitations);
        var logger = loggerFactory.CreateLogger("RefTestEmailMutations");
        var correlationId = MutationErrorHandling.GetCorrelationId(httpContextAccessor);

        var outcome = await RefTestEmailHandler.SendInvitationsAsync(
            input.Ids, new EfRefTestUnitOfWork(context, jobEnqueueService), cancellationToken, timeProvider, expiration);

        var result = new SendInvitationsResult
        {
            TotalRequested = input.Ids.Count,
            SuccessfullySent = outcome.Sent.Count,
            Failed = outcome.Failures.Count,
            SentRefTests = [.. outcome.Sent.Select(refTest => refTest.ToDto())],
            Errors = []
        };

        // Failures are reported per RefTest and never fail the whole operation.
        foreach (var failure in outcome.Failures)
        {
            MutationErrorHandling.LogMutationFailure(
                logger, failure.Exception, nameof(SendInvitationsAsync), correlationId, failure.RefTestId);
            result.Errors.Add(new SendInvitationError
            {
                RefTestId = failure.RefTestId,
                User = ToUser(failure.Participant),
                ErrorCode = MutationErrorHandling.GetErrorCode(failure.Exception),
                ErrorMessage = failure.Exception is RefTestExpiredException
                    ? MutationErrorHandling.GetUserSafeMessage(failure.Exception)
                    : "Failed to send invitation email."
            });
        }

        return result;
    }

    /// <summary>
    /// Send RefTest results emails
    /// </summary>
    /// <param name="input">The input containing the IDs of the RefTests to send results for.</param>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <param name="jobEnqueueService">Service for enqueuing job notifications.</param>
    /// <param name="loggerFactory">The logger factory for creating loggers.</param>
    /// <param name="httpContextAccessor">The HTTP context accessor for accessing the current HTTP context.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="features">Live feature restrictions for this staff operation.</param>
    /// <returns></returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    [Authorize(Policy = "live:" + Permissions.RefTests.SendResults)]
    public static async Task<SendResultsResult> SendResultsAsync(
        SendResultsInput input,
        RefTestManagementContext context,
        [Service] IJobEnqueueService jobEnqueueService,
        [Service] ILoggerFactory loggerFactory,
        [Service] IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Service] TimeProvider? clock = null,
        [Service] FeatureAccess? features = null)
    {
        await MutationErrorHandling.RequireFeaturesAsync(features, input.Ids.Count, cancellationToken,
            SettingId.FeatureRequestResults);
        var logger = loggerFactory.CreateLogger("RefTestEmailMutations");
        var correlationId = MutationErrorHandling.GetCorrelationId(httpContextAccessor);

        var outcome = await RefTestEmailHandler.SendResultsAsync(
            input.Ids, new EfRefTestUnitOfWork(context, jobEnqueueService, clock), cancellationToken, input.RequestId, clock);

        var result = new SendResultsResult
        {
            TotalRequested = input.Ids.Count,
            SuccessfullySent = outcome.Sent.Count,
            Failed = outcome.Failures.Count,
            SentRefTests = [.. outcome.Sent.Select(refTest => refTest.ToDto())],
            Errors = []
        };

        // Failures are reported per RefTest and never fail the whole operation.
        foreach (var failure in outcome.Failures)
        {
            MutationErrorHandling.LogMutationFailure(
                logger, failure.Exception, nameof(SendResultsAsync), correlationId, failure.RefTestId);
            result.Errors.Add(new SendResultError
            {
                RefTestId = failure.RefTestId,
                User = ToUser(failure.Participant),
                ErrorCode = failure.Exception is ResultWithheldException ? "REFTEST_RESULT_HELD" : "REFTEST_SEND_FAILED",
                ErrorMessage = failure.Exception is ResultWithheldException
                    ? "Publish the score before sending results." : "Failed to send result email."
            });
        }

        return result;
    }

    /// <summary>
    /// Send RefTest report email
    /// </summary>
    /// <param name="input">The input containing the IDs of the RefTests to send the report for.</param>
    /// <param name="reportDataSource">Loads eligible attempts and their recorded grades.</param>
    /// <param name="reportEmailJobQueue">Queues the captured report for delivery.</param>
    /// <param name="reportConfig">The configuration for the report email.</param>
    /// <param name="loggerFactory">The logger factory for creating loggers.</param>
    /// <param name="httpContextAccessor">The HTTP context accessor for accessing the current HTTP context.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="features">Live feature restrictions for this staff operation.</param>
    /// <returns></returns>
    [Authorize(Policy = "live:" + Permissions.RefTests.SendReport)]
    public static async Task<SendReportResult> SendReportAsync(
        SendReportInput input,
        [Service] IRefTestReportDataSource reportDataSource,
        [Service] IReportEmailJobQueue reportEmailJobQueue,
        [Service] ReportConfiguration reportConfig,
        [Service] ILoggerFactory loggerFactory,
        [Service] IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null,
        [Service] FeatureAccess? features = null)
    {
        // A report selection is one request regardless of the number of rows.
        var settings = await MutationErrorHandling.RequireFeaturesAsync(features, 1, cancellationToken,
            SettingId.FeatureRequestReports);
        var logger = loggerFactory.CreateLogger("RefTestEmailMutations");
        var correlationId = MutationErrorHandling.GetCorrelationId(httpContextAccessor);
        var outcome = await new SendRefTestReportHandler(
                reportDataSource,
                reportEmailJobQueue,
                reportConfig,
                timeProvider ?? TimeProvider.System,
                settings)
            .HandleAsync(input.Ids, cancellationToken, input.ExpectedFormats);

        if (outcome.Failure == SendRefTestReportFailure.EnqueueFailed)
        {
            var exception = outcome.Exception
                ?? throw new InvalidOperationException("Report enqueue failure did not include its exception.");
            MutationErrorHandling.LogMutationFailure(
                logger,
                exception,
                nameof(SendReportAsync),
                correlationId);
        }

        return outcome.Failure switch
        {
            SendRefTestReportFailure.FormatsStale => new SendReportResult
            {
                Success = false,
                ErrorCode = "REPORT_FORMATS_STALE",
                Message = "The available attachments have changed. Review the formats and request a new report."
            },
            SendRefTestReportFailure.NoRefTests => new SendReportResult
            {
                Success = false,
                Message = "No RefTests found with the provided IDs",
                RefTestCount = 0
            },
            SendRefTestReportFailure.Withheld => new SendReportResult
            {
                Success = false,
                ErrorCode = "REFTEST_REPORT_HELD",
                Message = "Check your selection and publish all completed scores before sending a report.",
                RefTestCount = outcome.RefTestCount
            },
            SendRefTestReportFailure.NoRecipients => new SendReportResult
            {
                Success = false,
                Message = "No recipient emails configured",
                RefTestCount = outcome.RefTestCount
            },
            SendRefTestReportFailure.EnqueueFailed => new SendReportResult
            {
                Success = false,
                Message = "Failed to enqueue report job. Please try again later.",
                RefTestCount = outcome.RefTestCount
            },
            SendRefTestReportFailure.None => new SendReportResult
            {
                Success = true,
                Message = $"Report job successfully enqueued for {outcome.RecipientCount} recipient(s)",
                RefTestCount = outcome.RefTestCount
            },
            _ => throw new InvalidOperationException($"Unhandled report request outcome '{outcome.Failure}'.")
        };
    }

    private static User? ToUser(RefTestParticipant? participant) =>
        participant is null ? null : new User(participant.FirstName, participant.LastName, participant.Email);
}
