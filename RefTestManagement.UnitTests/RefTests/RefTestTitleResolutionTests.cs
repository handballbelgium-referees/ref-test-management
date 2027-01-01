using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestTitleResolutionTests
{
    [Fact]
    public async Task GroupedStandaloneTitleIsDiscardedWithAnAbandonedSubmission()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var reader = database.CreateContext();
        await using (var submission = database.CreateContext())
        {
            var title = await RefTestTitleResolution.ResolveOrCreateAsync(submission, "Grouped", ct, stageOnly: true);
            Assert.Equal(EntityState.Added, submission.Entry(title).State);
            Assert.False(await reader.RefTestTitles.AnyAsync(ct));
        }
        Assert.False(await reader.RefTestTitles.AnyAsync(ct));
    }

    [Fact]
    public async Task Session_title_is_staged_until_confirmation_and_can_be_reused_by_id()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var submission = database.CreateContext();
        await using var reader = database.CreateContext();
        var staged = await EfExamSessionUnitOfWork.ResolveOrStageTitleAsync(
            submission, null, "Exam", cancellation);
        Assert.False(await reader.RefTestTitles.AnyAsync(cancellation));
        await submission.SaveChangesAsync(cancellation);
        var reused = await EfExamSessionUnitOfWork.ResolveOrStageTitleAsync(
            reader, staged.Id, null, cancellation);
        Assert.Equal(staged.Id, reused.Id);
        Assert.False(reader.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task ResolveOrCreateAsync_ReusesExistingTitleWhenNameDiffersOnlyByCase()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var existingTitle = RefTestTitle.Create("Season 2026");
        context.RefTestTitles.Add(existingTitle);
        await context.SaveChangesAsync(cancellationToken);

        var resolvedTitle = await RefTestTitleResolution.ResolveOrCreateAsync(
            context,
            "season 2026",
            cancellationToken);

        Assert.Equal(existingTitle.Id, resolvedTitle.Id);
        Assert.Equal("Season 2026", resolvedTitle.Value);
        Assert.Equal(1, await context.RefTestTitles.CountAsync(cancellationToken));
    }

    [Fact]
    public async Task ResolveOrCreateAsync_CreatesTitleWhenNoCaseInsensitiveMatchExists()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();

        var resolvedTitle = await RefTestTitleResolution.ResolveOrCreateAsync(
            context,
            "New season",
            cancellationToken);

        Assert.Equal("New season", resolvedTitle.Value);
        Assert.Equal(1, await context.RefTestTitles.CountAsync(cancellationToken));
    }
}
