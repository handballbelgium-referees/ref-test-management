using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Builds and sends the verified participant's export from current RefTest and retained audit
/// data. The durable payload contains only the confirmed request ID; PDF bytes remain in memory.
/// </summary>
public sealed class PersonalDataExportDeliveryEmailJobHandler(
    RefTestManagementContext context,
    IPersonalDataExportPdfService pdfService,
    IEmailService emailService,
    BackgroundJobConfiguration jobConfiguration,
    RefTestExpirationConfiguration expiration,
    ILogger<PersonalDataExportDeliveryEmailJobHandler> logger) : IJobHandler
{
    private const int AuditStreamBatchSize = 500;
    internal const string FollowUpEvent = "PersonalDataExportFollowUpRequired";

    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<PersonalDataExportDeliveryEmailPayload>(job, logger);
        var request = await context.PersonalDataExportRequests
            .SingleOrDefaultAsync(candidate => candidate.Id == payload.RequestId, cancellationToken);

        // A duplicate job, an erased request, or an unverified request has nothing safe to send.
        if (request is null || request.VerifiedAt is null || string.IsNullOrEmpty(request.Email))
            return;

        var now = DateTime.UtcNow;
        var leaseDuration = TimeSpan.FromMinutes(Math.Max(1, jobConfiguration.LockDurationMinutes));
        if (!request.TryStartPersonalDataExportDelivery(now, leaseDuration, job.Attempts > 0))
            return;

        try
        {
            await context.SaveChangesWithRetryAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent delivery job or erasure won the request's optimistic-concurrency
            // claim. It owns the outcome; this duplicate must not send.
            return;
        }

        var recipientEmail = request.Email;
        IReadOnlyList<EmailAttachment> attachments;

        try
        {
            var snapshot = await LoadCurrentRefTestsAsync(recipientEmail, cancellationToken);
            var refTests = snapshot.Select(row => row.Record).ToList();
            if (refTests.Count == 0)
            {
                await RecordFailureAsync(
                    request,
                    PersonalDataExportDeliveryFailureCode.NoCurrentRecords,
                    isTerminal: true,
                    cancellationToken);
                throw new JobPayloadException("No current RefTest records are available for this export.");
            }

            var document = await LoadDocumentAsync(
                refTests,
                recipientEmail,
                cancellationToken);

            attachments = await pdfService.GenerateAttachmentsAsync(document);

            if (document.RefTests.Any(record => record.RequiresPrivacyFollowUp))
                await FlagForFollowUpAsync(request.Id, cancellationToken);

            // Recheck the request and all fields after preparing the provider payload.
            // No transaction or row lock spans the network call.
            var wasSent = await emailService.SendPersonalDataExportAsync(
                recipientEmail,
                attachments,
                async finalCheckCancellationToken =>
                {
                    var requestIsValid = await context.PersonalDataExportRequests
                        .AsNoTracking()
                        .AnyAsync(
                            candidate => candidate.Id == payload.RequestId
                                         && candidate.VerifiedAt != null
                                         && candidate.DeliveryAttemptCount == request.DeliveryAttemptCount
                                         && candidate.Email == recipientEmail,
                            finalCheckCancellationToken);
                    if (!requestIsValid)
                        return false;

                    var current = await LoadCurrentRefTestsAsync(recipientEmail, finalCheckCancellationToken);
                    if (snapshot.Select(row => row.Record.Id).Except(current.Select(row => row.Record.Id)).Any())
                        return false;

                    // A reset or release may preserve ownership. Rebuild the document on retry
                    // if the completion, permitted content, consent or any exported field changed.
                    if (!snapshot.SequenceEqual(current))
                        throw new PersonalDataExportDeliveryException();
                    var refreshed = await LoadDocumentAsync(current.Select(row => row.Record).ToList(),
                        recipientEmail, finalCheckCancellationToken);
                    if (!document.RefTests.SequenceEqual(refreshed.RefTests) ||
                        !document.AuditEvents.SequenceEqual(refreshed.AuditEvents))
                        throw new PersonalDataExportDeliveryException();
                    return true;
                },
                cancellationToken);
            if (!wasSent)
                return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Leave the request lease in place. The queue's expired lock lets a reclaimed job
            // take over after a worker is stopped mid-delivery.
            throw;
        }
        catch (PersonalDataExportSizeLimitException)
        {
            await RecordFailureAsync(
                request,
                PersonalDataExportDeliveryFailureCode.SizeLimitExceeded,
                isTerminal: true,
                cancellationToken);
            throw new JobPayloadException("The personal-data export exceeds the email provider's size limits.");
        }
        catch (JobPayloadException)
        {
            throw;
        }
        catch (Exception)
        {
            // Provider and rendering exceptions can contain message content. The job queue stores
            // exception messages, so only this fixed, non-sensitive text crosses the boundary.
            var isTerminal = request.DeliveryAttemptCount >= Math.Max(1, jobConfiguration.MaxAttempts);
            await RecordFailureAsync(
                request,
                PersonalDataExportDeliveryFailureCode.DeliveryFailed,
                isTerminal,
                cancellationToken);

            if (isTerminal)
                throw new JobPayloadException("Personal-data export delivery failed after all retry attempts.");

            throw new PersonalDataExportDeliveryException();
        }

        if (request.MarkPersonalDataExportDelivered(DateTime.UtcNow, attachments.Count))
            await context.SaveChangesWithRetryAsync(cancellationToken);
    }

    private sealed record ExportRow(PersonalDataExportRefTestData Record, Guid? CompletionId, Guid? PublicationKey);

    private async Task<List<ExportRow>> LoadCurrentRefTestsAsync(
        string recipientEmail,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = recipientEmail.Trim().ToUpperInvariant();
        var sessions = from entry in context.ExamSessionEntries
                       join session in context.ExamSessions on entry.SessionId equals session.Id
                       where entry.Disposition == ExamEntryDisposition.Active && entry.Failure == null
                       select new { entry.Id, session.PublicationCycle, session.PublicationClosedAtUtc };
        var matches = await context.RefTests
            .AsNoTracking()
            .Where(refTest => !refTest.IsAnonymized && refTest.Email.ToUpper() == normalizedEmail)
            // Creator identity is staff data; rejection text is free-form and may mention unrelated people.
            // Invitation tokens and anonymization metadata are intentionally not selected either.
            .LeftJoin(sessions, refTest => refTest.ExamSessionEntryId, entry => (Guid?)entry.Id, (refTest, entry) => new
            {
                refTest.Id,
                refTest.FirstName,
                refTest.LastName,
                refTest.Email,
                refTest.NumberOfQuestions,
                refTest.MaxTimeInMinutes,
                refTest.CreatedAt,
                refTest.StartedAt,
                refTest.CompletedAt,
                refTest.ExpiredAt,
                refTest.QuestionScore,
                refTest.AnswerScore,
                refTest.AnswerTotal,
                refTest.Percentage,
                refTest.Status,
                refTest.Passed,
                refTest.ScoringPolicy,
                refTest.CompletionId,
                refTest.ExamSessionEntryId,
                refTest.PublicationKey,
                refTest.PublicationPolicy,
                refTest.ScorePublishedAtUtc,
                refTest.ScorePublicationTrigger,
                refTest.ScorePublicationCycle,
                refTest.ReviewPublishedAtUtc,
                refTest.ReviewPublicationTrigger,
                refTest.ReviewPublicationCycle,
                Cycle = (long?)entry!.PublicationCycle,
                ClosedAt = entry!.PublicationClosedAtUtc,
                refTest.Language,
                refTest.PrivacyNoticeVersion,
                refTest.PrivacyNoticeAcceptedAt,
                refTest.ScheduledAt,
                refTest.StartBeforeUtc,
                refTest.ScheduleTimeZoneId
            })
            .OrderBy(refTest => refTest.CreatedAt)
            .ThenBy(refTest => refTest.Id)
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        return matches.Select(row =>
        {
            // Reconstruct only the release evidence. No invitation material or answer identifiers
            // need to enter the export pipeline to decide which fields are available.
            var key = row.PublicationKey.GetValueOrDefault();
            var state = new PublicationState(key,
                Stamp(row.ScorePublishedAtUtc, row.ScorePublicationTrigger, row.ScorePublicationCycle),
                Stamp(row.ReviewPublishedAtUtc, row.ReviewPublicationTrigger, row.ReviewPublicationCycle));
            var eligible = row.Status == RefTestStatus.Completed && row.CompletedAt.HasValue &&
                row.PrivacyNoticeAcceptedAt.HasValue && row.ExamSessionEntryId.HasValue == row.Cycle.HasValue &&
                (row.CompletionId.HasValue || row.ScorePublicationTrigger == PublicationTrigger.Adoption);
            var content = PublicationDecision.ReadContent(row.PublicationPolicy, state, row.CompletionId ?? key,
                eligible, row.Cycle, row.ClosedAt <= now, now);
            var showScore = content is PublicationContent.Score or PublicationContent.FullReview;
            var record = new PersonalDataExportRefTestData(
                row.Id, row.FirstName, row.LastName, row.Email, row.NumberOfQuestions, row.MaxTimeInMinutes,
                row.CreatedAt, row.StartedAt, row.CompletedAt, row.ExpiredAt,
                showScore ? row.QuestionScore : null, showScore ? row.AnswerScore : null,
                showScore ? row.AnswerTotal : null, showScore ? row.Percentage : null,
                row.Language, row.PrivacyNoticeVersion, row.PrivacyNoticeAcceptedAt,
                RefTestWindow.From(row.CreatedAt, row.ScheduledAt, row.StartBeforeUtc,
                    row.ScheduleTimeZoneId, expiration.ExpirationIfNotStarted),
                showScore ? ScoringResults.Verify(true, row.Percentage, row.ScoringPolicy,
                    row.Passed, row.CompletionId, row.AnswerScore, row.AnswerTotal) : ScoringOutcome.Ungraded,
                showScore ? row.ScoringPolicy?.Rules.PassingPercentage : null, content);
            return new ExportRow(record, row.CompletionId, row.PublicationKey);
        }).ToList();
    }

    private static PublicationStamp? Stamp(DateTime? atUtc, PublicationTrigger? trigger, long? cycle) =>
        atUtc == null && trigger == null && cycle == null ? null : new(atUtc ?? default, trigger ?? default, cycle);

    private async Task FlagForFollowUpAsync(Guid requestId, CancellationToken cancellationToken)
    {
        // Flag once on the verified request stream before handoff. A provider retry or unknown
        // outcome must not hide a withholding decision or enqueue another delivery.
        var streamId = requestId.ToString();
        var history = context.AuditEvents.Where(e => e.StreamId == streamId);
        var version = await history.MaxAsync(e => (long?)e.Version, cancellationToken) ?? 0;
        if (await history.AnyAsync(e => e.Type == FollowUpEvent, cancellationToken))
            return;

        var flag = new AuditEvent
        {
            StreamId = streamId,
            Version = version + 1,
            Type = FollowUpEvent,
            ActorName = "System",
            Data = """{"followUpRequired":true}"""
        };
        context.AuditEvents.Add(flag);
        try
        {
            await context.SaveChangesWithRetryAsync(cancellationToken);
        }
        catch
        {
            context.Entry(flag).State = EntityState.Detached;
            throw;
        }
    }

    private async Task<PersonalDataExportDocumentData> LoadDocumentAsync(
        IReadOnlyList<PersonalDataExportRefTestData> refTests,
        string recipientEmail,
        CancellationToken cancellationToken)
    {
        var streamIds = refTests.Select(refTest => refTest.Id.ToString()).ToArray();
        var retainedEvents = new List<AuditEvent>();

        // Keep each IN-list below common provider parameter limits without excluding any matched
        // stream. No archive predicate is applied: archived rows are still retained audit data.
        foreach (var streamIdBatch in streamIds.Chunk(AuditStreamBatchSize))
        {
            var batch = await context.AuditEvents
                .AsNoTracking()
                .Where(auditEvent => streamIdBatch.Contains(auditEvent.StreamId))
                .OrderBy(auditEvent => auditEvent.SeqId)
                .ToListAsync(cancellationToken);
            retainedEvents.AddRange(batch);
        }

        return PersonalDataExportAuditSanitizer.ForExport(retainedEvents, recipientEmail, refTests);
    }

    private async Task RecordFailureAsync(
        PersonalDataExportRequest request,
        PersonalDataExportDeliveryFailureCode failureCode,
        bool isTerminal,
        CancellationToken cancellationToken)
    {
        if (request.MarkPersonalDataExportDeliveryFailed(
                DateTime.UtcNow,
                failureCode,
                isTerminal))
            await context.SaveChangesWithRetryAsync(cancellationToken);
    }
}

/// <summary>A retryable export-email failure with no recipient or message data in its text.</summary>
public sealed class PersonalDataExportDeliveryException()
    : Exception("Personal-data export delivery failed.");
