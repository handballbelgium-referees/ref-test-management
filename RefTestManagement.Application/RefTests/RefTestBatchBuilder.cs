using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Retain the original index across both build and staging failures, even for identical participants.</summary>
internal sealed class PreparedRefTestBatch
{
    internal List<(int Index, RefTest Attempt)> Created { get; } = [];
    internal List<(int Index, CreateRefTestsFailure Failure)> Failures { get; } = [];

    /// <summary>Call only after the owner has committed both the tests and their outbox jobs.</summary>
    internal async Task PublishAsync(
        IRefTestSubscriptionService subscriptions, string? title, CancellationToken cancellationToken,
        bool fromGroups = false)
    {
        try
        {
            foreach (var (_, test) in Created)
                await subscriptions.PublishRefTestCreatedAsync(
                    test.Id, test.FullName, test.Email, test.TitleId, title,
                    test.InvitationSentAt.HasValue, test.ResultsSentAt.HasValue,
                    test.SendInvitationsAutomatically, test.SendResultsAutomatically,
                    test.Status, test.NumberOfQuestions, test.MaxTimeInMinutes,
                    test.FirstName, test.LastName, test.CreatedAt, test.ScheduledAt, cancellationToken);
        }
        catch (Exception) when (fromGroups && !cancellationToken.IsCancellationRequested)
        {
            // A notifier can throw a settings or policy error after the commit. It must never
            // surface as a pre-write refusal that invites a second standalone submission.
            throw new InvalidOperationException("The committed creation could not be announced.");
        }
    }
}

/// <summary>Prepare a batch without saving, sending email or publishing any events.</summary>
internal sealed class RefTestBatchBuilder(IIhfRulesQuestionsService questionsService)
{
    /// <summary>Use the validated fixed draw or resolve a random shared draw once, only on creation.</summary>
    internal async Task<IReadOnlyList<string>> ResolveSharedQuestionIdsAsync(
        CreateRefTestsCommand command, FixedQuestionSelection? fixedDraw, CancellationToken cancellationToken)
    {
        if (fixedDraw is not null) return fixedDraw.Ids;

        if (!command.RandomQuestionsForEachUser)
            return await questionsService.GetRandomQuestionIdsAsync(command.NumberOfQuestions, cancellationToken);

        return [];
    }

    internal async Task<PreparedRefTestBatch> PrepareAsync(
        CreateRefTestsCommand command,
        IReadOnlyList<string> sharedQuestionIds,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        RefTestSchedule schedule,
        DateTime nowUtc,
        ScoringPolicy policy,
        PublicationPolicy publication,
        bool validateIndividualDraw = false,
        bool notifyApprovers = false)
    {
        var batch = new PreparedRefTestBatch();
        for (var index = 0; index < command.Participants.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var participant = command.Participants[index];
            try
            {
                var ids = command.RandomQuestionsForEachUser
                    ? await questionsService.GetRandomQuestionIdsAsync(command.NumberOfQuestions, cancellationToken)
                    : sharedQuestionIds;
                if (validateIndividualDraw && command.RandomQuestionsForEachUser)
                    ValidateDraw(ids, command.NumberOfQuestions);

                var test = RefTest.Create(
                    command.TitleId, participant.FirstName, participant.LastName, participant.Email,
                    command.NumberOfQuestions, command.MaxTimeInMinutes, ids,
                    command.SendAutomatedInvitations, command.SendAutomatedResults,
                    requiresApproval: command.RequiresApproval, schedule: schedule,
                    creatorName: command.CreatorName, creatorEmail: command.CreatorEmail, now: nowUtc, scoringPolicy: policy);
                // Session membership is established only after staging succeeds for this row.
                if (!publication.InSession)
                    test.FreezePublication(publication);
                batch.Created.Add((index, test));
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                batch.Failures.Add((index, new(participant, CreateRefTestsFailureStage.Build, ex)));
            }
        }

        if (batch.Created.Count == 0)
            return batch;

        if (command.RequiresApproval)
        {
            // A disabled notice never bypasses approval or falls through to the invitation path.
            if (!notifyApprovers) return batch;
            var discard = unitOfWork.BeginJobStaging();
            try
            {
                var payload = new ApprovalNotificationEmailPayload(
                    command.CreatorName, command.CreatorEmail, command.TitleValue,
                    [.. batch.Created.Select(row => new ApprovalNotificationRefTestItem(
                        row.Attempt.Id, row.Attempt.FirstName, row.Attempt.LastName,
                        row.Attempt.Email, row.Attempt.ScheduledAt))]);
                await unitOfWork.StageApprovalNotificationAsync(payload, cancellationToken);
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                discard();
                foreach (var (index, _) in batch.Created)
                    batch.Failures.Add((index, new(command.Participants[index],
                        CreateRefTestsFailureStage.ApprovalNotification, ex)));
                batch.Created.Clear();
            }
        }
        else if (command.SendAutomatedInvitations)
        {
            // Discard only the affected attempt and any job it partly staged.
            foreach (var row in batch.Created.ToArray())
            {
                var discard = unitOfWork.BeginJobStaging();
                try
                {
                    await unitOfWork.StageInvitationEmailAsync(row.Attempt, schedule.InvitationAtUtc, cancellationToken);
                }
                catch (Exception ex) when (IsFailure(ex, cancellationToken))
                {
                    discard();
                    batch.Created.Remove(row);
                    batch.Failures.Add((row.Index, new(command.Participants[row.Index],
                        CreateRefTestsFailureStage.Invitation, ex, row.Attempt.Id)));
                }
            }
        }

        return batch;
    }

    internal static void ValidateDraw(IReadOnlyList<string> ids, int count)
    {
        // RefTest stores ordered identifiers in a 4000-character comma-separated column.
        if (ids.Count != count || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Contains(','))
            || ids.Distinct(StringComparer.Ordinal).Count() != count || string.Join(',', ids).Length > 4000)
            throw new InvalidOperationException("The selected question IDs cannot be stored as a complete draw.");
    }

    /// <summary>A per-participant failure, as opposed to the caller cancelling the whole request.</summary>
    private static bool IsFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;
}
