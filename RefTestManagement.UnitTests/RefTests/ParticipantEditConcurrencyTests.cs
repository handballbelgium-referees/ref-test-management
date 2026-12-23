using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantEditConcurrencyTests
{
    private static AuditSaveChangesInterceptor Audit() =>
        new(new HttpContextAccessor(), new AuditLogOptions());

    private static JobEnqueueService Jobs(RefTestManagementContext context) =>
        new(context, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);

    private static Task<RefTestDto> Save(RefTestManagementContext context, Guid id, string? revision,
        CancellationToken ct, bool unchanged = false, bool correctAddress = false, string surname = "Original") =>
        RefTestUpdateMutations.UpdateRefTestDetailsAsync(
            new(id, unchanged ? "One" : "Two", surname,
                correctAddress ? "new@example.invalid" : "one@example.invalid", correctAddress, revision),
            context, Jobs(context), ct);

    private static async Task<Guid> Seed(SqliteTestDatabase database, CancellationToken ct)
    {
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Initial");
        context.RefTestTitles.Add(title);
        var row = RefTest.Create(title.Id, "One", "Original", "one@example.invalid", 2, 30,
            ["q1", "q2"], false, false);
        row.SendInvitation(DateTime.UtcNow);
        context.RefTests.Add(row);
        await Jobs(context).EnqueueInvitationEmailAsync(row, saveChanges: false, cancellationToken: ct);
        context.PersonalDataExportRequests.Add(PersonalDataExportRequest.Create(row.Email, "test",
            "protected-test", DateTime.UtcNow, DateTime.UtcNow.AddHours(1)));
        await context.SaveChangesAsync(ct);
        return row.Id;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("01")]
    [InlineData("invalid")]
    [InlineData("2")]
    public async Task InvalidRevisionCannotStageEffects(string? revision)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using var editor = database.CreateContext(Audit());
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Save(editor, id, revision, ct, correctAddress: true));
        Assert.False(editor.ChangeTracker.HasChanges());
        await using var check = database.CreateContext();
        Assert.Equal(1, (await check.RefTests.SingleAsync(ct)).Version);
        Assert.Equal(JobStatus.Pending, (await check.Jobs.SingleAsync(ct)).Status);
        Assert.Empty(await check.AuditEvents.ToListAsync(ct));
        Assert.Equal("one@example.invalid", (await check.PersonalDataExportRequests.SingleAsync(ct)).Email);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task WinnerSurvivesAndFreshEditSucceeds(bool late, bool unchanged, bool correctAddress)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using var first = database.CreateContext(Audit());
        await using var second = database.CreateContext();
        var draft = await second.RefTests.SingleAsync(ct);
        var pending = await second.Jobs.SingleAsync(ct);
        async Task Win() => await Save(first, id, "1", ct, unchanged: true, surname: "Winner");
        if (!late) await Win();
        var barrier = new BeforeCommit(Win);
        await using var loser = database.CreateContext(Audit(), barrier);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Save(loser, id, draft.Version.ToString(), ct, unchanged, correctAddress));
        Assert.Equal(late, barrier.Reached);

        await using var check = database.CreateContext();
        var current = await check.RefTests.SingleAsync(ct);
        Assert.Equal("One", current.FirstName);
        Assert.Equal("Winner", current.LastName);
        Assert.Equal(draft.Email, current.Email);
        Assert.Equal(draft.Token, current.Token);
        Assert.Equal(2, current.Version);
        Assert.Single(await check.AuditEvents.ToListAsync(ct));
        var job = await check.Jobs.SingleAsync(ct);
        Assert.Equal(pending.Id, job.Id);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.True(pending.Payload == job.Payload);
        Assert.Equal(draft.Email, (await check.PersonalDataExportRequests.SingleAsync(ct)).Email);

        await Save(check, id, "2", ct, surname: current.LastName);
        await using var verify = database.CreateContext();
        var saved = await verify.RefTests.SingleAsync(ct);
        Assert.Equal("Two", saved.FirstName);
        Assert.Equal("Winner", saved.LastName);
        Assert.Equal(3, saved.Version);
    }

    private sealed class BeforeCommit(Func<Task> win) : SaveChangesInterceptor
    {
        public bool Reached { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Reached = true;
            await win();
            return result;
        }
    }
}
