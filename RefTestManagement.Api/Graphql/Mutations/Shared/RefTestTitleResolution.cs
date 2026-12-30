using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

internal static class RefTestTitleResolution
{
    public static async Task<RefTestTitle> ResolveOrCreateAsync(
        RefTestManagementContext context,
        string value,
        CancellationToken cancellationToken)
    {
        // Standalone callers still expect immediate persistence. Sessions stage the same lookup
        // on their private context and commit it with the receipt, attempts and outbox jobs.
        var title = await EfExamSessionUnitOfWork.ResolveOrStageTitleAsync(context, null, value, cancellationToken);
        if (context.Entry(title).State == EntityState.Added)
            await context.SaveChangesWithRetryAsync(cancellationToken);
        return title;
    }
}
