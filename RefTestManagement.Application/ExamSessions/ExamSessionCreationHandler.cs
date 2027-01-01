using System.ComponentModel.DataAnnotations;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Security;

namespace Handball.Belgium.RefTestManagement.Application.ExamSessions;

/// <summary>
/// Confirm a reviewed roster or recover individual failed entries. The API supplies a trusted
/// authorization callback and a fresh unit of work, never approval flags from the request.
/// </summary>
public sealed class ExamSessionCreationHandler(
    IIhfRulesQuestionsService questions,
    IRefTestSubscriptionService subscriptions,
    IExamSessionRetryMatcher matcher,
    TimeProvider clock,
    AuthorizeExamSessionAsync authorize,
    Func<IExamSessionUnitOfWork> openUnitOfWork,
    RefTestExpirationConfiguration? expiration = null,
    ISettingsReader? settingsReader = null,
    Func<CancellationToken, Task<ParticipantGroupAccess>>? authorizeGroups = null)
{
    private readonly RefTestBatchBuilder _builder = new(questions);
    private readonly TimeSpan _defaultValidity = (expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted;
    private sealed record Row(Guid Key, RefTestParticipant Participant, long? ExpectedVersion = null);

    public Task<ExamSessionCreationOutcome> HandleAsync(CreateExamSessionCommand command, CancellationToken cancellationToken) =>
        SubmitAsync(ExamSessionOperation.Create, null, command.RequestId, null, command.Setup,
            command.Rows.Select(row => new Row(row.RowKey, row.Participant)), cancellationToken, command.GroupRoster);

    public Task<ExamSessionCreationOutcome> HandleAsync(AddExamSessionEntriesCommand command, CancellationToken cancellationToken) =>
        SubmitAsync(ExamSessionOperation.Add, command.SessionId, command.RequestId, command.ExpectedVersion, null,
            command.Rows.Select(row => new Row(row.RowKey, row.Participant)), cancellationToken);

    public Task<ExamSessionCreationOutcome> HandleAsync(RetryExamSessionEntriesCommand command, CancellationToken cancellationToken) =>
        SubmitAsync(ExamSessionOperation.Retry, command.SessionId, command.RequestId, null, null,
            command.Rows.Select(row => new Row(row.EntryId, row.Participant, row.ExpectedVersion)), cancellationToken);

    private async Task<ExamSessionCreationOutcome> SubmitAsync(
        ExamSessionOperation operation, Guid? sessionId, Guid requestId, long? expectedVersion,
        ExamSessionSetup? setup, IEnumerable<Row> input, CancellationToken cancellationToken,
        GroupRosterSelection? groupRoster = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var organizer = await authorize(operation, cancellationToken) ?? throw new UnauthorizedAccessException();
        if (setup?.Scoring?.Override is not null && !organizer.CanOverrideScoring)
            throw new ScoringException(ScoringError.Forbidden);
        if (setup?.Publication?.Override is not null && !organizer.CanOverridePublication)
            throw new PublicationException(PublicationError.Forbidden);
        var rows = input.Take(201).ToArray();
        var keys = rows.Select(row => row.Key).ToArray();
        if (requestId == Guid.Empty || sessionId == Guid.Empty || rows.Length is < 1 or > 200 ||
            keys.Contains(Guid.Empty) || keys.Distinct().Count() != keys.Length)
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Invalid);

        async Task<ExamSessionCreationOutcome> ReplayAsync(ExamSessionSubmission receipt)
        {
            var result = Replay(receipt, operation, keys);
            if (operation != ExamSessionOperation.Create)
                return result;

            // A retry can omit an override. Check the original grant requirement on the committed
            // sitting, never the tracked state of a losing writer or today's deployment defaults.
            await using var read = openUnitOfWork();
            var original = await read.LoadSessionAsync(receipt.SessionId, cancellationToken);
            var frozen = original?.Settings.PublicationPolicy ?? throw new PublicationException(PublicationError.Invalid);
            var originalOverride = frozen.Origin == PublicationOrigin.Override ? frozen.Rules : null;
            if (originalOverride != null && !organizer.CanOverridePublication)
                throw new PublicationException(PublicationError.Forbidden);
            if (originalOverride != setup?.Publication?.Override)
                throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Conflict);
            return result;
        }

        await using var work = openUnitOfWork();
        var saved = await work.FindReceiptAsync(sessionId, requestId, cancellationToken);
        if (saved != null)
            return await ReplayAsync(saved);

        // A second API might have won since the first read. Do not treat lost access
        // to the current source or settings as a refusal of an already committed sitting.
        async Task<ExamSessionCreationOutcome?> RecoverWinnerAsync()
        {
            await using var read = openUnitOfWork();
            var winner = await read.FindReceiptAsync(null, requestId, cancellationToken);
            return winner == null ? null : await ReplayAsync(winner);
        }

        // A retry recovers a commitment after the current grants have been checked.
        // Only its optional approver notice depends on live settings.
        SettingsValues? values;
        try
        {
            values = await ReadSettingsAsync(operation, organizer.RequiresApproval, cancellationToken);
        }
        catch (SettingsValidationException) when (groupRoster != null)
        {
            if (await RecoverWinnerAsync() is { } winner) return winner;
            throw;
        }
        if (operation == ExamSessionOperation.Add)
            FeaturePolicy.RequireAddition(values!.Features, organizer.RequiresApproval);

        // A committed receipt survives closure. Only a new submission needs a current window.
        var now = UtcNow;
        var participants = rows.Select(row => Validate(row.Participant)).ToArray();
        ExamSession session;
        RefTestSchedule schedule;
        CreateRefTestsCommand batchCommand;
        ExamSessionEntry[] entries;
        if (operation == ExamSessionOperation.Create)
        {
            if (setup is null) throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Invalid);
            ValidateSetup(setup);
            // Only a genuinely new sitting depends on today's defaults. A committed request
            // can still be reconciled if the settings store is unavailable or has changed.
            var current = ExamCreationDefaults.From(values!, inSession: true);
            void RequireCreation(SettingsValues snapshot)
            {
                FeaturePolicy.RequireCreation(snapshot.Features, inSession: true, rows.Length, organizer.RequiresApproval,
                    setup.Selection == ExamQuestionSelection.Fixed, setup.Selection == ExamQuestionSelection.RandomPerParticipant,
                    setup.SendAutomatedInvitations, setup.SendAutomatedResults, setup.ScheduledAt, setup.Schedule,
                    snapshot.ValiditySeconds, setup.Scoring?.Override is not null, setup.Publication?.Override is not null);
                ExamCreationDefaults.From(snapshot, true).EnsureReviewed(setup.ExpectedCreationMarker ?? current.Marker);
            }

            try
            {
                RequireCreation(values!);
                if (groupRoster != null)
                    await GroupRosterAdmission.PrepareAsync(work, groupRoster, participants, keys,
                        organizer.RequiresApproval, values!, settingsReader, authorizeGroups, RequireCreation, cancellationToken);
            }
            catch (Exception ex) when (groupRoster != null && ex is GroupRosterException or SettingsValidationException)
            {
                if (await RecoverWinnerAsync() is { } winner) return winner;
                throw;
            }
            var policy = RefTestScoringPolicy.Confirm(current.Scoring, now,
                setup.Scoring, organizer.CanOverrideScoring);
            var publication = RefTestPublicationDefaults.Confirm(true, now, setup.Publication,
                organizer.CanOverridePublication, current.Publication);
            schedule = ResolveSchedule(setup, now, TimeSpan.FromSeconds(current.ValiditySeconds));
            var fixedDraw = await FixedQuestionSelection.ResolveAsync(questions, setup.NumberOfQuestions,
                setup.Selection == ExamQuestionSelection.Fixed ? setup.SpecificQuestionNumbers : null,
                setup.Selection == ExamQuestionSelection.RandomPerParticipant, cancellationToken);
            var title = await work.ResolveTitleAsync(setup.TitleId, setup.TitleName?.Trim(), cancellationToken);
            batchCommand = new CreateRefTestsCommand(
                participants, title.Id, title.Value, setup.NumberOfQuestions, setup.MaxTimeInMinutes,
                setup.Selection == ExamQuestionSelection.RandomPerParticipant,
                fixedDraw?.Numbers,
                setup.SendAutomatedInvitations, setup.SendAutomatedResults, null,
                organizer.RequiresApproval, organizer.Name, organizer.Email);

            var shared = await _builder.ResolveSharedQuestionIdsAsync(batchCommand, fixedDraw, cancellationToken);
            if (setup.Selection == ExamQuestionSelection.SharedRandom)
                RefTestBatchBuilder.ValidateDraw(shared, setup.NumberOfQuestions);

            var settings = new ExamSessionSettings(
                setup.NumberOfQuestions, setup.MaxTimeInMinutes, setup.Selection,
                batchCommand.SpecificQuestionNumbers ?? [], shared,
                setup.SendAutomatedInvitations, setup.SendAutomatedResults, null, schedule,
                scoringPolicy: policy, publicationPolicy: publication);
            session = ExamSession.Create(requestId, setup.Name, title.Id, settings, now);
            entries = AddEntries(session, requestId, keys, session.CreatedAtUtc);
        }
        else
        {
            session = await work.LoadSessionAsync(sessionId!.Value, cancellationToken)
                ?? throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Conflict);
            var settings = session.Settings;
            try
            {
                schedule = settings.Schedule ?? RefTestSchedulePolicy.ResolveLegacy(session.CreatedAtUtc,
                    settings.ScheduledAt, settings.SendAutomatedInvitations, _defaultValidity);
                if (settings.PublicationPolicy is null)
                    throw new PublicationException(PublicationError.Invalid);
                if (operation == ExamSessionOperation.Add)
                {
                    if (session.RosterLockedAtUtc.HasValue)
                        throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Locked);
                    EnsureWindowOpen(session, now);
                    if (session.Version != expectedVersion || await work.AnyRowExistsAsync(session.Id, keys, cancellationToken))
                        throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Conflict);
                    entries = AddEntries(session, requestId, keys, now);
                }
                else
                {
                    entries = await ValidateRetriesAsync(work, session, rows, keys, participants, now, cancellationToken);
                }
            }
            catch (RefTestValidationException)
            {
                // A legacy opening near the end of the supported range may not fit the configured validity.
                throw new ExamSessionSubmissionException(ExamSessionSubmissionError.InvalidSchedule);
            }
            catch (ExamSessionSubmissionException)
            {
                // A concurrent request may have committed between the first receipt read and validation.
                var winner = await work.FindReceiptAsync(session.Id, requestId, cancellationToken);
                if (winner != null)
                    return await ReplayAsync(winner);
                throw;
            }

            if (settings.ScoringPolicy is null)
                throw new ScoringException(ScoringError.Invalid);
            var title = await work.ResolveTitleAsync(session.TitleId, null, cancellationToken);
            batchCommand = new CreateRefTestsCommand(
                participants, title.Id, title.Value, settings.NumberOfQuestions, settings.MaxTimeInMinutes,
                settings.Selection == ExamQuestionSelection.RandomPerParticipant, null,
                settings.SendAutomatedInvitations, settings.SendAutomatedResults, null,
                organizer.RequiresApproval, organizer.Name, organizer.Email);
        }

        var batch = await _builder.PrepareAsync(
            batchCommand, session.Settings.SharedQuestionIds, work.RefTests, cancellationToken,
            schedule: schedule, nowUtc: now, policy: session.Settings.ScoringPolicy!,
            publication: session.Settings.PublicationPolicy!, validateIndividualDraw: true,
            notifyApprovers: values?.Features.Available(SettingId.FeatureNotifyApprovers) == true);
        cancellationToken.ThrowIfCancellationRequested();
        if (operation != ExamSessionOperation.Create)
        {
            // A slow draw must not push an addition or recovery past either deadline.
            // Rechecking eligibility never moves the schedule or the original retry expiry.
            var checkedAt = UtcNow;
            if (operation == ExamSessionOperation.Retry && entries.Any(entry => !entry.CanRetry(checkedAt)))
                throw new ExamSessionSubmissionException(ExamSessionSubmissionError.RetryUnavailable);
            EnsureWindowOpen(session, checkedAt);
        }

        foreach (var (index, attempt) in batch.Created)
        {
            entries[index].LinkAttempt(attempt, now);
            attempt.FreezePublication(session.Settings.PublicationPolicy!);
        }
        foreach (var (index, failure) in batch.Failures)
        {
            var reason = failure.Stage switch
            {
                CreateRefTestsFailureStage.Build => ExamEntryFailure.Build,
                CreateRefTestsFailureStage.ApprovalNotification => ExamEntryFailure.ApprovalNotification,
                CreateRefTestsFailureStage.Invitation => ExamEntryFailure.Invitation,
                _ => throw new InvalidOperationException("Unsupported creation failure.")
            };

            var entry = entries[index];
            if (operation == ExamSessionOperation.Retry)
                entry.RecordRetryFailure(reason, now);
            else
                entry.RecordFailure(reason, matcher.Protect(entry, participants[index]),
                    TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(participants[index].Email)), now);
        }

        work.RefTests.AddRefTests(batch.Created.Select(row => row.Attempt));
        var receipt = session.ConfirmSubmission(requestId, operation, entries, now);
        if (operation != ExamSessionOperation.Create)
            session.TouchPublication(UtcNow);
        var recovered = await work.CommitAsync(session, receipt, entries, cancellationToken);
        if (recovered != null)
            return await ReplayAsync(recovered);

        // A notification outage cannot undo a commit. Retrying this request reads the saved receipt.
        await batch.PublishAsync(subscriptions, batchCommand.TitleValue, cancellationToken, groupRoster != null);
        return new ExamSessionCreationOutcome(session.Id, receipt.CommittedVersion, receipt.Outcomes, false);
    }

    private DateTime UtcNow => clock.GetUtcNow().UtcDateTime;

    private async Task<SettingsValues?> ReadSettingsAsync(ExamSessionOperation operation, bool requiresApproval,
        CancellationToken ct)
    {
        var recovery = operation == ExamSessionOperation.Retry;
        if (recovery && !requiresApproval)
            return null;
        try
        {
            if (settingsReader is not null)
                return (await settingsReader.ReadAsync(ct)).Values;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A settings outage must never spend a retry or disclose provider details.
        }
        ct.ThrowIfCancellationRequested();
        return recovery ? null : throw new SettingsValidationException(FeatureAccess.Unavailable);
    }

    private static RefTestSchedule ResolveSchedule(ExamSessionSetup setup, DateTime now, TimeSpan validity)
    {
        try
        {
            return RefTestSchedulePolicy.ResolveCreation(setup.Schedule, setup.ScheduledAt,
                setup.SendAutomatedInvitations, now, validity);
        }
        catch (RefTestValidationException)
        {
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.InvalidSchedule);
        }
    }

    private void EnsureWindowOpen(ExamSession session, DateTime now)
    {
        // Legacy settings can carry fractions of a second. Test the original deadline
        // before converting those dates to the new whole-second storage precision.
        var settings = session.Settings;
        if (session.PublicationClosedAtUtc.HasValue ||
            RefTestExpirationRules.IsPendingDue(session.CreatedAtUtc, _defaultValidity, now,
                settings.ScheduledAt, settings.Schedule?.StartBeforeUtc))
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.WindowClosed);
    }

    private static ExamSessionEntry[] AddEntries(ExamSession session, Guid requestId, Guid[] keys, DateTime now) =>
        keys.Select((key, index) => session.AddEntry(requestId, key, index + 1, now)).ToArray();

    private static ExamSessionCreationOutcome Replay(ExamSessionSubmission saved, ExamSessionOperation operation, Guid[] keys)
    {
        var original = saved.Outcomes.Select(row => operation == ExamSessionOperation.Retry ? row.EntryId : row.RowKey);
        if (saved.Operation != operation || !original.ToHashSet().SetEquals(keys))
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Conflict);

        return new ExamSessionCreationOutcome(saved.SessionId, saved.CommittedVersion, saved.Outcomes, true);
    }

    private async Task<ExamSessionEntry[]> ValidateRetriesAsync(
        IExamSessionUnitOfWork work, ExamSession session, Row[] rows, Guid[] keys,
        RefTestParticipant[] participants, DateTime now, CancellationToken cancellationToken)
    {
        var found = await work.LoadEntriesAsync(session.Id, keys, cancellationToken);
        if (found.Count != rows.Length || found.Values.Any(entry => !entry.CanRetry(now)))
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.RetryUnavailable);

        // Reject closure before comparing participant details or spending a mismatch cooldown.
        EnsureWindowOpen(session, now);
        var entries = keys.Select(key => found[key]).ToArray();
        if (rows.Any(row => found[row.Key].Version != row.ExpectedVersion))
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Conflict);

        var rejected = false;
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (matcher.Matches(entry, participants[index], now))
                continue;

            // Persist each cooldown under the entry concurrency token, shared across API instances.
            var delay = TimeSpan.FromSeconds(Math.Min(300, 5 << Math.Min(entry.RejectedMatchCount, 6)));
            var deadline = entry.RetryExpiresAtUtc!.Value;
            entry.RejectMatch(now + delay < deadline ? now + delay : deadline, now);
            rejected = true;
        }

        if (rejected)
        {
            await work.SaveRejectionsAsync(cancellationToken);
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.RetryUnavailable);
        }
        return entries;
    }

    private static RefTestParticipant Validate(RefTestParticipant participant)
    {
        if (!ValidText(participant.FirstName) || !ValidText(participant.LastName) ||
            !ValidText(participant.Email) || !new EmailAddressAttribute().IsValid(participant.Email.Trim()))
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Invalid);

        return new RefTestParticipant(participant.FirstName.Trim(), participant.LastName.Trim(), participant.Email.Trim());
    }

    private static void ValidateSetup(ExamSessionSetup setup)
    {
        if (!ValidText(setup.Name) || setup.TitleId == Guid.Empty ||
            (setup.TitleId.HasValue ? setup.TitleName != null : !ValidText(setup.TitleName)) ||
            setup.NumberOfQuestions is < 1 or > 200 || setup.MaxTimeInMinutes <= 0 ||
            !Enum.IsDefined(setup.Selection) ||
            setup.SpecificQuestionNumbers.Count != (setup.Selection == ExamQuestionSelection.Fixed ? setup.NumberOfQuestions : 0) ||
            setup.SpecificQuestionNumbers.Any(string.IsNullOrWhiteSpace) ||
            setup.SpecificQuestionNumbers.Distinct(StringComparer.Ordinal).Count() != setup.SpecificQuestionNumbers.Count)
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Invalid);
    }

    private static bool ValidText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 256 && !value.Any(char.IsControl);
}
