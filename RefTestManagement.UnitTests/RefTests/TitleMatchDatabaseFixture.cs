using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Run the same comparison against isolated relational providers without assuming a collation.</summary>
public static class TitleMatchDatabaseFixture
{
    public static async Task VerifyAsync(Func<RefTestManagementContext> open, CancellationToken ct)
    {
        await using (var seed = open())
        {
            Assert.Empty(await seed.RefTestTitles.ToListAsync(ct));
            seed.RefTestTitles.AddRange(new[] { "Solo", "League", "LEAGUE", "Cup", "Cup", "École", " spaced " }
                .Select(RefTestTitle.Create));
            await seed.SaveChangesAsync(ct);
        }

        foreach (var name in new[] { "Solo", " solo ", "League", "Cup", "École", "école", "Ecole", "spaced", "New" })
        {
            await using var read = open();
            var matches = await RefTestQueries.ResolveTitleMatchAsync(name, read, ct);
            if (name is "League" or "Cup") Assert.Equal(2, matches.Count);
            if (name is "Solo" or " solo ") Assert.Single(matches);
            if (name == "New") Assert.Empty(matches);
            await using var write = open();
            if (matches.Count == 2)
            {
                Assert.NotEqual(matches[0].Id, matches[1].Id);
                await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() =>
                    RefTestTitleResolution.ResolveOrCreateAsync(write, name, ct));
                Assert.False(write.ChangeTracker.HasChanges());
            }
            else
            {
                var title = await RefTestTitleResolution.ResolveOrCreateAsync(write, name, ct);
                if (matches.Count == 0) Assert.Equal(EntityState.Added, write.Entry(title).State);
                else Assert.Equal(Assert.Single(matches).Id, title.Id);
            }
        }

        await using var verify = open();
        Assert.Equal(7, await verify.RefTestTitles.CountAsync(ct));
        foreach (var invalid in new[] { "", "  ", null })
        {
            await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() =>
                RefTestQueries.ResolveTitleMatchAsync(invalid!, verify, ct));
            await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() =>
                RefTestTitleResolution.ResolveOrCreateAsync(verify, invalid!, ct));
        }
    }
}
