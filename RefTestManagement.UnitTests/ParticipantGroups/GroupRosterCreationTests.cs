using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.GroupRosterAdmissionTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class GroupRosterCreationTests
{
    [Theory]
    [InlineData(true, true, 2)]
    [InlineData(true, true, 1)]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public async Task StandaloneCreationPersistsOnlyAcceptedMailboxEvidence(
        bool useGroup, bool shared, int failedInvitations)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var clock = new GroupStoreFixture(database);
        var title = RefTestTitle.Create("Fixture");
        database.Db.Add(title);
        var first = new RefTestParticipant("First", "Fixture", "first@example.invalid");
        var second = shared ? first with { FirstName = "Second" } : first with { Email = "other@example.invalid" };
        GroupRosterSelection? selection = null;
        if (useGroup)
        {
            // If both shared rows fail, the original group is the only retained source at this address.
            var group = ParticipantGroup.Create("Fixture", clock.Now);
            var source = failedInvitations == 2
                ? ParticipantContact.Create(second.FirstName, second.LastName, second.Email)
                : ParticipantContact.Create("Source", "Entry", "source@example.invalid");
            var member = group.Add(1, source, true, false, clock.Now);
            database.Db.Add(group);
            var binding = new GroupRosterBinding(new(1), new(group.Id, group.Version), new(member.Id, member.Version));
            var resolution = new RosterResolution(shared ? RosterValidation.SharedMailbox : RosterValidation.Namesake,
                [new(new(0), first), new(new(1), second)]);
            selection = new([binding], [resolution]);
        }
        await database.Db.SaveChangesAsync(ct);
        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        await using var db = await factory.CreateDbContextAsync(ct);
        var jobs = new JobEnqueueService(db, new InvitationProtection(failedInvitations),
            NullLogger<JobEnqueueService>.Instance, clock);
        var work = new EfRefTestUnitOfWork(db, jobs, clock);
        var (subscriptions, events) = CreateRefTestsHandlerTests.SubscriptionCounter.Create();
        var handler = new CreateRefTestsHandler(new CreateRefTestsHandlerTests.FakeQuestions(), subscriptions, clock,
            new CreationSettings(useGroup ? Enabled : SettingsBaseline.Default.Values),
            authorizeGroups: _ => Task.FromResult(Creator));
        RefTestParticipant[] rows = failedInvitations == 2
            ? [first, second, new("Unrelated", "Entry", "other@example.invalid")] : [first, second];
        var command = CreateRefTestsHandlerTests.Command(participants: rows) with
        {
            TitleId = title.Id, GroupRoster = selection
        };
        var result = await handler.HandleAsync(command, work, ct);
        Assert.Equal(failedInvitations, result.Failures.Count);
        Assert.All(result.Failures, failure => Assert.Equal(CreateRefTestsFailureStage.Invitation, failure.Stage));
        if (failedInvitations == 1) Assert.Equal(1, result.Failures[0].InputIndex);
        if (failedInvitations == 2) Assert.True(Assert.Single(result.Created).Email == rows[2].Email);
        Assert.Equal(rows.Length - failedInvitations, result.Created.Count);
        Assert.Equal(result.Created.Count, events.Created);
        Assert.Equal(result.Created.Count, await database.Db.RefTests.CountAsync(ct));
        Assert.Equal(result.Created.Count, await database.Db.Jobs.CountAsync(ct));
        Assert.Equal(shared ? 1 : 0, await database.Db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", ct));
        if (!shared)
        {
            Assert.False(await database.Db.MailboxReviewRequirements.AnyAsync(ct));
            return;
        }
        var requirement = await database.Db.MailboxReviewRequirements.SingleAsync(ct);
        var expected = TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(first.Email));
        Assert.True(expected.SequenceEqual(requirement.EmailLookupKey));
        Assert.Equal(useGroup ? MailboxReviewReason.ConfirmedSharing : MailboxReviewReason.ConflictingRecords,
            requirement.Reason);
    }

    private sealed class InvitationProtection(int failures) : IRefTestInvitationTokenProtection
    {
        private readonly RefTestInvitationTokenProtection _inner = new(new EphemeralDataProtectionProvider());
        private int _calls;

        public string Protect(string token)
        {
            _calls++;
            if (failures == 2 && _calls <= 2 || failures == 1 && _calls == 2)
                throw new InvalidOperationException("Simulated invitation failure.");
            return _inner.Protect(token);
        }

        public string Unprotect(string protectedToken) => _inner.Unprotect(protectedToken);
    }

    private static async Task<GroupRosterBinding> SourceAsync(ExamSessionFixture fixture, ExamSessionRow row)
    {
        var now = fixture.Now.UtcDateTime;
        var group = ParticipantGroup.Create("Original group", now);
        var member = group.Add(group.Version, ParticipantContact.Create("Original", "Entry", "old@example.invalid"),
            true, false, now);
        await using var db = fixture.CreateDbContext();
        db.ParticipantGroups.Add(group);
        await db.SaveChangesAsync(Cancellation);
        return new GroupRosterBinding(new(RowKey: row.RowKey), new(group.Id, group.Version),
            new(member.Id, member.Version));
    }

    private static async Task RetireAsync(ExamSessionFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        var group = await db.ParticipantGroups.Include(g => g.Members).SingleAsync(Cancellation);
        group.Retire(group.Version, fixture.Now.UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
    }

    [Theory]
    [InlineData("missing authorization", GroupRosterException.Unavailable)]
    [InlineData("standalone only", GroupRosterException.Unavailable)]
    [InlineData("stale", GroupRosterException.Stale)]
    [InlineData("ordinal", GroupRosterException.ReviewRequired)]
    [InlineData("manual duplicate", GroupRosterException.ReviewRequired)]
    public async Task InvalidSessionSelectionsNeverReachTheQuestionBankOrTitle(string problem, string expected)
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(problem == "manual duplicate" ? 2 : 1, ExamQuestionSelection.Fixed);
        var source = Bind(problem == "ordinal" ? new(0) : new(RowKey: command.Rows[0].RowKey));
        command = command with
        {
            GroupRoster = new([source]),
            Setup = command.Setup with { TitleId = Guid.NewGuid(), TitleName = null }
        };
        var handler = fixture.Handler(settingsReader: new CreationSettings(Enabled),
            authorizeGroups: problem == "missing authorization" ? null :
                _ => Task.FromResult(Creator with { CreateSession = problem != "standalone only" }));
        var error = await Assert.ThrowsAsync<GroupRosterException>(() => handler.HandleAsync(command, Cancellation));
        Assert.Equal(expected, error.Code);
        if (problem == "manual duplicate")
        {
            var duplicate = Assert.Single(error.Problems);
            Assert.Equal(RosterValidation.Duplicate, duplicate.Code);
            Assert.Equal([0, 1], duplicate.Positions.ToArray());
        }
        if (problem == "ordinal")
            Assert.Equal(GroupRosterSelection.InvalidBinding, Assert.Single(error.Problems).Code);
        Assert.Equal(0, fixture.Draws);
        await fixture.AssertEmptyAsync();
    }

    [Fact]
    public async Task SessionKeepsCorrectedCopiesAndReplaysAnAuthorizedReceiptAfterGroupRetirement()
    {
        using var fixture = new ExamSessionFixture();
        var manual = Row();
        var corrected = Row() with { Participant = Participant with { FirstName = "Corrected" } };
        var binding = await SourceAsync(fixture, corrected);
        var resolution = new RosterResolution(RosterValidation.SharedMailbox,
            [new(binding.Row, corrected.Participant), new(new(RowKey: manual.RowKey), manual.Participant)]);
        var command = Create(2) with
        {
            Rows = [manual, corrected],
            GroupRoster = new([binding], [resolution])
        };
        var reads = 0;
        var handler = fixture.Handler(settingsReader: new CreationSettings(Enabled), authorizeGroups: _ =>
        {
            reads++;
            return Task.FromResult(Creator);
        });
        var created = await handler.HandleAsync(command, Cancellation);
        Assert.Equal(2, created.Accepted);
        Assert.Equal(2, reads);
        await using (var read = fixture.CreateDbContext())
        {
            var stored = await read.ParticipantGroupMembers.SingleAsync(Cancellation);
            Assert.Equal("old@example.invalid", stored.Email);
            Assert.Equal(binding.Member.Version, stored.Version);
            Assert.Equal(binding.Group.Version, await read.ParticipantGroups.Select(g => g.Version).SingleAsync(Cancellation));
        }
        await RetireAsync(fixture);

        var settings = new CreationSettings(SettingsBaseline.Default.Values);
        var after = fixture.Handler(settingsReader: settings,
            authorizeGroups: _ => throw new InvalidOperationException("Replayed group admission"));
        var replay = await after.HandleAsync(command with { Rows = [corrected, manual] }, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(created.SessionId, replay.SessionId);
        Assert.Equal(created.Rows.ToArray(), replay.Rows.ToArray());
        await Error(ExamSessionSubmissionError.Conflict, () =>
            after.HandleAsync(command with { Rows = [corrected, Row()] }, Cancellation));
        fixture.Authorized = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => after.HandleAsync(command, Cancellation));
        Assert.Equal(0, settings.Reads);
        fixture.Authorized = true;
        var refusal = await Assert.ThrowsAsync<GroupRosterException>(() => fixture.Handler(settingsReader: settings,
            authorizeGroups: _ => Task.FromResult(Creator)).HandleAsync(command with { RequestId = Guid.NewGuid() }, Cancellation));
        Assert.Equal(GroupRosterException.Unavailable, refusal.Code);
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(2, fixture.Published);
        await fixture.AssertSingleSubmissionAsync(2);
        await using var db = fixture.CreateDbContext();
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(Cancellation));
        var attempt = await db.RefTests.SingleAsync(t => t.FirstName == "Corrected", Cancellation);
        Assert.Equal(corrected.Participant.Email, attempt.Email);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdditionsAndFailedEntryRecoveryNeverReadmitTheOriginalSource(bool expired)
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var command = Create(1);
        var source = await SourceAsync(fixture, command.Rows[0]);
        var created = await fixture.Handler(settingsReader: new CreationSettings(Enabled),
            authorizeGroups: _ => Task.FromResult(Creator))
            .HandleAsync(command with { GroupRoster = new([source]) }, Cancellation);
        Assert.Equal(ExamEntryFailure.Invitation, Assert.Single(created.Rows).Failure);
        await RetireAsync(fixture);
        fixture.FailInvitation = 0;
        var handler = fixture.Handler(authorizeGroups: _ => throw new InvalidOperationException("Unexpected group access"));
        var addition = await handler.HandleAsync(new AddExamSessionEntriesCommand(created.SessionId, Guid.NewGuid(),
            created.CommittedVersion, [Row()]), Cancellation);
        Assert.Equal(1, addition.Accepted);
        var retry = Retry(created, 0);
        if (expired)
        {
            fixture.Now = fixture.Now.AddDays(7);
            await Error(ExamSessionSubmissionError.RetryUnavailable, () => handler.HandleAsync(retry, Cancellation));
        }
        else
        {
            var recovered = await handler.HandleAsync(retry, Cancellation);
            Assert.Equal(1, recovered.Accepted);
            Assert.True((await handler.HandleAsync(retry, Cancellation)).Replayed);
        }
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(expired ? 1 : 2, fixture.Published);
        await using var db = fixture.CreateDbContext();
        Assert.Equal(expired ? 1 : 2, await db.RefTests.CountAsync(Cancellation));
        Assert.Equal(expired ? 1 : 2, await db.Jobs.CountAsync(Cancellation));
        Assert.Equal(expired ? 2 : 3, await db.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(Cancellation));
    }

    private sealed class CompetingSettingsRead(Func<CancellationToken, Task> commit) : ISettingsReader
    {
        public async Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            await commit(ct);
            throw new SettingsValidationException("SETTINGS_UNAVAILABLE");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentReceiptWinsOverOutageOrRevocationDuringInitialAdmission(bool outage)
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(1);
        var source = await SourceAsync(fixture, command.Rows[0]);
        command = command with { GroupRoster = new([source]) };
        var winner = fixture.Handler(settingsReader: new CreationSettings(Enabled),
            authorizeGroups: _ => Task.FromResult(Creator));
        ExamSessionCreationOutcome? committed = null;
        async Task Commit(CancellationToken token) => committed = await winner.HandleAsync(command, token);
        ISettingsReader settings = outage ? new CompetingSettingsRead(Commit) : new CreationSettings(Enabled);
        var contender = fixture.Handler(settingsReader: settings, authorizeGroups: async token =>
        {
            Assert.False(outage);
            await Commit(token);
            return Creator with { View = false };
        });
        var recovered = await contender.HandleAsync(command, Cancellation);
        Assert.NotNull(committed);
        Assert.True(recovered.Replayed);
        Assert.Equal(committed.SessionId, recovered.SessionId);
        Assert.Equal(committed.Rows.ToArray(), recovered.Rows.ToArray());
        Assert.Equal(1, fixture.Draws);
        Assert.Equal(1, fixture.Published);
        await fixture.AssertSingleSubmissionAsync(1);
    }
}
