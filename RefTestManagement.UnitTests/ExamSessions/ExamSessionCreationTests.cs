using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionCreationTests
{
    [Fact]
    public async Task Disabled_new_work_replays_only_the_authorized_committed_operation_and_key_set()
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(2);
        var receipt = await fixture.Handler().HandleAsync(command, Cancellation);
        var reader = new CreationSettings(SettingsBaseline.Default.Values with
        {
            Features = FeatureSelection.Defaults.With(SettingId.FeatureCreateSessions, false)
                .With(SettingId.FeatureAddSessionEntries, false)
        });
        var handler = fixture.Handler(settingsReader: reader);
        var changed = command with
        {
            Setup = command.Setup with { Name = "Different", TitleName = "Different" },
            Rows = [command.Rows[1], command.Rows[0]]
        };
        var replay = await handler.HandleAsync(changed, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(receipt.Rows.ToArray(), replay.Rows.ToArray());
        await Error(ExamSessionSubmissionError.Conflict, () => handler.HandleAsync(
            command with { Rows = [command.Rows[0]] }, Cancellation));
        await Error(ExamSessionSubmissionError.Conflict, () => handler.HandleAsync(
            command with { Rows = [command.Rows[0], Row()] }, Cancellation));
        var wrongOperation = new AddExamSessionEntriesCommand(receipt.SessionId, command.RequestId,
            receipt.CommittedVersion, command.Rows);
        await Error(ExamSessionSubmissionError.Conflict, () => handler.HandleAsync(wrongOperation, Cancellation));
        fixture.Authorized = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => handler.HandleAsync(command, Cancellation));
        Assert.Equal(0, reader.Reads);
        fixture.Authorized = true;
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            handler.HandleAsync(command with { RequestId = Guid.NewGuid() }, Cancellation));
        Assert.Equal(FeatureAccess.Disabled, error.Code);
        Assert.Equal(1, reader.Reads);
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(2, fixture.Published);
        await fixture.AssertSingleSubmissionAsync(2);
    }

    [Fact]
    public async Task Stale_defaults_leave_no_work_and_the_reviewed_resubmission_freezes_one_snapshot()
    {
        using var fixture = new ExamSessionFixture();
        var original = SettingsBaseline.Default.Values;
        var revised = original with
        {
            ValiditySeconds = 172801,
            Scoring = original.Scoring with { PassingPercentage = 63 },
            Session = new PublicationRules(PublicationMode.Manual, PublicationMode.Manual)
        };
        var reader = new CreationSettings(revised);
        var command = Create(2);
        var stale = command with { Setup = command.Setup with
        {
            ExpectedCreationMarker = ExamCreationDefaults.From(original, true).Marker
        } };
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            fixture.Handler(settingsReader: reader).HandleAsync(stale, Cancellation));
        Assert.Equal("CREATION_DEFAULTS_STALE", error.Code);
        Assert.Equal(0, fixture.Draws);
        await fixture.AssertEmptyAsync();

        var reviewed = command with { Setup = command.Setup with
        {
            ExpectedCreationMarker = ExamCreationDefaults.From(revised, true).Marker
        } };
        var accepted = await fixture.Handler(settingsReader: reader).HandleAsync(reviewed, Cancellation);
        Assert.Equal(2, accepted.Accepted);
        Assert.Equal(2, reader.Reads);
        reader.Values = null;
        var replay = await fixture.Handler(settingsReader: reader).HandleAsync(stale, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(accepted.SessionId, replay.SessionId);
        Assert.Equal(accepted.Rows.ToArray(), replay.Rows.ToArray());
        var add = new AddExamSessionEntriesCommand(accepted.SessionId, Guid.NewGuid(), accepted.CommittedVersion, [Row()]);
        Assert.Equal(2, reader.Reads);
        var outage = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            fixture.Handler(settingsReader: reader).HandleAsync(add, Cancellation));
        Assert.Equal(FeatureAccess.Unavailable, outage.Code);
        reader.Values = original;
        var added = await fixture.Handler(settingsReader: reader).HandleAsync(add, Cancellation);
        Assert.Equal(1, added.Accepted);
        Assert.Equal(4, reader.Reads);
        await using var read = fixture.CreateDbContext();
        var session = await read.ExamSessions.SingleAsync(Cancellation);
        Assert.Equal(172801L, session.Settings.Schedule!.ValiditySeconds);
        Assert.Equal(revised.Scoring, session.Settings.ScoringPolicy!.Rules);
        Assert.Equal(revised.Session, session.Settings.PublicationPolicy!.Rules);
        var attempts = await read.RefTests.ToListAsync(Cancellation);
        Assert.Equal(3, attempts.Count);
        Assert.All(attempts, attempt =>
        {
            Assert.Equal(session.Settings.Schedule, attempt.Schedule);
            Assert.Equal(session.Settings.ScoringPolicy, attempt.ScoringPolicy);
            Assert.Equal(session.Settings.PublicationPolicy, attempt.PublicationPolicy);
        });
    }

    [Fact]
    public async Task A_new_sitting_without_a_marker_still_needs_available_settings_after_authorization()
    {
        using var fixture = new ExamSessionFixture { Authorized = false };
        var unavailable = new CreationSettings(null);
        var command = Create(1);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            fixture.Handler(settingsReader: unavailable).HandleAsync(command, Cancellation));
        Assert.Equal(0, unavailable.Reads);
        fixture.Authorized = true;
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            fixture.Handler(settingsReader: unavailable).HandleAsync(command, Cancellation));
        Assert.Equal("SETTINGS_UNAVAILABLE", error.Code);
        Assert.Equal(1, unavailable.Reads);
        Assert.Equal(0, fixture.Draws);
        await fixture.AssertEmptyAsync();
    }

    [Fact]
    public async Task Disabled_invitations_keep_the_opening_and_snapshot_the_configured_validity_for_late_additions()
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
        var opening = fixture.Now.AddDays(10);
        var request = new RefTestScheduleRequest(InvitationMode.Disabled, "UTC", opening);
        var command = Create(2, ExamQuestionSelection.RandomPerParticipant);
        command = command with { Setup = command.Setup with { SendAutomatedInvitations = false, Schedule = request } };
        var created = await fixture.Handler(validity: TimeSpan.FromDays(2)).HandleAsync(command, Cancellation);
        var expected = new RefTestSchedule(InvitationMode.Disabled, null, opening.UtcDateTime,
            opening.AddDays(2).UtcDateTime, "UTC", 172800);
        fixture.Now = expected.StartBeforeUtc.AddSeconds(-1);
        var add = new AddExamSessionEntriesCommand(created.SessionId, Guid.NewGuid(), created.CommittedVersion, [Row()]);
        var added = await fixture.Handler(validity: TimeSpan.FromDays(30)).HandleAsync(add, Cancellation);
        Assert.Equal(1, added.Accepted);

        fixture.Now = expected.StartBeforeUtc;
        Assert.True((await fixture.Handler().HandleAsync(add, Cancellation)).Replayed);
        await Error(ExamSessionSubmissionError.WindowClosed, () => fixture.Handler().HandleAsync(
            add with { RequestId = Guid.NewGuid(), Rows = [Row()], ExpectedVersion = added.CommittedVersion }, Cancellation));
        await using var read = fixture.CreateDbContext();
        var session = await read.ExamSessions.SingleAsync(Cancellation);
        Assert.Equal(expected, session.Settings.Schedule);
        Assert.Equal(added.CommittedVersion, session.Version);
        Assert.Equal(3, fixture.Draws);
        Assert.Equal(3, fixture.Published);
        var attempts = await read.RefTests.ToListAsync(Cancellation);
        Assert.Equal(3, attempts.Count);
        Assert.All(attempts, attempt => Assert.Equal(expected, attempt.Schedule));
        Assert.Empty(await read.Jobs.ToListAsync(Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task New_entries_for_a_legacy_sitting_inherit_its_original_opening_without_rewriting_defaults(bool scheduled)
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
        var created = fixture.Now.UtcDateTime;
        var opens = scheduled ? created.AddDays(3) : created;
        var title = RefTestTitle.Create("Legacy session");
        var settings = new ExamSessionSettings(2, 30, ExamQuestionSelection.SharedRandom, [], ["q1", "q2"],
            true, false, scheduled ? opens : null);
        var legacy = ExamSession.Create(Guid.NewGuid(), "Legacy", title.Id, settings, created);
        legacy.AdoptScoringPolicy(RefTestScoringPolicy.Adopt(new(), created));
        var publication = RefTestPublicationDefaults.Adopt(true, false, created);
        legacy.AdoptPublication(publication, opens.AddDays(1));
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(title, legacy);
            await seed.SaveChangesAsync(Cancellation);
        }

        fixture.Now = opens.AddHours(20);
        var add = new AddExamSessionEntriesCommand(legacy.Id, Guid.NewGuid(), legacy.Version, [Row()]);
        var result = await fixture.Handler(validity: TimeSpan.FromDays(1)).HandleAsync(add, Cancellation);
        Assert.Equal(1, result.Accepted);
        await using var read = fixture.CreateDbContext();
        var attempt = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(opens, attempt.ScheduledAt);
        Assert.Equal(opens.AddDays(1), attempt.StartBeforeUtc);
        Assert.Equal(publication, attempt.PublicationPolicy);
        Assert.Null((await read.ExamSessions.SingleAsync(Cancellation)).Settings.Schedule);
        Assert.Equal(fixture.Now.UtcDateTime, (await read.Jobs.SingleAsync(Cancellation)).ExecuteAfter);
        Assert.Equal(0, fixture.Draws);
    }

    [Fact]
    public async Task Legacy_fractional_deadline_cannot_be_extended_by_rounding_a_new_attempt()
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, 350, TimeSpan.Zero) };
        var title = RefTestTitle.Create("Legacy session");
        var settings = new ExamSessionSettings(2, 30, ExamQuestionSelection.RandomPerParticipant, [], [],
            true, false, null);
        var session = ExamSession.Create(Guid.NewGuid(), "Legacy", title.Id, settings, fixture.Now.UtcDateTime);
        session.AdoptScoringPolicy(RefTestScoringPolicy.Adopt(new(), fixture.Now.UtcDateTime));
        session.AdoptPublication(RefTestPublicationDefaults.Adopt(true, false, fixture.Now.UtcDateTime),
            fixture.Now.UtcDateTime.AddDays(7));
        await using var db = fixture.CreateDbContext();
        db.AddRange(title, session);
        await db.SaveChangesAsync(Cancellation);

        fixture.Now = fixture.Now.AddDays(7);
        var add = new AddExamSessionEntriesCommand(session.Id, Guid.NewGuid(), session.Version, [Row()]);
        await Error(ExamSessionSubmissionError.WindowClosed, () => fixture.Handler().HandleAsync(add, Cancellation));
        Assert.Equal(0, fixture.Draws);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
        Assert.False(await db.ExamSessionEntries.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task Missing_publication_snapshot_blocks_additions_before_drawing_or_staging()
    {
        using var fixture = new ExamSessionFixture();
        var title = RefTestTitle.Create("Legacy session");
        var now = fixture.Now.UtcDateTime;
        var settings = new ExamSessionSettings(2, 30, ExamQuestionSelection.RandomPerParticipant, [], [],
            true, false, null, scoringPolicy: RefTestScoringPolicy.Adopt(new(), now));
        var legacy = ExamSession.Create(Guid.NewGuid(), "Legacy", title.Id, settings, now);
        await using var db = fixture.CreateDbContext();
        db.AddRange(title, legacy);
        await db.SaveChangesAsync(Cancellation);

        var add = new AddExamSessionEntriesCommand(legacy.Id, Guid.NewGuid(), legacy.Version, [Row()]);
        var error = await Assert.ThrowsAsync<PublicationException>(() => fixture.Handler().HandleAsync(add, Cancellation));
        Assert.Equal(PublicationError.Invalid, error.Error);
        Assert.Equal(0, fixture.Draws);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
        Assert.False(await db.ExamSessionEntries.AnyAsync(Cancellation));
        Assert.False(await db.ExamSessionSubmissions.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task Unrepresentable_legacy_deadline_rejects_the_addition_before_any_work()
    {
        using var fixture = new ExamSessionFixture();
        var title = RefTestTitle.Create("Legacy session");
        var settings = new ExamSessionSettings(2, 30, ExamQuestionSelection.RandomPerParticipant, [], [],
            true, false, new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));
        var legacy = ExamSession.Create(Guid.NewGuid(), "Legacy", title.Id, settings, fixture.Now.UtcDateTime);
        await using var db = fixture.CreateDbContext();
        db.AddRange(title, legacy);
        await db.SaveChangesAsync(Cancellation);

        var add = new AddExamSessionEntriesCommand(legacy.Id, Guid.NewGuid(), legacy.Version, [Row()]);
        await Error(ExamSessionSubmissionError.InvalidSchedule, () => fixture.Handler().HandleAsync(add, Cancellation));
        Assert.Equal(0, fixture.Draws);
        Assert.False(await db.ExamSessionEntries.AnyAsync(Cancellation));
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task Middle_invitation_failure_discards_only_its_job_and_preserves_input_order()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 2 };
        var command = Create(3);
        var outcome = await fixture.Handler().HandleAsync(command, Cancellation);

        Assert.Equal(2, outcome.Accepted);
        Assert.Equal(command.Rows.Select(row => row.RowKey), outcome.Rows.Select(row => row.RowKey));
        Assert.Null(outcome.Rows[0].Failure);
        Assert.Equal(ExamEntryFailure.Invitation, outcome.Rows[1].Failure);
        Assert.Null(outcome.Rows[2].Failure);
        Assert.DoesNotContain(command.Rows[1].Participant.Email, JsonSerializer.Serialize(outcome));
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(2, fixture.Published);
        await using var read = fixture.CreateDbContext();
        var attempts = await read.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, t => Assert.Equal(["draw-1-1", "draw-1-2"], t.QuestionIds));
        Assert.DoesNotContain(attempts, t => t.ExamSessionEntryId == outcome.Rows[1].EntryId);
        var jobs = await read.Jobs.ToListAsync(Cancellation);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.Contains(attempts, t => t.Id == job.RefTestId));
        Assert.Equal(3, await read.ExamSessionEntries.CountAsync(Cancellation));
        Assert.Contains(await read.AuditEvents.ToListAsync(Cancellation), e => e.Type == "ExamSessionEntryFailed");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Only_conflicting_contacts_require_review_even_when_some_or_all_attempts_fail(
        bool allFailed, bool conflict)
    {
        using var fixture = new ExamSessionFixture
        {
            RequiresApproval = allFailed, FailApproval = allFailed, FailInvitation = allFailed ? 0 : 2
        };
        var second = Participant with
        {
            FirstName = conflict ? "Other" : " TEST ", Email = Participant.Email.ToUpperInvariant()
        };
        var command = Create(2) with { Rows = [Row(), Row() with { Participant = second }] };
        var created = await fixture.Handler().HandleAsync(command, Cancellation);
        Assert.Equal(allFailed ? 0 : 1, created.Accepted);
        Assert.NotNull(created.Rows[1].Failure);
        var changed = command.Rows[1] with { Participant = Participant with { FirstName = "Ignored" } };
        var replay = await fixture.Handler().HandleAsync(command with { Rows = [command.Rows[0], changed] }, Cancellation);
        Assert.True(replay.Replayed);

        await using var read = fixture.CreateDbContext();
        Assert.Equal(created.Accepted, await read.RefTests.CountAsync(Cancellation));
        Assert.Equal(2 - created.Accepted, await read.ExamSessionEntries.CountAsync(e => e.ProtectedMatch != null, Cancellation));
        var requirements = await read.MailboxReviewRequirements.ToListAsync(Cancellation);
        if (conflict)
            Assert.Equal(MailboxReviewReason.ConflictingRecords, Assert.Single(requirements).Reason);
        else
            Assert.Empty(requirements);
    }

    [Fact]
    public async Task Only_a_matched_retry_can_contribute_a_failed_contact_against_a_later_addition()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var created = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        Assert.Equal(0, created.Accepted);
        fixture.FailInvitation = 0;
        var added = await fixture.Handler().HandleAsync(new AddExamSessionEntriesCommand(
            created.SessionId, Guid.NewGuid(), created.CommittedVersion,
            [Row() with { Participant = Participant with { FirstName = "Other" } }]), Cancellation);
        Assert.Equal(1, added.Accepted);
        var rejected = Retry(created, 0);
        var unmatched = rejected.Rows[0] with { Participant = Participant with { FirstName = "Unmatched" } };
        await Error(ExamSessionSubmissionError.RetryUnavailable, () =>
            fixture.Handler().HandleAsync(rejected with { Rows = [unmatched] }, Cancellation));

        await using var read = fixture.CreateDbContext();
        Assert.False(await read.MailboxReviewRequirements.AnyAsync(Cancellation));
        var slot = await read.ExamSessionEntries.SingleAsync(e => e.Id == created.Rows[0].EntryId, Cancellation);
        fixture.Now = fixture.Now.AddSeconds(6);
        fixture.FailInvitation = 1;
        var retry = await fixture.Handler().HandleAsync(Retry(created, 0, slot.Version), Cancellation);
        Assert.Equal(ExamEntryFailure.Invitation, Assert.Single(retry.Rows).Failure);
        Assert.Equal(MailboxReviewReason.ConflictingRecords,
            (await read.MailboxReviewRequirements.SingleAsync(Cancellation)).Reason);
    }

    [Fact]
    public async Task Failed_approval_notification_keeps_only_the_confirmed_failed_roster()
    {
        using var fixture = new ExamSessionFixture { RequiresApproval = true, FailApproval = true };
        var created = await fixture.Handler().HandleAsync(Create(2), Cancellation);
        Assert.Equal(0, created.Accepted);
        Assert.All(created.Rows, r => Assert.Equal(ExamEntryFailure.ApprovalNotification, r.Failure));
        Assert.Equal(0, fixture.Published);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(0, await read.RefTests.CountAsync(Cancellation));
        Assert.Equal(0, await read.Jobs.CountAsync(Cancellation));
        Assert.Equal(2, await read.ExamSessionEntries.CountAsync(e => e.ProtectedMatch != null, Cancellation));

        fixture.FailApproval = false;
        var retry = Retry(created, 0);
        var result = await fixture.Handler().HandleAsync(retry, Cancellation);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(RefTestStatus.PendingApproval, (await read.RefTests.SingleAsync(Cancellation)).Status);
        Assert.Equal(JobType.ApprovalNotificationEmail, (await read.Jobs.SingleAsync(Cancellation)).JobType);
    }

    [Fact]
    public async Task A_new_fixed_selection_checks_the_bank_before_resolving_even_an_unknown_title()
    {
        using var fixture = new ExamSessionFixture { FailDraw = 1 };
        var command = Create(2, ExamQuestionSelection.Fixed);
        var unknown = command with { Setup = command.Setup with { TitleId = Guid.NewGuid(), TitleName = null } };

        var error = await Assert.ThrowsAsync<FixedQuestionSelectionException>(() =>
            fixture.Handler().HandleAsync(unknown, Cancellation));
        Assert.Equal("REFTEST_QUESTIONS_UNAVAILABLE", error.Code);
        Assert.Equal(1, fixture.Draws);
        await fixture.AssertEmptyAsync();
    }

    [Fact]
    public async Task Committed_fixed_selections_survive_replay_and_entry_retry_when_new_choices_are_disabled()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 2 };
        var command = Create(2, ExamQuestionSelection.Fixed);
        var created = await fixture.Handler().HandleAsync(command, Cancellation);
        Assert.Equal(ExamEntryFailure.Invitation, created.Rows[1].Failure);
        fixture.FailInvitation = 0;
        fixture.FailDraw = 2;
        var restricted = new CreationSettings(SettingsBaseline.Default.Values with
        {
            Features = FeatureSelection.Defaults.With(SettingId.FeatureChooseQuestions, false)
        });
        var handler = fixture.Handler(settingsReader: restricted);
        var replay = await handler.HandleAsync(command, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(0, restricted.Reads);
        var recovered = await handler.HandleAsync(Retry(created, 1), Cancellation);
        Assert.Equal(1, recovered.Accepted);
        Assert.Equal(1, fixture.Draws);
        await using var read = fixture.CreateDbContext();
        var attempts = await read.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, attempt => Assert.Equal(["fixed-1", "fixed-2"], attempt.QuestionIds));
        Assert.Equal(2, await read.Jobs.CountAsync(Cancellation));
    }

    [Fact]
    public async Task Additions_reuse_fixed_draw_and_reauthorize_approval_but_replay_even_after_lock()
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(1, ExamQuestionSelection.Fixed);
        var created = await fixture.Handler().HandleAsync(command, Cancellation);
        fixture.RequiresApproval = true;
        var add = new AddExamSessionEntriesCommand(created.SessionId, Guid.NewGuid(), created.CommittedVersion, [Row()]);
        var added = await fixture.Handler().HandleAsync(add, Cancellation);

        await using var context = fixture.CreateDbContext();
        var session = await context.ExamSessions.SingleAsync(Cancellation);
        session.LockRoster(fixture.Now.UtcDateTime);
        await context.SaveChangesAsync(Cancellation);
        var replay = await fixture.Handler().HandleAsync(add, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(added.Rows.Single().EntryId, replay.Rows.Single().EntryId);
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(2, fixture.Published);
        var attempts = await context.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, a => Assert.Equal(["fixed-1", "fixed-2"], a.QuestionIds));
        Assert.Single(attempts, a => a.Status == RefTestStatus.PendingApproval);
        Assert.Equal(1, await context.Jobs.CountAsync(j => j.JobType == JobType.InvitationEmail, Cancellation));
        Assert.Equal(1, await context.Jobs.CountAsync(j => j.JobType == JobType.ApprovalNotificationEmail, Cancellation));
        await Error(ExamSessionSubmissionError.Locked, () =>
            fixture.Handler().HandleAsync(add with { RequestId = Guid.NewGuid() }, Cancellation));
    }

    [Fact]
    public async Task Replays_check_access_operation_and_keys_before_work_and_never_reapply_details()
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(2);
        var first = await fixture.Handler().HandleAsync(command, Cancellation);
        var changed = command.Rows[0] with { Participant = Participant with { FirstName = "Changed" } };
        var replay = await fixture.Handler().HandleAsync(command with { Rows = [command.Rows[1], changed] }, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(first.SessionId, replay.SessionId);
        Assert.Equal(first.Rows.ToArray(), replay.Rows.ToArray());

        await Error(ExamSessionSubmissionError.Conflict, () =>
            fixture.Handler().HandleAsync(command with { Rows = [Row()] }, Cancellation));
        await Error(ExamSessionSubmissionError.Conflict, () => fixture.Handler().HandleAsync(
            new AddExamSessionEntriesCommand(first.SessionId, command.RequestId, 1, command.Rows), Cancellation));
        fixture.Authorized = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Handler().HandleAsync(command, Cancellation));
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(2, fixture.Published);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(1, await read.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.Equal(2, await read.RefTests.CountAsync(t => t.FirstName == Participant.FirstName, Cancellation));
    }

    [Fact]
    public async Task Invalid_request_and_unavailable_shared_draw_leave_no_persisted_title_or_jobs()
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(1);
        var setup = command.Setup;
        var row = Row();
        foreach (var invalid in new[]
        {
            command with { Rows = [] },
            command with { Rows = [row, row] },
            command with { Rows = [row with { Participant = Participant with { Email = "invalid" } }] },
            command with { Rows = Create(201).Rows },
            command with { Setup = setup with { NumberOfQuestions = 201 } },
            command with { Setup = setup with { Selection = ExamQuestionSelection.RandomPerParticipant, SpecificQuestionNumbers = ["1"] } },
            command with { Setup = setup with { Selection = ExamQuestionSelection.Fixed, SpecificQuestionNumbers = new string[201] } },
            command with { Setup = setup with { TitleId = Guid.NewGuid() } }
        })
            await Error(ExamSessionSubmissionError.Invalid, () => fixture.Handler().HandleAsync(invalid, Cancellation));

        Assert.Equal(0, fixture.Draws);
        fixture.FailDraw = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Handler().HandleAsync(command, Cancellation));
        await fixture.AssertEmptyAsync();
    }

    [Fact]
    public async Task Failed_save_or_cancellation_discards_every_staged_change()
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(2);
        fixture.BeforeSave = () => throw new DbUpdateException("Injected write failure.");
        await Assert.ThrowsAsync<DbUpdateException>(() => fixture.Handler().HandleAsync(command, Cancellation));
        await fixture.AssertEmptyAsync();

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        fixture.BeforeSave = () => { cancel.Cancel(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Handler().HandleAsync(command, cancel.Token));
        await fixture.AssertEmptyAsync();
    }

    [Fact]
    public async Task Lost_commit_acknowledgement_is_resolved_in_a_fresh_context()
    {
        using var fixture = new ExamSessionFixture { LoseCommitResponse = true };
        var command = Create(2);
        var recovered = await fixture.Handler().HandleAsync(command, Cancellation);
        Assert.True(recovered.Replayed);
        Assert.Equal(2, recovered.Accepted);
        Assert.Equal(0, fixture.Published);
        await fixture.AssertSingleSubmissionAsync(2);
    }

    [Fact]
    public async Task Publication_failure_after_commit_is_recoverable_without_second_delivery()
    {
        using var fixture = new ExamSessionFixture { FailPublication = true };
        var command = Create(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Handler().HandleAsync(command, Cancellation));
        var replay = await fixture.Handler().HandleAsync(command, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(1, fixture.Published);
        await fixture.AssertSingleSubmissionAsync(1);
    }

    [Fact]
    public async Task Overlapping_submissions_with_the_same_new_title_keep_distinct_sessions()
    {
        using var fixture = new ExamSessionFixture();
        ExamSessionCreationOutcome? other = null;
        fixture.BeforeSave = async () => other = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        var first = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        Assert.NotEqual(first.SessionId, other!.SessionId);
        Assert.NotEqual(first.Rows.Single().EntryId, other.Rows.Single().EntryId);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(2, await read.ExamSessions.CountAsync(Cancellation));
        Assert.Equal(2, await read.RefTests.CountAsync(Cancellation));
        Assert.Equal(2, await read.Jobs.CountAsync(Cancellation));
    }

    [Fact]
    public async Task Losing_addition_rolls_back_its_entries_attempts_and_jobs_when_the_roster_locks()
    {
        using var fixture = new ExamSessionFixture();
        var created = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        var add = new AddExamSessionEntriesCommand(created.SessionId, Guid.NewGuid(), created.CommittedVersion, [Row()]);
        fixture.BeforeSave = async () =>
        {
            await using var other = fixture.CreateDbContext();
            var session = await other.ExamSessions.SingleAsync(Cancellation);
            session.LockRoster(fixture.Now.UtcDateTime);
            await other.SaveChangesAsync(Cancellation);
        };
        await Error(ExamSessionSubmissionError.Conflict, () => fixture.Handler().HandleAsync(add, Cancellation));
        Assert.Equal(1, fixture.Published);
        await fixture.AssertSingleSubmissionAsync(1);
    }

    [Fact]
    public async Task Competing_creations_return_the_same_winner_and_publish_once()
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(2);
        ExamSessionCreationOutcome? winner = null;
        // Interleave after both preflight reads, before the first transaction starts.
        fixture.BeforeSave = async () => winner = await fixture.Handler().HandleAsync(command, Cancellation);
        var loser = await fixture.Handler().HandleAsync(command, Cancellation);
        Assert.True(loser.Replayed);
        Assert.Equal(winner!.SessionId, loser.SessionId);
        Assert.Equal(winner.Rows.ToArray(), loser.Rows.ToArray());
        Assert.Equal(2, fixture.Published);
        await fixture.AssertSingleSubmissionAsync(2);
    }
}

