using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class DeliveryStatusTests
{
    private sealed class Factory(SqliteTestDatabase db) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => db.CreateContext();
    }

    [Fact]
    public async Task BatchReportsAcceptedAndFailedSeparatelyAndRetainsEvidenceAfterCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var factory = new Factory(db);
        var title = RefTestTitle.Create("Test");
        context.RefTestTitles.Add(title);
        var tests = Enumerable.Range(0, 2).Select(_ => RefTest.Create(title.Id, "Test", "Fixture",
            "test@example.invalid", 1, 30, ["q"], true, false)).ToArray();
        context.RefTests.AddRange(tests);
        var ids = tests.Select(x => x.Id).ToArray();
        var jobs = ids.Select(id => Job.Create(JobType.InvitationEmail, "{}", refTestId: id)).ToArray();
        context.Jobs.AddRange(jobs);
        await context.SaveChangesAsync(ct);
        var pending = await DeliveryStatusDataLoader.GetDeliveryById(ids, factory, ct);
        Assert.All(pending.Values, x => Assert.Equal("queued", x.Invitation));
        tests[0].SendInvitation();
        jobs[0].MarkAsCompleted();
        jobs[1].MarkAsPermanentlyFailed("fixture");
        await context.SaveChangesAsync(ct);
        var done = await DeliveryStatusDataLoader.GetDeliveryById(ids, factory, ct);
        Assert.Equal("accepted", done[ids[0]].Invitation);
        Assert.Equal("failed", done[ids[1]].Invitation);
        context.Jobs.RemoveRange(jobs);
        await context.SaveChangesAsync(ct);
        var cleaned = await DeliveryStatusDataLoader.GetDeliveryById(ids, factory, ct);
        Assert.Equal("accepted", cleaned[ids[0]].Invitation);
        Assert.Equal("unknown", cleaned[ids[1]].Invitation);
    }

    [Theory]
    [InlineData(JobStatus.Pending, false, "queued")]
    [InlineData(JobStatus.Processing, true, "processing")]
    [InlineData(JobStatus.Cancelled, true, "unknown")]
    [InlineData(JobStatus.Failed, true, "unknown")]
    [InlineData(JobStatus.Cancelled, false, "cancelled")]
    [InlineData(JobStatus.Failed, false, "failed")]
    [InlineData(JobStatus.Completed, false, "unknown")]
    [InlineData(JobStatus.Completed, true, "accepted")]
    public void AcceptanceRequiresProviderEvidence(JobStatus status, bool accepted, string expected) =>
        Assert.Equal(expected, DeliveryStatusDataLoader.State(status, accepted));
}
