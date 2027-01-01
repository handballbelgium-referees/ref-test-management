using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>One participant to create a RefTest for.</summary>
public sealed record RefTestParticipant(string FirstName, string LastName, string Email);

/// <summary>Everything the creation use case needs; the caller resolves identity, approval and title.</summary>
public sealed record CreateRefTestsCommand(
    IReadOnlyList<RefTestParticipant> Participants,
    Guid TitleId,
    string? TitleValue,
    int NumberOfQuestions,
    int MaxTimeInMinutes,
    bool RandomQuestionsForEachUser,
    IReadOnlyList<string>? SpecificQuestionNumbers,
    bool SendAutomatedInvitations,
    bool SendAutomatedResults,
    DateTime? ScheduledAt,
    bool RequiresApproval,
    string CreatorName,
    string CreatorEmail,
    RefTestScheduleRequest? Schedule = null,
    ScoringReview? Scoring = null,
    PublicationReview? Publication = null, string? ExpectedCreationMarker = null,
    GroupRosterSelection? GroupRoster = null);

/// <summary>The step at which a participant's RefTest could not be created.</summary>
public enum CreateRefTestsFailureStage
{
    /// <summary>Building the RefTest failed (invalid data or no questions available).</summary>
    Build,

    /// <summary>The approval notification could not be staged; no RefTest of the batch was saved.</summary>
    ApprovalNotification,

    /// <summary>The invitation could not be staged; this RefTest was not saved.</summary>
    Invitation
}

public sealed record CreateRefTestsFailure(
    RefTestParticipant Participant,
    CreateRefTestsFailureStage Stage,
    Exception Exception,
    Guid? RefTestId = null,
    int? InputIndex = null);

/// <param name="Created">The RefTests that were saved, in request order.</param>
/// <param name="Failures">Every participant that did not get a saved RefTest, in the order they failed.</param>
public sealed record CreateRefTestsOutcome(
    IReadOnlyList<RefTest> Created,
    IReadOnlyList<CreateRefTestsFailure> Failures);

/// <summary>
/// Creates RefTests for a batch of participants. A participant whose RefTest cannot be built or
/// whose invitation cannot be staged is reported and skipped; the rest are saved together with
/// their jobs in a single <see cref="IRefTestUnitOfWork.SaveChangesAsync"/>.
/// </summary>
public sealed class CreateRefTestsHandler(
    IIhfRulesQuestionsService questionsService,
    IRefTestSubscriptionService subscriptionService,
    TimeProvider timeProvider,
    ISettingsReader? settingsReader,
    bool canOverrideScoring = false, bool canOverridePublication = false,
    Func<CancellationToken, Task<ParticipantGroupAccess>>? authorizeGroups = null)
{
    public async Task<CreateRefTestsOutcome> HandleAsync(
        CreateRefTestsCommand command,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<(Guid Id, string? Value)>>? resolveTitle = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // An unauthorized override must not reveal whether the feature is available.
        if (command.Scoring?.Override is not null && !canOverrideScoring)
            throw new ScoringException(ScoringError.Forbidden);
        if (command.Publication?.Override is not null && !canOverridePublication)
            throw new PublicationException(PublicationError.Forbidden);
        if (settingsReader is null)
            throw new SettingsValidationException(FeatureAccess.Unavailable);

        var values = (await settingsReader.ReadAsync(cancellationToken)).Values;
        var effective = ExamCreationDefaults.From(values, false);
        void RequireCreation(SettingsValues snapshot)
        {
            FeaturePolicy.RequireCreation(snapshot.Features, false, command.Participants.Count, command.RequiresApproval,
                command.SpecificQuestionNumbers is not null, command.RandomQuestionsForEachUser,
                command.SendAutomatedInvitations, command.SendAutomatedResults, command.ScheduledAt,
                command.Schedule, snapshot.ValiditySeconds, command.Scoring?.Override is not null,
                command.Publication?.Override is not null);
            ExamCreationDefaults.From(snapshot, false).EnsureReviewed(command.ExpectedCreationMarker ?? effective.Marker);
        }

        RequireCreation(values);
        if (command.GroupRoster is { } selection)
            await GroupRosterAdmission.PrepareAsync(unitOfWork, selection, command.Participants, null,
                command.RequiresApproval, values, settingsReader, authorizeGroups, RequireCreation, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var policy = RefTestScoringPolicy.Confirm(effective.Scoring, now, command.Scoring, canOverrideScoring);
        var publication = RefTestPublicationDefaults.Confirm(false, now, command.Publication, canOverridePublication,
            effective.Publication);
        var schedule = RefTestSchedulePolicy.ResolveCreation(command.Schedule, command.ScheduledAt,
            command.SendAutomatedInvitations, now, TimeSpan.FromSeconds(effective.ValiditySeconds));

        // A fixed submission must be capable of creating an exam. An empty batch cannot
        // be used as a question lookup. Preserve per-row failures in a mixed batch.
        if (command.SpecificQuestionNumbers is not null &&
            (command.MaxTimeInMinutes <= 0 ||
             (command.TitleId == Guid.Empty && string.IsNullOrWhiteSpace(command.TitleValue)) ||
             !command.Participants.Any(p => !string.IsNullOrWhiteSpace(p.FirstName) &&
                 !string.IsNullOrWhiteSpace(p.LastName) && !string.IsNullOrWhiteSpace(p.Email))))
            throw new FixedQuestionSelectionException(FixedQuestionSelectionException.Invalid);

        // Resolving a title by name can persist it. Finish all fixed checks before invoking it.
        var fixedDraw = await FixedQuestionSelection.ResolveAsync(questionsService, command.NumberOfQuestions,
            command.SpecificQuestionNumbers, command.RandomQuestionsForEachUser, cancellationToken);
        if (resolveTitle is not null)
        {
            var title = await resolveTitle(cancellationToken);
            command = command with { TitleId = title.Id, TitleValue = title.Value };
        }

        var builder = new RefTestBatchBuilder(questionsService);
        var shared = await builder.ResolveSharedQuestionIdsAsync(command, fixedDraw, cancellationToken);
        var batch = await builder.PrepareAsync(command, shared, unitOfWork, cancellationToken, schedule, now,
            policy, publication, notifyApprovers: values.Features.Available(SettingId.FeatureNotifyApprovers));
        var outcome = new CreateRefTestsOutcome(
            [.. batch.Created.Select(row => row.Attempt)],
            [.. batch.Failures.Select(row => row.Failure with { InputIndex = row.Index })]);
        if (outcome.Created.Count == 0)
            return outcome;

        // Payloads were built before the save: RefTest ids are domain-generated, not database-generated.
        unitOfWork.AddRefTests(outcome.Created);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        await batch.PublishAsync(subscriptionService, command.TitleValue, cancellationToken, command.GroupRoster != null);
        return outcome;
    }
}
