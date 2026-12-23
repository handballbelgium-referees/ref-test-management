using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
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

public sealed class RefTestEditConcurrencyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaterSaveDoesNotPersistRejectedConfiguration(bool started)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using var setup = database.CreateContext();
        var original = await setup.RefTests.SingleAsync(ct);
        if (started)
        {
            original.AcceptPrivacyNotice("v1");
            original.Start("v1");
            await setup.SaveChangesAsync(ct);
        }

        await using var editor = database.CreateContext(Audit());
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, RefTestAtomicMutationTests.QuestionServiceProxy>();
        Task Submit() => RefTestUpdateMutations.UpdateRefTestConfigurationAsync(
            new(id, new Title(null, "Rejected"), 2, 45, SpecificQuestionNumbers: started ? null : ["1", "2"],
                ExpectedRevision: original.Version.ToString()), editor, questions, Jobs(editor), ct);
        if (started)
            await Assert.ThrowsAsync<InvalidRefTestStatusException>(Submit);
        else
            await Assert.ThrowsAsync<NotSupportedException>(Submit);

        // A subsequent mutation in the same scope should commit only its own work.
        editor.RefTestTitles.Add(RefTestTitle.Create("Unrelated"));
        await editor.SaveChangesAsync(ct);
        await using var verify = database.CreateContext();
        var saved = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(original.Version, saved.Version);
        Assert.Equal(original.TitleId, saved.TitleId);
        Assert.Equal(30, saved.MaxTimeInMinutes);
        var titles = await verify.RefTestTitles.OrderBy(t => t.Value).Select(t => t.Value).ToListAsync(ct);
        Assert.Equal(["Initial", "Unrelated"], titles);
        Assert.Single(await verify.AuditEvents.ToListAsync(ct));
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
    }

    [Fact]
    public async Task InvalidSelectionRejectsBeforeCommitAndAllowsCorrectionAtSameRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using var editor = database.CreateContext(Audit());
        var error = await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() =>
            RefTestUpdateMutations.UpdateRefTestConfigurationAsync(
                new(id, new Title(null, "New title"), 5, 45, RandomQuestions: true, ExpectedRevision: "1"),
                editor, DispatchProxy.Create<IIhfRulesQuestionsService, RefTestAtomicMutationTests.QuestionServiceProxy>(),
                Jobs(editor), ct));
        Assert.Equal("INVALID_QUESTION_SELECTION", Assert.Single(error.Errors).Code);
        await using var verify = database.CreateContext();
        Assert.Equal(1, (await verify.RefTests.AsNoTracking().SingleAsync(ct)).Version);
        Assert.Single(await verify.RefTestTitles.ToListAsync(ct));
        Assert.Empty(await verify.AuditEvents.ToListAsync(ct));
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
        Assert.False(editor.ChangeTracker.HasChanges());

        await Save(editor, id, false, "1", ct);
        Assert.Equal(2, (await verify.RefTests.AsNoTracking().SingleAsync(ct)).Version);
        // The corrected edit creates a title and updates the assessment once each.
        var events = await verify.AuditEvents.ToListAsync(ct);
        Assert.Equal(2, events.Count);
        Assert.Equal(2, events.Select(e => e.StreamId).Distinct().Count());
        Assert.Single(await verify.RefTestTitles.Where(t => t.Value == "New title").ToListAsync(ct));
    }

    [Fact]
    public async Task AmbiguousUpdateRejectsNameButAcceptsChosenId()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using var context = database.CreateContext();
        var chosen = RefTestTitle.Create("New title");
        context.RefTestTitles.AddRange(RefTestTitle.Create("New title"), chosen);
        await context.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() => Save(context, id, false, "1", ct));
        Assert.False(context.ChangeTracker.HasChanges());
        await RefTestUpdateMutations.UpdateRefTestConfigurationAsync(
            new(id, new Title(chosen.Id, null), 2, 42, ExpectedRevision: "1"), context,
            DispatchProxy.Create<IIhfRulesQuestionsService, RefTestAtomicMutationTests.QuestionServiceProxy>(),
            Jobs(context), ct);
        await using var verify = database.CreateContext();
        var saved = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(chosen.Id, saved.TitleId);
        Assert.Equal(2, saved.Version);
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
    }

    [Fact]
    public async Task ReconciledEditorUsesAssignedTitleExactlyOnceWithCurrentRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using (var first = database.CreateContext())
            await Save(first, id, false, "1", ct);

        await using var second = database.CreateContext();
        var assigned = await second.RefTestTitles.SingleAsync(t => t.Value == "New title", ct);
        await RefTestUpdateMutations.UpdateRefTestConfigurationAsync(
            new(id, new Title(assigned.Id, null), 2, 42, ExpectedRevision: "2"), second,
            DispatchProxy.Create<IIhfRulesQuestionsService, RefTestAtomicMutationTests.QuestionServiceProxy>(),
            Jobs(second), ct);

        await using var verify = database.CreateContext();
        var saved = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(42, saved.MaxTimeInMinutes);
        Assert.Equal(assigned.Id, saved.TitleId);
        Assert.Single(await verify.RefTestTitles.Where(t => t.Value == "New title").ToListAsync(ct));
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SentInvitationDoesNotChangeWhenOnlyResultsAreEligible(bool includeRestricted)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using var setup = database.CreateContext();
        var record = await setup.RefTests.SingleAsync(ct);
        record.SendInvitation();
        await setup.SaveChangesAsync(ct);

        await using var editor = database.CreateContext(Audit());
        await RefTestUpdateMutations.UpdateRefTestNotificationSettingsAsync(
            new(id, includeRestricted ? true : null, true, record.Version.ToString()), editor, Jobs(editor), ct);

        await using var verify = database.CreateContext();
        var saved = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(record.Version + 1, saved.Version);
        Assert.False(saved.SendInvitationsAutomatically);
        Assert.True(saved.SendResultsAutomatically);
        Assert.NotNull(saved.InvitationSentAt);
        Assert.Single(await verify.AuditEvents.ToListAsync(ct));
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
    }

    private static async Task<Guid> Seed(SqliteTestDatabase database, CancellationToken ct)
    {
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Initial");
        context.RefTestTitles.Add(title);
        var test = RefTest.Create(title.Id, "One", "Test", "one@example.org", 2, 30, ["q1", "q2"], false, false);
        context.RefTests.Add(test);
        await context.SaveChangesAsync(ct);
        return test.Id;
    }

    private static JobEnqueueService Jobs(RefTestManagementContext context) =>
        new(context, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);

    private static Task<RefTestDto> Save(RefTestManagementContext context, Guid id, bool settings,
        string? revision, CancellationToken ct) =>
        settings
            ? RefTestUpdateMutations.UpdateRefTestNotificationSettingsAsync(
                new(id, true, true, revision), context, Jobs(context), ct)
            : RefTestUpdateMutations.UpdateRefTestConfigurationAsync(
                new(id, new Title(null, "New title"), 2, 45, ExpectedRevision: revision), context,
                DispatchProxy.Create<IIhfRulesQuestionsService, RefTestAtomicMutationTests.QuestionServiceProxy>(),
                Jobs(context), ct);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("01")]
    [InlineData("invalid")]
    [InlineData("2")]
    public async Task BothEditorsRejectMissingInvalidOrStaleRevisionsBeforeStaging(string? revision)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        foreach (var settings in new[] { true, false })
        {
            await using var editor = database.CreateContext();
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Save(editor, id, settings, revision, ct));
            Assert.False(editor.ChangeTracker.HasChanges());
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task WinnerSurvivesEarlierAndLateRacesAndFreshSaveSucceedsOnce(bool settings, bool late)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        await using var reader = database.CreateContext();
        var snapshot = await reader.RefTests.Select(RefTestMappings.ToDto).SingleAsync(ct);
        async Task Compete()
        {
            await using var winner = database.CreateContext(Audit());
            var row = await winner.RefTests.SingleAsync(ct);
            row.UpdateTestConfiguration(row.TitleId, 2, 40, row.QuestionIds);
            await winner.SaveChangesAsync(ct);
        }

        if (!late) await Compete();
        var race = new BeforeCommit(Compete, settings);
        await using (var loser = database.CreateContext(
            Audit(), race))
        {
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                Save(loser, id, settings, snapshot.Version.ToString(), ct));
            Assert.Equal(late, race.Staged);
        }

        await using var check = database.CreateContext();
        var current = await check.RefTests.SingleAsync(ct);
        Assert.Equal(40, current.MaxTimeInMinutes);
        Assert.False(current.SendInvitationsAutomatically);
        Assert.False(current.SendResultsAutomatically);
        Assert.Single(await check.RefTestTitles.ToListAsync(ct));
        Assert.Single(await check.AuditEvents.ToListAsync(ct));
        Assert.Empty(await check.Jobs.ToListAsync(ct));

        await using var retry = database.CreateContext();
        var saved = await Save(retry, id, settings, current.Version.ToString(), ct);
        await using var verify = database.CreateContext();
        var result = await verify.RefTests.Include(x => x.Title).SingleAsync(ct);
        Assert.Equal(current.Version + 1, saved.Version);
        Assert.Equal(saved.Version, result.Version);
        Assert.Equal(settings ? 40 : 45, result.MaxTimeInMinutes);
        Assert.Equal(settings ? "Initial" : "New title", result.Title!.Value);
        Assert.Equal(settings, result.SendInvitationsAutomatically);
        Assert.Equal(settings, result.SendResultsAutomatically);
        var invitations = verify.Jobs.Where(x => x.JobType == JobType.InvitationEmail);
        Assert.Equal(settings ? 1 : 0, await invitations.CountAsync(x => x.Status == JobStatus.Pending, ct));
        if (!settings) return;

        await RefTestUpdateMutations.UpdateRefTestNotificationSettingsAsync(
            new(id, false, null, saved.Version.ToString()), verify, Jobs(verify), ct);
        await using var final = database.CreateContext();
        Assert.True((await final.RefTests.SingleAsync(ct)).SendResultsAutomatically);
        Assert.Equal(JobStatus.Cancelled, (await final.Jobs.SingleAsync(x => x.JobType == JobType.InvitationEmail, ct)).Status);
    }

    private static AuditSaveChangesInterceptor Audit() =>
        new(new HttpContextAccessor(), new AuditLogOptions());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MatchingDraftStillChecksVersionAtCommit(bool settings)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await Seed(database, ct);
        async Task Compete()
        {
            await using var winner = database.CreateContext(Audit());
            var row = await winner.RefTests.SingleAsync(ct);
            if (settings) row.UpdateNotificationSettings(false, true);
            else row.UpdateTestConfiguration(row.TitleId, 2, 40, row.QuestionIds);
            await winner.SaveChangesAsync(ct);
        }
        await using var editor = database.CreateContext(Audit(), new BeforeCommit(Compete, settings));
        var titleId = await editor.RefTestTitles.Select(x => x.Id).SingleAsync(ct);
        Task<RefTestDto> SaveUnchanged() => settings
            ? RefTestUpdateMutations.UpdateRefTestNotificationSettingsAsync(
                new(id, false, false, "1"), editor, Jobs(editor), ct)
            : RefTestUpdateMutations.UpdateRefTestConfigurationAsync(
                new(id, new Title(titleId, null), 2, 30, ExpectedRevision: "1"), editor,
                DispatchProxy.Create<IIhfRulesQuestionsService, RefTestAtomicMutationTests.QuestionServiceProxy>(),
                Jobs(editor), ct);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(SaveUnchanged);
        await using var verify = database.CreateContext();
        Assert.Single(await verify.AuditEvents.ToListAsync(ct));
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
    }

    private sealed class BeforeCommit(Func<Task> compete, bool settings) : SaveChangesInterceptor
    {
        public bool Staged { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Staged = eventData.Context!.ChangeTracker.Entries().Any(e =>
                e.State == EntityState.Added && (settings ? e.Entity is Job : e.Entity is RefTestTitle));
            await compete();
            return result;
        }
    }
}
