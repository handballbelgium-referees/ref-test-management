using System.Data;
using System.Data.Common;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewDecisionTests
{
    private const string Address = "fixture@example.invalid";
    private static readonly DateTime Now = new(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task RepeatedExamsUseExactMailboxAndNormalizedNamesIncludingLegacyRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        var title = RefTestTitle.Create("Fixture");
        RefTest Exam(string firstName, string email) =>
            RefTest.Create(title.Id, firstName, "Marker", email, 1, 15, ["q"], false, false, now: Now);
        var legacy = Exam("synthetic  entry", Address.ToUpperInvariant());
        var unrelated = Exam("Other", "fixture+other@example.invalid");
        var incomplete = Exam("Incomplete", "legacy@example.invalid");
        db.AddRange(title, Exam("Synthetic Entry", Address), legacy, unrelated, incomplete,
            Exam("Synthetic Entry", "namesake@example.invalid"));
        foreach (var exam in new[] { legacy, unrelated, incomplete })
            db.Entry(exam).Property(t => t.EmailLookupKey).CurrentValue = null;
        db.Entry(incomplete).Property(t => t.FirstName).CurrentValue = "";
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var repeated = await MailboxReviewService.InspectAsync(db, $" {Address} ", ct);
        Assert.True(repeated.HasRecords);
        Assert.False(repeated.RequiresReview);
        Assert.False(repeated.HasRetry);
        var unknown = await MailboxReviewService.InspectAsync(db, incomplete.Email, ct);
        Assert.True(unknown.HasRecords);
        Assert.True(unknown.Conflict);
        Assert.Null(unknown.RequirementId);
        Assert.Empty(db.ChangeTracker.Entries());

        await CommitAsync(db, async () =>
        {
            var shared = await MailboxReviewService.StageAsync(db, Address, Now, ct,
                MailboxReviewReason.ConfirmedSharing);
            Assert.False(shared.Conflict);
            Assert.True(shared.RequiresReview);
            Assert.NotNull(shared.RequirementId);
        }, ct);
        Assert.True((await MailboxReviewService.InspectAsync(db, Address, ct)).RequiresReview);
        Assert.False((await MailboxReviewService.InspectAsync(db, unrelated.Email, ct)).RequiresReview);
        Assert.False((await MailboxReviewService.InspectAsync(db, "namesake@example.invalid", ct)).RequiresReview);
        Assert.Equal(MailboxReviewReason.ConfirmedSharing, (await db.MailboxReviewRequirements.SingleAsync(ct)).Reason);
    }

    [Fact]
    public async Task UnsweptGroupConflictSurvivesRemovalUntilTheLastRetainedSourceDisappears()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        var earlier = Now.AddMonths(-12).AddDays(-1);
        var expired = ParticipantGroup.Create("Earlier", earlier);
        var old = expired.Add(1, ParticipantContact.Create("Other", "Marker", Address), true, false, earlier);
        var active = ParticipantGroup.Create("Current", Now);
        var current = active.Add(1, ParticipantContact.Create("Synthetic", "Marker", Address), true, false, Now);
        db.AddRange(expired, active);
        await db.SaveChangesAsync(ct);
        var inspection = await MailboxReviewService.InspectAsync(db, Address, ct);
        Assert.True(inspection.Conflict);
        Assert.Null(inspection.RequirementId);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));

        await CommitAsync(db, async () =>
        {
            var observed = await MailboxReviewService.StageAsync(db, Address, Now, ct);
            Assert.NotNull(observed.RequirementId);
            Assert.True(expired.Expire(old.Id, old.Version, Now));
            await db.SaveChangesAsync(ct);
            await MailboxReviewService.RemoveOrphanAsync(db, Address, Now, ct);
        }, ct);
        await using var fresh = await database.Factory().CreateDbContextAsync(ct);
        var remaining = await MailboxReviewService.InspectAsync(fresh, Address, ct);
        Assert.True(remaining.HasRecords);
        Assert.False(remaining.Conflict);
        Assert.True(remaining.RequiresReview);
        Assert.NotNull(remaining.RequirementId);

        await CommitAsync(db, async () =>
        {
            active.Remove(active.Version, current.Id, current.Version, Now.AddDays(1));
            await db.SaveChangesAsync(ct);
            await MailboxReviewService.RemoveOrphanAsync(db, Address, Now.AddDays(1), ct);
        }, ct);
        var gone = await MailboxReviewService.InspectAsync(fresh, Address, ct);
        Assert.False(gone.HasRecords);
        Assert.False(gone.RequiresReview);
    }

    [Fact]
    public async Task SingleRetryAndMatchingMixedEvidenceStayUncontestedUntilAConflictingPriorContactIsKnown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        var contact = ParticipantContact.Create("Synthetic", "Marker", Address);
        var title = RefTestTitle.Create("Fixture");
        var session = ExamSession.Create(Guid.NewGuid(), "Session", title.Id,
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null), Now);
        var retry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, Now);
        retry.RecordFailure(ExamEntryFailure.Invitation, "retry-marker", TokenService.HashBytes(contact.MailboxKey), Now);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [retry], Now);
        retry.RejectMatch(Now.AddMinutes(30), Now);
        db.AddRange(title, session, retry, receipt);
        await db.SaveChangesAsync(ct);
        var only = await MailboxReviewService.InspectAsync(db, Address, ct);
        Assert.True(only.HasRetry);
        Assert.True(only.HasRecords);
        Assert.False(only.RequiresReview);

        var group = ParticipantGroup.Create("Current", Now);
        group.Add(1, contact, true, false, Now);
        db.Add(group);
        await db.SaveChangesAsync(ct);
        await CommitAsync(db, async () =>
        {
            var same = await MailboxReviewService.StageAsync(db, Address, Now, ct, priorNames: [contact.NameKey]);
            Assert.True(same.HasRetry);
            Assert.False(same.RequiresReview);
            var previous = ParticipantContact.Create("Other", "Marker", Address);
            var different = await MailboxReviewService.StageAsync(db, Address, Now, ct, priorNames: [previous.NameKey]);
            Assert.True(different.Conflict);
            Assert.NotNull(different.RequirementId);
        }, ct);
        var retained = await db.ExamSessionEntries.AsNoTracking().SingleAsync(ct);
        Assert.Equal(Now.AddMinutes(30), retained.RetryBlockedUntilUtc);
        Assert.Equal(retry.RetryExpiresAtUtc, retained.RetryExpiresAtUtc);
        Assert.Equal(retry.ProtectedMatch, retained.ProtectedMatch);
        Assert.True((await MailboxReviewService.InspectAsync(db, Address, ct)).RequiresReview);
    }

    [Fact]
    public async Task NoSourceOrUnverifiedLookupAloneCannotEstablishAPersonOrCreateADispute()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MailboxReviewService.StageAsync(db, Address, Now, ct, MailboxReviewReason.Dispute));
        await CommitAsync(db, async () =>
        {
            var empty = await MailboxReviewService.StageAsync(db, Address, Now, ct, MailboxReviewReason.Dispute);
            Assert.False(empty.HasRecords);
            Assert.False(empty.RequiresReview);
        }, ct);
        var request = PersonalDataExportRequest.Create(Address, "fixture", "protected", Now, Now.AddHours(1));
        db.Add(request);
        await db.SaveChangesAsync(ct);
        await CommitAsync(db, async () =>
        {
            var decision = await MailboxReviewService.StageAsync(db, Address, Now, ct, MailboxReviewReason.Dispute);
            Assert.False(decision.HasRecords);
            Assert.False(decision.RequiresReview);
        }, ct);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));
        Assert.True((await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(ct)).CanDeliverAt(Now));
    }

    [Fact]
    public async Task UnavailableExamEvidenceCannotFallBackToAGroupNameOrCreateADispute()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var group = ParticipantGroup.Create("Fixture", Now);
        group.Add(1, ParticipantContact.Create("Synthetic", "Marker", Address), true, false, Now);
        database.Db.Add(group);
        await database.Db.SaveChangesAsync(ct);
        await using var db = await database.Factory(new UnavailableExamSource()).CreateDbContextAsync(ct);
        await Assert.ThrowsAsync<ExamReadException>(() => MailboxReviewService.InspectAsync(db, Address, ct));
        await Assert.ThrowsAsync<ExamReadException>(() => CommitAsync(db,
            () => MailboxReviewService.StageAsync(db, Address, Now, ct), ct));
        Assert.False(await database.Db.MailboxReviewRequirements.AnyAsync(ct));
        var recovered = await MailboxReviewService.InspectAsync(database.Db, Address, ct);
        Assert.True(recovered.HasRecords);
        Assert.False(recovered.RequiresReview);
    }

    private sealed class ExamReadException : Exception { }

    private sealed class UnavailableExamSource : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(nameof(RefTestManagementContext.RefTests), StringComparison.Ordinal))
                throw new ExamReadException();
            return ValueTask.FromResult(result);
        }
    }

    internal static Task CommitAsync(RefTestManagementContext db, Func<Task> stage, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await stage();
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
}
