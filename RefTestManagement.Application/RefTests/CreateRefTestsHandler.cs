using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Configurations;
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
    PublicationReview? Publication = null, string? ExpectedCreationMarker = null);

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
    Guid? RefTestId = null);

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
    RefTestExpirationConfiguration? expiration = null,
    ScoreConfiguration? defaults = null, bool canOverrideScoring = false, bool canOverridePublication = false,
    ISettingsReader? settingsReader = null)
{
    public async Task<CreateRefTestsOutcome> HandleAsync(
        CreateRefTestsCommand command,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<(Guid Id, string? Value)>>? resolveTitle = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effective = settingsReader is null ? null :
            ExamCreationDefaults.From((await settingsReader.ReadAsync(cancellationToken)).Values, false);
        if (effective == null && command.ExpectedCreationMarker != null)
            throw new SettingsValidationException("SETTINGS_UNAVAILABLE");
        effective?.EnsureReviewed(command.ExpectedCreationMarker);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var policy = RefTestScoringPolicy.Confirm(effective?.Scoring ?? defaults ?? new(), now, command.Scoring, canOverrideScoring);
        var publication = RefTestPublicationDefaults.Confirm(false, now, command.Publication, canOverridePublication,
            effective?.Publication);
        var schedule = RefTestSchedulePolicy.ResolveCreation(command.Schedule, command.ScheduledAt,
            command.SendAutomatedInvitations, now, effective == null
                ? (expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted
                : TimeSpan.FromSeconds(effective.ValiditySeconds));

        // Resolving a title by name can persist it. Validate the entire schedule first.
        if (resolveTitle is not null)
        {
            var title = await resolveTitle(cancellationToken);
            command = command with { TitleId = title.Id, TitleValue = title.Value };
        }

        var builder = new RefTestBatchBuilder(questionsService);
        var shared = await builder.ResolveSharedQuestionIdsAsync(command, cancellationToken);
        var batch = await builder.PrepareAsync(command, shared, unitOfWork, cancellationToken, schedule, now, policy, publication);
        var outcome = new CreateRefTestsOutcome(
            [.. batch.Created.Select(row => row.Attempt)],
            [.. batch.Failures.Select(row => row.Failure)]);
        if (outcome.Created.Count == 0)
            return outcome;

        // Payloads were built before the save: RefTest ids are domain-generated, not database-generated.
        unitOfWork.AddRefTests(outcome.Created);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        await batch.PublishAsync(subscriptionService, command.TitleValue, cancellationToken);
        return outcome;
    }
}
