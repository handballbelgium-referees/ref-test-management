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
        CancellationToken cancellationToken,
        bool stageOnly = false)
    {
        // Legacy standalone callers expect immediate persistence. Grouped submissions
        // commit new titles with the guarded exam write or discard them with the context.
        var title = await EfExamSessionUnitOfWork.ResolveOrStageTitleAsync(context, null, value, cancellationToken);
        if (!stageOnly && context.Entry(title).State == EntityState.Added)
            await context.SaveChangesWithRetryAsync(cancellationToken);
        return title;
    }
}