/// <summary>Separate operation contexts sharing one disposable relational database and a controlled clock.</summary>
internal sealed class ExamSessionFixture : TimeProvider, IDbContextFactory<RefTestManagementContext>, IDisposable
{
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();
    private readonly IDataProtectionProvider _keys = new EphemeralDataProtectionProvider();
    private readonly RefTestManagementContext _jobContext;

    public ExamSessionFixture() => _jobContext = _database.CreateContext();

    public static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    public static RefTestParticipant Participant => new("Test", "Fixture", "fixture@example.invalid");
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
    public int Draws { get; private set; }
    public int Published { get; private set; }
    public int FailDraw { get; set; }
    public int FailInvitation { get; set; }
    public bool RequiresApproval { get; set; }
    public bool FailApproval { get; set; }
    public bool FailPublication { get; set; }
    public bool Authorized { get; set; } = true;
    public bool LoseCommitResponse { get; set; }
    public Func<Task>? BeforeSave { get; set; }

    public static ExamSessionRow Row() => new(Guid.NewGuid(), Participant);

    public static CreateExamSessionCommand Create(int count, ExamQuestionSelection mode = ExamQuestionSelection.SharedRandom) =>
        new(Guid.NewGuid(), new ExamSessionSetup("Sitting", null, "Title", 2, 30, mode,
                mode == ExamQuestionSelection.Fixed ? ["1", "2"] : [], true, false, null),
            [.. Enumerable.Range(0, count).Select(_ => Row())]);

