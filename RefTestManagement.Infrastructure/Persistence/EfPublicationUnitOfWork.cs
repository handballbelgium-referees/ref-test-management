using System.Data;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

public sealed class EfPublicationUnitOfWork(
    IDbContextFactory<RefTestManagementContext> factory, IJobEnqueueService jobs) : IPublicationUnitOfWork
{
    private readonly RefTestManagementContext _context = factory.CreateDbContext();
    private EfRefTestUnitOfWork? _work;
    private bool _receiptOnly;
    private EfRefTestUnitOfWork Work => _work ??= new EfRefTestUnitOfWork(_context, jobs);
    public IRefTestUnitOfWork RefTests => Work;
    public ValueTask DisposeAsync() => _context.DisposeAsync();

    public Task<PublicationReceipt?> FindReceiptAsync(Guid requestId, CancellationToken ct) =>
        _context.PublicationReceipts.AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == requestId, ct);

    public void RecordReceipt(PublicationReceipt receipt)
    {
        _receiptOnly = receipt.ScoresReleased == 0 && receipt.ReviewsReleased == 0;
        _context.PublicationReceipts.Add(receipt);
    }

    public async Task<PublicationTarget?> LoadAsync(Guid id, bool inSession, CancellationToken ct)
    {
        if (!inSession)
        {
            var attempt = await _context.RefTests.SingleOrDefaultAsync(
                t => t.Id == id && t.ExamSessionEntryId == null && !t.IsAnonymized, ct);
            return attempt == null ? null : new(null, [attempt], 0);
        }

        // Read the guard before any membership, status, or deadline predicate. Never page a close decision.
        var session = await _context.ExamSessions.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (session?.Settings.PublicationPolicy is null)
            return null;
        var entries = _context.ExamSessionEntries.Where(e => e.SessionId == id);
        var total = await entries.CountAsync(ct);
        var active = await (from entry in entries
                            join test in _context.RefTests on entry.Id equals test.ExamSessionEntryId
                            where entry.Disposition == ExamEntryDisposition.Active && entry.Failure == null && !test.IsAnonymized
                            orderby entry.Position, entry.Id
                            select test).ToListAsync(ct);
        await Work.PreloadDeliveriesAsync(active.Where(t => t.SendResultsAutomatically && t.PublicationKey.HasValue)
            .Select(t => t.PublicationKey!.Value), ct);
        return new(session, active, total - active.Count);
    }

    public void RecordClose(SessionPublicationCycle cycle) => _context.SessionPublicationCycles.Add(cycle);

    public async Task CommitAsync(CancellationToken ct)
    {
        try
        {
            if (_receiptOnly)
                await CommitReceiptOnlyAsync(ct);
            else
                await _context.SaveChangesWithRetryAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A competing close can hit a cycle, audit, or intent unique index before the guarded update.
            // A fresh unit of work must repeat the decision rather than retrying stale pending writes.
            _context.ChangeTracker.Clear();
            throw new PublicationConflictException();
        }
    }

    // A no-op has no aggregate UPDATE to carry an optimistic concurrency predicate. Recheck
    // the original version in the receipt transaction without moving the next check or roster version.
    private Task CommitReceiptOnlyAsync(CancellationToken ct) =>
        _context.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            var session = _context.ExamSessions.Local.SingleOrDefault();
            var unchanged = session != null
                ? await _context.ExamSessions.AnyAsync(s => s.Id == session.Id && s.Version == session.Version &&
                    s.PublicationRevision == session.PublicationRevision, token)
                : await StandaloneUnchangedAsync(token);
            if (!unchanged)
                throw new PublicationConflictException();
            await _context.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
            await tx.CommitAsync(token);
            _context.ChangeTracker.AcceptAllChanges();
        }, ct);

    private Task<bool> StandaloneUnchangedAsync(CancellationToken ct)
    {
        var target = _context.RefTests.Local.Single();
        return _context.RefTests.AnyAsync(t => t.Id == target.Id && t.Version == target.Version &&
            t.ExamSessionEntryId == null && !t.IsAnonymized, ct);
    }
}
