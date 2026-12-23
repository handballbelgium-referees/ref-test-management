using HotChocolate;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

internal static class RefTestTitleResolution
{
    // Entity IDs are primary keys. Two distinct rows already prove ambiguity.
    public static Task<List<RefTestTitle>> MatchesAsync(
        RefTestManagementContext context, string value, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new GraphQLException("A title is required.");

        var normalizedValue = value.Trim().ToLowerInvariant();
        return context.RefTestTitles.AsNoTracking()
            .Where(title => title.Value.ToLower() == normalizedValue)
            .OrderBy(title => title.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
    }

    public static async Task<RefTestTitle> ResolveOrCreateAsync(
        RefTestManagementContext context,
        string value,
        CancellationToken cancellationToken)
    {
        var matches = await MatchesAsync(context, value, cancellationToken);
        if (matches.Count > 1)
            throw new GraphQLException(ErrorBuilder.New()
                .SetCode("AMBIGUOUS_TITLE")
                .SetMessage("Select a title from the list.")
                .Build());
        if (matches.Count == 1)
            return matches[0];

        var title = RefTestTitle.Create(value.Trim());
        context.RefTestTitles.Add(title);
        // The caller commits this title together with the validated assessment.
        return title;
    }
}