    public static RetryExamSessionEntriesCommand Retry(ExamSessionCreationOutcome original, int index, long version = 1) =>
        new(original.SessionId, Guid.NewGuid(), [new ExamSessionRetryRow(original.Rows[index].EntryId, version, Participant)]);

    public static async Task Error(ExamSessionSubmissionError expected, Func<Task<ExamSessionCreationOutcome>> call)
    {
        var exception = await Assert.ThrowsAsync<ExamSessionSubmissionException>(call);
        Assert.Equal(expected, exception.Error);
    }

    public RefTestManagementContext CreateDbContext() => _database.CreateContext(
        new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
        new SaveHook(this), new SubmissionTransactionHook(this));

    public sealed class CreationSettings(SettingsValues? initial) : ISettingsReader
    {
        public SettingsValues? Values { get; set; } = initial;
        public int Reads { get; private set; }

        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            Reads++;
            var values = Values ?? throw new SettingsValidationException("SETTINGS_UNAVAILABLE");
            return Task.FromResult(SettingsResolver.Resolve(SettingsBaseline.Default with { Values = values },
                Reads, global::System.Collections.Immutable.ImmutableDictionary<SettingId, SettingValue>.Empty));
        }
    }

    public ExamSessionCreationHandler Handler(IDataProtectionProvider? keys = null, TimeSpan? validity = null,
        ISettingsReader? settingsReader = null,
        Func<CancellationToken, Task<ParticipantGroupAccess>>? authorizeGroups = null)
    {
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, args) =>
        {
            Draws++;
            if (Draws == FailDraw)
                throw new InvalidOperationException("Injected question service failure.");
            return method switch
            {
                nameof(IIhfRulesQuestionsService.GetRandomQuestionIdsAsync) =>
                    Task.FromResult(Enumerable.Range(1, (int)args[0]!).Select(i => $"draw-{Draws}-{i}").ToList()),
                nameof(IIhfRulesQuestionsService.GetQuestionIdsByNumberAsync) =>
                    Task.FromResult(((List<string>)args[0]!).Select(number => $"fixed-{number}").ToList()),
                _ => throw new NotSupportedException(method)
            };
        };
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (_, _) =>
        {
            Published++;
            return FailPublication ? Task.FromException(new InvalidOperationException("Publication failed.")) : Task.CompletedTask;
        };

        var jobs = new JobEnqueueService(_jobContext, new RefTestInvitationTokenProtection(_keys),
            NullLogger<JobEnqueueService>.Instance, this);
        var proxy = DispatchProxy.Create<IJobEnqueueService, RefTestAtomicMutationTests.JobEnqueueFailureProxy>();
        var invitation = 0;
        ((RefTestAtomicMutationTests.JobEnqueueFailureProxy)(object)proxy).Configure(jobs,
            FailApproval ? nameof(IJobEnqueueService.EnqueueApprovalNotificationAsync) :
                nameof(IJobEnqueueService.EnqueueInvitationEmailAsync),
            _ => FailApproval || ++invitation == FailInvitation);

        return new ExamSessionCreationHandler(questions, subscriptions, new ExamSessionRetryMatcher(keys ?? _keys), this,
            (_, _) => Authorized
                ? Task.FromResult(new ExamSessionOrganizer("Fixture", "organizer@example.invalid", RequiresApproval))
                : throw new UnauthorizedAccessException(),
            () => new EfExamSessionUnitOfWork(this, proxy, this),
            validity.HasValue ? new RefTestExpirationConfiguration { ExpirationIfNotStarted = validity.Value } : null,
            settingsReader: settingsReader ?? new CreationSettings(SettingsBaseline.Default.Values with
            {
                ValiditySeconds = validity.HasValue
                    ? checked((int)validity.Value.TotalSeconds) : SettingsBaseline.Default.Values.ValiditySeconds
            }), authorizeGroups: authorizeGroups);
    }

    public async Task AssertEmptyAsync()
    {
        await using var context = CreateDbContext();
        Assert.Equal(0, Published);
        Assert.False(await context.RefTestTitles.AnyAsync(Cancellation));
        Assert.False(await context.ExamSessions.AnyAsync(Cancellation));
        Assert.False(await context.ExamSessionSubmissions.AnyAsync(Cancellation));
        Assert.False(await context.ExamSessionEntries.AnyAsync(Cancellation));
        Assert.False(await context.RefTests.AnyAsync(Cancellation));
        Assert.False(await context.MailboxReviewRequirements.AnyAsync(Cancellation));
        Assert.False(await context.Jobs.AnyAsync(Cancellation));
        Assert.False(await context.AuditEvents.AnyAsync(Cancellation));
    }

    public async Task AssertSingleSubmissionAsync(int count)
    {
        await using var context = CreateDbContext();
        Assert.Equal(1, await context.RefTestTitles.CountAsync(Cancellation));
        Assert.Equal(1, await context.ExamSessions.CountAsync(Cancellation));
        Assert.Equal(1, await context.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.Equal(count, await context.ExamSessionEntries.CountAsync(Cancellation));
        Assert.Equal(count, await context.RefTests.CountAsync(Cancellation));
        Assert.Equal(count, await context.Jobs.CountAsync(Cancellation));
    }

    public void Dispose()
    {
        _jobContext.Dispose();
        _database.Dispose();
    }

    public class ServiceProxy : DispatchProxy
    {
        public Func<string, object?[], object> Call { get; set; } = null!;
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => Call(targetMethod!.Name, args ?? []);
    }

    private async Task RunHookAsync(CancellationToken cancellationToken)
    {
        if (BeforeSave is { } hook)
        {
            BeforeSave = null;
            await hook();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class SaveHook(ExamSessionFixture fixture) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await fixture.RunHookAsync(cancellationToken);
            return result;
        }
    }

    private sealed class SubmissionTransactionHook(ExamSessionFixture fixture) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            // Run competitors before SQLite takes the write lock for submission, expiry or first start.
            var tracker = eventData.Context?.ChangeTracker;
            if (tracker?.Entries<RefTestNoticeEvidence>().Any(e => e.State == EntityState.Modified &&
                    e.Entity.Purpose == NoticePurpose.Confirmation && e.Entity.StartedAtUtc.HasValue &&
                    !e.Property(proof => proof.StartedAtUtc).OriginalValue.HasValue) == true ||
                tracker?.Entries<ExamSessionSubmission>().Any(e => e.State == EntityState.Added) == true ||
                tracker?.Entries<ExamSessionEntry>().Any(e => e.State == EntityState.Modified &&
                    e.Entity.DomainEvents.Any(change => change.ActionName == "ExamSessionEntryRetryExpired")) == true)
                await fixture.RunHookAsync(cancellationToken);
            return result;
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (fixture.LoseCommitResponse)
                throw new InvalidOperationException("Commit response lost.");
            return Task.CompletedTask;
        }
    }
}
