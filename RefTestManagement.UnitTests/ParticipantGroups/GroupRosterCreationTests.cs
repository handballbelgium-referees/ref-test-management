using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.GroupRosterAdmissionTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class GroupRosterCreationTests
{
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
