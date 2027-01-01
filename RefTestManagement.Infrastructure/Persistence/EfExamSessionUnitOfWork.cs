using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>Own a dedicated context so a failed submission cannot be flushed by another operation.</summary>
public sealed class EfExamSessionUnitOfWork : IExamSessionUnitOfWork, IGroupRosterAdmission
{
    private readonly IDbContextFactory<RefTestManagementContext> _factory;
    private readonly RefTestManagementContext _context;
    private readonly TimeProvider _clock;
    private EfGroupRosterAdmission? _admission;

    public EfExamSessionUnitOfWork(IDbContextFactory<RefTestManagementContext> factory, IJobEnqueueService jobs,
        TimeProvider? clock = null)
    {
        _factory = factory;
        _context = factory.CreateDbContext();
        _clock = clock ?? TimeProvider.System;
        RefTests = new EfRefTestUnitOfWork(_context, jobs, _clock);
    }

    public IRefTestUnitOfWork RefTests { get; }

    public Task PrepareGroupRosterAsync(GroupRosterSelection selection, Func<CancellationToken, Task> reauthorize,
        CancellationToken ct) =>
        (_admission ??= new(_context, _clock)).PrepareAsync(selection, reauthorize, ct);

    public ValueTask DisposeAsync() => _context.DisposeAsync();

    public Task<ExamSessionSubmission?> FindReceiptAsync(
        Guid? sessionId, Guid requestId, CancellationToken cancellationToken) =>
        FindReceiptAsync(_context, sessionId, requestId, cancellationToken);

    private static Task<ExamSessionSubmission?> FindReceiptAsync(
        RefTestManagementContext context, Guid? sessionId, Guid requestId, CancellationToken cancellationToken)
    {
        var query = context.ExamSessionSubmissions.AsNoTracking().Where(s => s.RequestId == requestId);
        return sessionId.HasValue
            ? query.SingleOrDefaultAsync(s => s.SessionId == sessionId.Value, cancellationToken)
            : query.SingleOrDefaultAsync(s => context.ExamSessions.Any(
                session => session.Id == s.SessionId && session.CreationRequestId == requestId), cancellationToken);
    }

    public Task<ExamSession?> LoadSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
        _context.ExamSessions.SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);

    public Task<RefTestTitle> ResolveTitleAsync(Guid? id, string? name, CancellationToken cancellationToken) =>
        ResolveOrStageTitleAsync(_context, id, name, cancellationToken);

    /// <summary>Shared title lookup. The caller owns the save, including a newly staged title.</summary>
    public static async Task<RefTestTitle> ResolveOrStageTitleAsync(
        RefTestManagementContext context, Guid? id, string? name, CancellationToken cancellationToken)
    {
        if (id.HasValue)
            return await context.RefTestTitles.AsNoTracking().SingleOrDefaultAsync(
                t => t.Id == id.Value, cancellationToken)
                ?? throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Invalid);

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var normalized = name.ToLowerInvariant();
        var existing = await context.RefTestTitles.AsNoTracking().FirstOrDefaultAsync(
            t => t.Value.ToLower() == normalized, cancellationToken);
        if (existing != null)
            return existing;

        var title = RefTestTitle.Create(name);
        context.RefTestTitles.Add(title);
        return title;
    }

    public Task<bool> AnyRowExistsAsync(Guid sessionId, Guid[] keys, CancellationToken cancellationToken) =>
        _context.ExamSessionEntries.AnyAsync(e => e.SessionId == sessionId && keys.Contains(e.RowKey), cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, ExamSessionEntry>> LoadEntriesAsync(
        Guid sessionId, Guid[] entryIds, CancellationToken cancellationToken) =>
        await _context.ExamSessionEntries.Where(e => e.SessionId == sessionId && entryIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, cancellationToken);

    public async Task SaveRejectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _context.SaveChangesWithRetryAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent attempt already changed this entry. Do not retry against a stale cooldown.
            throw new ExamSessionSubmissionException(ExamSessionSubmissionError.RetryUnavailable);
        }
    }

    public async Task<ExamSessionSubmission?> CommitAsync(
        ExamSession session, ExamSessionSubmission receipt, IReadOnlyList<ExamSessionEntry> entries,
        CancellationToken cancellationToken, IReadOnlyCollection<ParticipantContact>? contacts = null)
    {
        // Linked attempts supply their own evidence. A failed slot has no such fallback.
        if (entries.Any(entry => entry.Failure.HasValue) && contacts?.Count != entries.Count)
            throw new InvalidOperationException("Failed slots require the validated roster.");

        var creating = receipt.Operation == ExamSessionOperation.Create;
        if (creating)
            _context.ExamSessions.Add(session);
        if (receipt.Operation != ExamSessionOperation.Retry)
            _context.ExamSessionEntries.AddRange(entries);
        _context.ExamSessionSubmissions.Add(receipt);

        try
        {
            if (_admission is null)
                await MailboxReviewService.SaveRosterAsync(_context, _clock.GetUtcNow().UtcDateTime, cancellationToken, contacts);
            else
                await _admission.CommitAsync(cancellationToken, contacts);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // A unique-key loser and a lost COMMIT response both need an independent database read.
            // Never use the original context's tracked attempts, jobs or pending audit rows as evidence.
            await using var fresh = await _factory.CreateDbContextAsync(cancellationToken);
            var winner = await FindReceiptAsync(fresh, creating ? null : session.Id, receipt.RequestId, cancellationToken);
            if (winner != null)
                return winner;

            // Withdrawal and expiry cleanup can invalidate a retry without changing the
            // session version. The audit stream may report a duplicate before EF updates
            // the entry, so also recognize the committed disposition in that case.
            if (receipt.Operation == ExamSessionOperation.Retry && ex is DbUpdateException)
            {
                var ids = entries.Select(entry => entry.Id).ToArray();
                if (await fresh.ExamSessionEntries.AnyAsync(entry => ids.Contains(entry.Id) &&
                        (entry.Disposition != ExamEntryDisposition.Active ||
                            (entry.Failure != null && entry.ProtectedMatch == null)), cancellationToken))
                    throw new ExamSessionSubmissionException(ExamSessionSubmissionError.RetryUnavailable);
            }

            if (ex is DbUpdateConcurrencyException || (!creating && ex is DbUpdateException &&
                await fresh.ExamSessions.AnyAsync(
                    s => s.Id == session.Id && s.Version >= receipt.CommittedVersion, cancellationToken)))
                throw new ExamSessionSubmissionException(ExamSessionSubmissionError.Conflict);

            throw;
        }
    }
}
