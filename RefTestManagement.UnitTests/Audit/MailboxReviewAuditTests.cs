using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewAuditTests
{
    private static readonly DateTime Now = new(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task PrivateDecisionsRecordOnlyTheActorTimeAndActionOnTheRandomReviewStream()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        const string address = "fixture@example.invalid";
        var lookup = TokenService.HashBytes(address);
        var request = PersonalDataExportRequest.Create(address, "fixture", "protected-fixture", Now, Now.AddHours(1));
        Assert.True(request.TryConfirm("fixture", Now.AddMinutes(1)));
        database.Db.PersonalDataExportRequests.Add(request);
        await database.Db.SaveChangesAsync(ct);
        database.Db.ChangeTracker.Clear();

        var accessor = new HttpContextAccessor();
        var factory = database.Factory(new AuditSaveChangesInterceptor(accessor, new AuditLogOptions()));
        var review = MailboxReviewRequirement.Raise(lookup, MailboxReviewReason.ConflictingRecords, Now.AddMinutes(2));
        await using var db = await factory.CreateDbContextAsync(ct);
        var delivery = await db.PersonalDataExportRequests.SingleAsync(ct);
        db.MailboxReviewRequirements.Add(review);
        Assert.True(delivery.HoldForReview(review.Id, Now.AddMinutes(2)));
        await db.SaveChangesAsync(ct);
        try
        {
            accessor.HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "reviewer")], "test"))
            };
            Assert.True(review.Observe(MailboxReviewReason.Dispute, Now.AddMinutes(3)));
            await db.SaveChangesAsync(ct);
            Assert.False(review.Observe(MailboxReviewReason.ConflictingRecords, Now.AddMinutes(4)));
            Assert.Equal(0, await db.SaveChangesAsync(ct));

            Assert.True(delivery.MarkPrivatelyHandled(Now.AddMinutes(5)));
            review.RecordInterruptionHandled(Now.AddMinutes(5));
            // Handling an interruption advances the decision version without renewing the deadline.
            db.Entry(review).Property(r => r.Version).IsModified = true;
            await db.SaveChangesAsync(ct);
            Assert.True(review.Retain(Now.AddMinutes(6)));
            await db.SaveChangesAsync(ct);
            review.Clear(Now.AddMinutes(7));
            db.MailboxReviewRequirements.Remove(review);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            accessor.HttpContext = null;
        }

        var events = await database.Db.AuditEvents.AsNoTracking().OrderBy(e => e.Version).ToArrayAsync(ct);
        (string Action, int Minute)[] expected =
        [
            ("Raised", 2), ("Escalated", 3), ("InterruptionHandled", 5), ("Retained", 6), ("Cleared", 7)
        ];
        Assert.Equal(expected.Length, events.Length);
        for (var i = 0; i < events.Length; i++)
        {
            var entry = events[i];
            // Inspect the complete serialized event in memory without printing sensitive values on failure.
            var serialized = JsonSerializer.Serialize(entry);
            Assert.False(serialized.Contains("fixture", StringComparison.OrdinalIgnoreCase));
            Assert.False(serialized.Contains(Convert.ToHexString(lookup), StringComparison.OrdinalIgnoreCase));
            Assert.False(serialized.Contains(Convert.ToBase64String(lookup), StringComparison.Ordinal));
            Assert.False(serialized.Contains(request.Id.ToString(), StringComparison.OrdinalIgnoreCase));
            Assert.Equal(review.Id.ToString(), entry.StreamId);
            Assert.Equal(i + 1, entry.Version);
            Assert.Equal("MailboxReview" + expected[i].Action, entry.Type);
            Assert.Equal(Now.AddMinutes(expected[i].Minute), entry.Timestamp);
            Assert.Equal(i == 0 ? "System" : "reviewer", entry.ActorName);
            Assert.Empty(entry.ActorEmail);
            Assert.Null(entry.Data);
            using var headers = JsonDocument.Parse(entry.Headers!);
            var header = Assert.Single(headers.RootElement.EnumerateObject());
            Assert.Equal("entityType", header.Name);
            Assert.Equal(nameof(MailboxReviewRequirement), header.Value.GetString());
        }
        Assert.False(await database.Db.MailboxReviewRequirements.AnyAsync(ct));
    }

    [Fact]
    public async Task FailedAuditWriteRollsBackClearanceAndLeavesTheOriginalDecisionIntact()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var audit = new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions());
        var marker = MailboxReviewRequirement.Raise(TokenService.HashBytes("fixture@example.invalid"),
            MailboxReviewReason.ConfirmedSharing, Now);
        await using (var seed = await database.Factory(audit).CreateDbContextAsync(ct))
        {
            seed.MailboxReviewRequirements.Add(marker);
            await seed.SaveChangesAsync(ct);
        }

        await using (var write = await database.Factory(audit, new DuplicateVersion()).CreateDbContextAsync(ct))
        {
            var stored = await write.MailboxReviewRequirements.SingleAsync(ct);
            stored.Clear(Now.AddMinutes(1));
            write.MailboxReviewRequirements.Remove(stored);
            await Assert.ThrowsAsync<DbUpdateException>(() => write.SaveChangesAsync(ct));
        }

        Assert.Equal(marker.Id, await database.Db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(ct));
        Assert.Equal("MailboxReviewRaised", await database.Db.AuditEvents.Select(e => e.Type).SingleAsync(ct));
    }

    private sealed class DuplicateVersion : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            // Cause a real database stream/version constraint failure on the same save as clearance.
            var audit = Assert.Single(eventData.Context!.ChangeTracker.Entries<AuditEvent>());
            audit.Property(e => e.Version).CurrentValue = 1;
            return ValueTask.FromResult(result);
        }
    }
}
