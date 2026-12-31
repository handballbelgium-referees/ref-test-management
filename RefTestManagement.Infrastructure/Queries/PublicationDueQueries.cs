using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Queries;

public sealed record DuePublication(Guid Id, long Cycle, long Revision);

public static class PublicationDueQueries
{
    public static Task<List<DuePublication>> DuePublicationsAsync(this RefTestManagementContext context,
        DateTime nowUtc, CancellationToken ct) =>
        context.ExamSessions.AsNoTracking()
            .Where(s => s.NextPublicationCheckUtc <= nowUtc && s.PublicationClosedAtUtc == null)
            .OrderBy(s => s.NextPublicationCheckUtc).ThenBy(s => s.Id)
            .Select(s => new DuePublication(s.Id, s.PublicationCycle, s.PublicationRevision))
            .Take(32).ToListAsync(ct);

    /// <summary>A failing sitting must not permanently occupy the first page of the due index.</summary>
    public static async Task BackOffPublicationAsync(this RefTestManagementContext context,
        DuePublication due, DateTime nowUtc, CancellationToken ct)
    {
        var session = await context.ExamSessions.SingleOrDefaultAsync(s => s.Id == due.Id &&
            s.PublicationRevision == due.Revision && s.PublicationCycle == due.Cycle &&
            s.NextPublicationCheckUtc <= nowUtc && s.PublicationClosedAtUtc == null, ct);
        if (session is null)
            return;
        session.DeferPublicationCheck(nowUtc.AddMinutes(2));
        await context.SaveChangesAsync(ct);
    }
}
