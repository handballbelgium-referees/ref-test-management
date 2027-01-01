using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Application.Privacy.MailboxReviewAction;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewCommandTests
{
    private const string Address = "fixture@example.invalid";
    private const string Other = "other@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Fixture(TemplateDatabase database)
    {
        private readonly HttpContextAccessor _accessor = new();
        private readonly EphemeralDataProtectionProvider _keys = new();
        internal GroupStoreFixture Clock { get; } = new(database)
        {
            Now = new DateTime(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc)
        };

        internal MailboxReviewCaller Caller(string identity = "owner-session")
        {
            var protector = _keys.CreateProtector("MailboxReviewCommandTests");
            return new(identity, _ => Task.FromResult(true), text => protector.Protect(text), text => protector.Unprotect(text));
        }

        internal async Task<RefTest> SeedAsync()
        {
            var title = RefTestTitle.Create("Fixture");
            var exam = RefTest.Create(title.Id, "Synthetic", "Entry", Address, 1, 15, ["q"], false, false, now: Clock.Now);
            database.Db.AddRange(title, exam);
            await database.Db.SaveChangesAsync(Ct);
            database.Db.ChangeTracker.Clear();
            return exam;
        }

        private MailboxReviewHandler Handler() => new(new EfMailboxReviewStore(database.Factory(
            new AuditSaveChangesInterceptor(_accessor, new AuditLogOptions()))), Clock);

        internal Task<MailboxReviewReply> PreviewAsync(MailboxReviewAction action, string email = Address,
            MailboxReviewCaller? caller = null) =>
            Handler().PreviewAsync(email, action, caller ?? Caller(), Ct);

        internal async Task<string> ConfirmationAsync(MailboxReviewAction action, MailboxReviewCaller? caller = null)
        {
            var preview = await PreviewAsync(action, caller: caller);
            Assert.Null(preview.ErrorCode);
            Assert.Contains(action, preview.AvailableActions);
            Assert.False(string.IsNullOrWhiteSpace(preview.Confirmation));
            Assert.False(JsonSerializer.Serialize(preview).Contains(Address, StringComparison.OrdinalIgnoreCase));
            return preview.Confirmation!;
        }

        internal async Task<MailboxReviewReply> ApplyAsync(MailboxReviewAction action, string token,
            MailboxReviewCaller? caller = null, string email = Address, bool recorded = true, bool? resolved = null)
        {
            var reviewer = caller ?? Caller();
            try
            {
                _accessor.HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([
                        new Claim(ClaimTypes.Name, reviewer.Identity == "owner-session" ? "owner" : "deputy")], "test"))
                };
                return await Handler().ApplyAsync(email, action, token, recorded, resolved ?? action == Clear, reviewer, Ct);
            }
            finally
            {
                _accessor.HttpContext = null;
            }
        }

        internal async Task DecideAsync(MailboxReviewAction action, MailboxReviewCaller? caller = null)
        {
            var confirmation = await ConfirmationAsync(action, caller);
            var reply = await ApplyAsync(action, confirmation, caller);
            Assert.Null(reply.ErrorCode);
            Assert.Empty(reply.AvailableActions);
            Assert.Null(reply.Confirmation);
        }

        internal async Task RequestExportAsync()
        {
            await using var db = await database.Factory().CreateDbContextAsync(Ct);
            var queue = new JobEnqueueService(db, new RefTestInvitationTokenProtection(_keys),
                NullLogger<JobEnqueueService>.Instance);
            var service = new PersonalDataExportRequestService(db, queue, new PersonalDataExportKeyProtection(_keys),
                new(), NullLogger<PersonalDataExportRequestService>.Instance);
            await service.RequestAsync(Address, Ct);
        }
    }

    [Fact]
    public async Task OnlyAnExactAddressWithARetainedSourceCanReceiveAProtectedDisputePreview()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        await fixture.SeedAsync();
        foreach (var invalid in new[] { "", "fixture", "person <fixture@example.invalid>", $"{Address}, {Other}",
                     $"{Address};{Other}", $"{Address}\n{Other}", new string('a', 256) + "@example.invalid" })
        {
            var rejected = await fixture.PreviewAsync(RecordDispute, invalid);
            Assert.Equal("INVALID_INPUT", rejected.ErrorCode);
            Assert.Null(rejected.Confirmation);
        }
        var none = await fixture.PreviewAsync(RecordDispute, Other);
        Assert.Equal("NOT_AVAILABLE", none.ErrorCode);
        Assert.Empty(none.AvailableActions);
        Assert.Null(none.Confirmation);
        var invalidAction = await fixture.PreviewAsync((MailboxReviewAction)99);
        Assert.Equal("INVALID_INPUT", invalidAction.ErrorCode);
        var allowed = await fixture.ConfirmationAsync(RecordDispute);
        Assert.False(allowed.Contains(Address, StringComparison.OrdinalIgnoreCase));
        Assert.False(await database.Db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.False(await database.Db.AuditEvents.AnyAsync(Ct));
    }

    [Fact]
    public async Task ConfirmationsBindActorSessionAddressActionAndFiveMinuteLifetimeAndCannotBeReused()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        await fixture.SeedAsync();
        var token = await fixture.ConfirmationAsync(RecordDispute);
        foreach (var caller in new[] { fixture.Caller("deputy-session"), fixture.Caller("owner-new-session"),
                     new Fixture(database).Caller() })
            Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, token, caller)).ErrorCode);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, token, email: Other)).ErrorCode);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(Clear, token)).ErrorCode);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, token[..^8])).ErrorCode);
        Assert.Equal("INVALID_INPUT", (await fixture.ApplyAsync(RecordDispute, token, recorded: false)).ErrorCode);
        Assert.Equal("INVALID_INPUT", (await fixture.ApplyAsync(RecordDispute, token, resolved: true)).ErrorCode);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(5);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, token)).ErrorCode);
        Assert.False(await database.Db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.False(await database.Db.AuditEvents.AnyAsync(Ct));

        var current = await fixture.ConfirmationAsync(RecordDispute);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(5).AddSeconds(-1);
        Assert.Null((await fixture.ApplyAsync(RecordDispute, current, email: Address.ToUpperInvariant())).ErrorCode);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, current)).ErrorCode);
        Assert.Equal(1, await database.Db.MailboxReviewRequirements.CountAsync(Ct));
        var audit = await database.Db.AuditEvents.SingleAsync(Ct);
        Assert.Equal("MailboxReviewRaised", audit.Type);
        Assert.Equal("owner", audit.ActorName);
        Assert.Null(audit.Data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationOrProviderFailureAtCommitLeavesNoAuditHoldOrRevokedChallenge(bool outage)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        await fixture.SeedAsync();
        var db = database.Db;
        var pending = PersonalDataExportRequest.Create(Address, "pending", "protected", fixture.Clock.Now,
            fixture.Clock.Now.AddHours(1));
        db.Add(pending);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var token = await fixture.ConfirmationAsync(RecordDispute);
        var checks = 0;
        var caller = fixture.Caller() with
        {
            Granted = _ => ++checks == 1 ? Task.FromResult(true) : outage
                ? Task.FromException<bool>(new InvalidOperationException("Simulated provider outage."))
                : Task.FromResult(false)
        };
        var denied = await fixture.ApplyAsync(RecordDispute, token, caller);
        Assert.True(checks >= 2);
        Assert.Equal(outage ? "REVIEW_UNAVAILABLE" : "FORBIDDEN", denied.ErrorCode);
        Assert.Empty(denied.AvailableActions);
        Assert.Null(denied.Confirmation);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.False(await db.AuditEvents.AnyAsync(Ct));
        Assert.True((await db.PersonalDataExportRequests.SingleAsync(Ct)).CanDeliverAt(fixture.Clock.Now));
        var hidden = await fixture.PreviewAsync(RecordDispute, caller: caller);
        Assert.Equal(denied.ErrorCode, hidden.ErrorCode);
        Assert.Null(hidden.Confirmation);
    }

    [Fact]
    public async Task RepeatedReportsNeverRenewTheLeapDayDeadlineAndOnlyOneReviewerCanRetain()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        await fixture.SeedAsync();
        var db = database.Db;
        var raised = fixture.Clock.Now;
        await fixture.DecideAsync(RecordDispute);
        fixture.Clock.Now = raised.AddMonths(3);
        var repeated = await fixture.PreviewAsync(RecordDispute);
        Assert.Equal("NOT_AVAILABLE", repeated.ErrorCode);
        Assert.Null(repeated.Confirmation);
        Assert.Equal(raised, repeated.RaisedAtUtc);
        Assert.Equal(new DateTime(2029, 2, 28, 12, 0, 0, DateTimeKind.Utc), repeated.ReviewDueAtUtc);
        fixture.Clock.Now = raised.AddMonths(12).AddDays(1);
        var owner = await fixture.ConfirmationAsync(Retain);
        var deputy = fixture.Caller("deputy-session");
        var rival = await fixture.ConfirmationAsync(Retain, deputy);
        Assert.Equal("INVALID_INPUT", (await fixture.ApplyAsync(Retain, owner, recorded: false)).ErrorCode);
        Assert.Null((await fixture.ApplyAsync(Retain, rival, deputy)).ErrorCode);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(Retain, owner)).ErrorCode);
        var retained = await db.MailboxReviewRequirements.SingleAsync(Ct);
        Assert.Equal(raised, retained.RaisedAtUtc);
        Assert.Equal(fixture.Clock.Now.AddMonths(12), retained.ReviewDueAtUtc);
        var renewal = await db.AuditEvents.SingleAsync(e => e.Type == "MailboxReviewRetained", Ct);
        Assert.Equal("deputy", renewal.ActorName);
        Assert.Null(renewal.Data);
    }

    [Fact]
    public async Task RemovingAndRecreatingTheRequirementCannotReviveEitherEarlierConfirmation()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        await fixture.SeedAsync();
        var db = database.Db;
        var firstReport = await fixture.ConfirmationAsync(RecordDispute);
        Assert.Null((await fixture.ApplyAsync(RecordDispute, firstReport)).ErrorCode);
        var original = await db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(Ct);
        var firstClear = await fixture.ConfirmationAsync(Clear);
        Assert.Equal("INVALID_INPUT", (await fixture.ApplyAsync(Clear, firstClear, recorded: false)).ErrorCode);
        Assert.Equal("INVALID_INPUT", (await fixture.ApplyAsync(Clear, firstClear, resolved: false)).ErrorCode);
        Assert.Null((await fixture.ApplyAsync(Clear, firstClear)).ErrorCode);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));

        // The same instant, mailbox and sources can recur. Neither consumed token may be replayed.
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, firstReport)).ErrorCode);
        await fixture.DecideAsync(RecordDispute);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(Clear, firstClear)).ErrorCode);
        Assert.NotEqual(original, await db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(Ct));
        Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", Ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewCleared", Ct));
    }

    [Fact]
    public async Task EvenANonConflictingSourceAdditionOrRevisionInvalidatesAnEarlierPreview()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var exam = await fixture.SeedAsync();
        var db = database.Db;
        var beforeAddition = await fixture.ConfirmationAsync(RecordDispute);
        var group = ParticipantGroup.Create("Fixture", fixture.Clock.Now);
        var member = group.Add(1, ParticipantContact.Create(exam.FirstName, exam.LastName, Address),
            true, false, fixture.Clock.Now);
        db.Add(group);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, beforeAddition)).ErrorCode);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        await fixture.DecideAsync(RecordDispute);
        var beforeRenewal = await fixture.ConfirmationAsync(Clear);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(1);
        await fixture.Clock.Store().ChangeAsync(new(new(group.Id, group.Version), ParticipantGroupChange.Renewed,
            Member: new(member.Id, member.Version), StorageAuthorized: true), Ct);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(Clear, beforeRenewal)).ErrorCode);
        Assert.True(await db.MailboxReviewRequirements.AnyAsync(Ct));
        await fixture.DecideAsync(Clear);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
    }

    [Fact]
    public async Task ANewMailboxWithdrawalAndItsSubsequentClaimEachInvalidateAProtectedDisputePreview()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var exam = await fixture.SeedAsync();
        var db = database.Db;
        var beforeWithdrawal = await fixture.ConfirmationAsync(RecordDispute);
        var batch = PrivacyWithdrawalBatch.Create(fixture.Clock.Now, 1);
        var target = PrivacyWithdrawalBatchTarget.Create(batch.Id, exam.Id, PrivacyWithdrawalAuthority.Mailbox);
        db.AddRange(batch, target);
        await db.SaveChangesAsync(Ct);
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, beforeWithdrawal)).ErrorCode);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));

        var beforeClaim = await fixture.ConfirmationAsync(RecordDispute);
        var previousVersion = target.Version;
        Assert.True(target.TryStartAttempt(fixture.Clock.Now));
        Assert.True(target.MarkErasureStarted(fixture.Clock.Now));
        await db.SaveChangesAsync(Ct);
        Assert.True(target.Version > previousVersion);
        db.ChangeTracker.Clear();
        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(RecordDispute, beforeClaim)).ErrorCode);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.False(await db.AuditEvents.AnyAsync(Ct));
        var untouched = await db.PrivacyWithdrawalBatchTargets.AsNoTracking().SingleAsync(Ct);
        Assert.Null(untouched.MailboxReviewRequirementId);
        Assert.Equal(1, untouched.AttemptCount);

        await fixture.DecideAsync(RecordDispute);
        var held = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        Assert.NotNull(held.MailboxReviewRequirementId);
        Assert.NotNull(held.HeldAtUtc);
        Assert.Equal(0, held.AttemptCount);
    }

    [Fact]
    public async Task PrivateAcknowledgementReleasesOnlyTheOldestInterruptionAndNeverExecutesItsWork()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        var exam = await fixture.SeedAsync();
        var db = database.Db;
        await fixture.DecideAsync(RecordDispute);
        var earlierClear = await fixture.ConfirmationAsync(Clear);
        var marker = await db.MailboxReviewRequirements.AsNoTracking().SingleAsync(Ct);
        var now = fixture.Clock.Now;
        var first = now.AddMinutes(-3);
        var second = now.AddMinutes(-2);
        var third = now.AddMinutes(-1);
        var export = PersonalDataExportRequest.Create(Address, "export", "protected", first, now.AddHours(1));
        Assert.True(export.TryConfirm("export", first));
        Assert.True(export.HoldForReview(marker.Id, now));
        var challenge = PrivacyWithdrawalChallenge.Create(Address,
            PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(Address)),
            "withdraw", "protected", second, now.AddHours(1), 1);
        Assert.True(challenge.TryConfirm("withdraw", second));
        challenge.HoldVerifiedRequest(marker.Id);
        var batch = PrivacyWithdrawalBatch.Create(third, 1);
        var target = PrivacyWithdrawalBatchTarget.Create(batch.Id, exam.Id, PrivacyWithdrawalAuthority.Mailbox);
        Assert.True(target.HoldForReview(marker.Id, now));
        db.AddRange(export, challenge, batch, target);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(Clear, earlierClear)).ErrorCode);
        var heldLookup = PrivacyWithdrawalChallenge.HeldLookup(marker.Id);
        var times = new[] { first, second, third };
        for (var index = 0; index < times.Length; index++)
        {
            var refused = await fixture.PreviewAsync(Clear);
            Assert.Equal("NOT_AVAILABLE", refused.ErrorCode);
            Assert.DoesNotContain(Clear, refused.AvailableActions);
            Assert.Null(refused.Confirmation);
            var preview = await fixture.PreviewAsync(Acknowledge);
            Assert.Null(preview.ErrorCode);
            Assert.Equal(index == 0 ? MailboxInterruptionKind.Export : MailboxInterruptionKind.Withdrawal, preview.Interruption);
            Assert.Equal(times[index], preview.ReceivedAtUtc);
            var confirmation = Assert.IsType<string>(preview.Confirmation);
            Assert.Equal("INVALID_INPUT", (await fixture.ApplyAsync(Acknowledge, confirmation, recorded: false)).ErrorCode);
            Assert.Null((await fixture.ApplyAsync(Acknowledge, confirmation)).ErrorCode);
            Assert.Equal("INVALID_PREVIEW", (await fixture.ApplyAsync(Acknowledge, confirmation)).ErrorCode);
            var saved = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
            Assert.NotNull(saved.PrivatelyHandledAtUtc);
            Assert.Null(saved.MailboxReviewRequirementId);
            Assert.Equal(index == 0, await db.PrivacyWithdrawalChallenges.AnyAsync(c => c.NormalizedEmailHash == heldLookup, Ct));
            var withdrawal = await db.PrivacyWithdrawalBatchTargets.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(index < 2, withdrawal.MailboxReviewRequirementId.HasValue);
            Assert.Equal(index == 2, withdrawal.PrivatelyHandledAtUtc.HasValue);
            Assert.Null(withdrawal.CompletedAt);
            Assert.Equal(0, withdrawal.AttemptCount);
            Assert.Equal(marker.ReviewDueAtUtc, await db.MailboxReviewRequirements.Select(m => m.ReviewDueAtUtc).SingleAsync(Ct));
        }
        Assert.Equal("NOT_AVAILABLE", (await fixture.PreviewAsync(Acknowledge)).ErrorCode);
        Assert.Equal(3, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewInterruptionHandled" &&
            e.ActorName == "owner" && e.Data == null, Ct));
        Assert.False(await db.Jobs.AnyAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(t => t.IsAnonymized, Ct));
        await fixture.DecideAsync(Clear);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
    }

    [Fact]
    public async Task ActiveConflictBlocksClearAndResolutionStillRequiresANewParticipantChallenge()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var fixture = new Fixture(database);
        await fixture.SeedAsync();
        var db = database.Db;
        await fixture.RequestExportAsync();
        var original = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.NotNull(original.KeyHash);
        await fixture.DecideAsync(RecordDispute);
        var group = ParticipantGroup.Create("Conflict", fixture.Clock.Now);
        group.Add(1, ParticipantContact.Create("Other", "Entry", Address), true, false, fixture.Clock.Now);
        db.Add(group);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var unavailable = await fixture.PreviewAsync(Clear);
        Assert.Equal("NOT_AVAILABLE", unavailable.ErrorCode);
        Assert.Null(unavailable.Confirmation);
        await fixture.Clock.Store().ChangeAsync(new(new(group.Id, group.Version), ParticipantGroupChange.Retired), Ct);
        await fixture.RequestExportAsync();
        var retired = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(original.Id, retired.Id);
        Assert.Empty(retired.Email);
        Assert.Null(retired.KeyHash);
        Assert.Null(retired.ProtectedDeliveryKey);
        await fixture.DecideAsync(Clear);
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(r => r.KeyHash != null, Ct));
        await fixture.RequestExportAsync();
        var fresh = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(r => r.KeyHash != null, Ct);
        Assert.NotEqual(original.Id, fresh.Id);
        Assert.True(fresh.KeyHash != original.KeyHash);
        Assert.Null(fresh.VerifiedAt);
    }
}
