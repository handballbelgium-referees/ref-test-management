using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>Isolate schedule edits from other mutations in the same GraphQL request.</summary>
public sealed class EfRefTestScheduleUnitOfWork(
    IDbContextFactory<RefTestManagementContext> factory,
    IJobEnqueueService jobs,
    IRefTestInvitationTokenProtection protection) : IRefTestScheduleUnitOfWork
{
    private readonly RefTestManagementContext _context = factory.CreateDbContext();

    public ValueTask DisposeAsync() => _context.DisposeAsync();

    public async Task<ScheduleTarget?> LoadAsync(Guid id, bool isExamSession, CancellationToken cancellationToken)
    {
        // Never confirm against tracked entities from a previous review or aborted save.
        _context.ChangeTracker.Clear();
        ExamSession? session;
        List<RefTest> attempts;
        int total;
        var entries = _context.ExamSessionEntries
            .Where(e => e.Disposition == ExamEntryDisposition.Active && e.Failure == null);
        if (isExamSession)
        {
            session = await _context.ExamSessions.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
            if (session is null)
                return null;
            total = await _context.ExamSessionEntries.CountAsync(e => e.SessionId == id, cancellationToken);
            attempts = await _context.RefTests
                .Where(t => !t.IsAnonymized && entries.Any(e => e.SessionId == id && e.Id == t.ExamSessionEntryId))
                .ToListAsync(cancellationToken);
        }
        else
        {
            // Read the sitting's concurrency guard before evaluating the attempt or its eligibility.
            session = await (from test in _context.RefTests
                             join entry in _context.ExamSessionEntries on test.ExamSessionEntryId equals entry.Id
                             join sitting in _context.ExamSessions on entry.SessionId equals sitting.Id
                             where test.Id == id
                             select sitting).SingleOrDefaultAsync(cancellationToken);
            var attempt = await _context.RefTests.SingleOrDefaultAsync(t => t.Id == id && !t.IsAnonymized,
                cancellationToken);
            if (attempt is null || attempt.ExamSessionEntryId is { } entryId &&
                (session is null || !await entries.AnyAsync(e => e.Id == entryId && e.SessionId == session.Id, cancellationToken)))
                return null;
            total = 1;
            attempts = [attempt];
        }

        // Old jobs can lack the indexed RefTestId. Never act on one unless the payload
        // identifies an attempt in this review. A processing job must never be cancelled.
        var ids = attempts.Select(t => t.Id).ToHashSet();
        var active = await _context.Jobs.Where(j => j.JobType == JobType.InvitationEmail &&
                (j.Status == JobStatus.Pending || j.Status == JobStatus.Processing) &&
                (j.RefTestId == null || ids.Contains(j.RefTestId.Value)))
            .ToListAsync(cancellationToken);
        var invitations = new List<ScheduleInvitation>();
        foreach (var job in active)
        {
            InvitationEmailPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<InvitationEmailPayload>(job.Payload, JsonSerializerOptions.Web);
            }
            catch (JsonException)
            {
                payload = null;
            }
            if ((job.RefTestId ?? payload?.RefTestId) is { } target && ids.Contains(target))
                invitations.Add(new ScheduleInvitation(job, payload));
        }

        return new ScheduleTarget(session, attempts, total,
            invitations.ToLookup(i => i.Job.RefTestId ?? i.Payload!.RefTestId));
    }

    public async Task<SessionPublicationCycle> GetClosedCycleAsync(ExamSession session, CancellationToken cancellationToken) =>
        await _context.SessionPublicationCycles.SingleOrDefaultAsync(cycle =>
            cycle.SessionId == session.Id && cycle.Cycle == session.PublicationCycle && cycle.ReopenedAtUtc == null,
            cancellationToken) ?? throw new RefTestScheduleConflictException();

    public bool HasValidInvitation(RefTest attempt)
    {
        if (string.IsNullOrWhiteSpace(attempt.ProtectedInvitationToken))
            return false;
        try
        {
            var credential = protection.Unprotect(attempt.ProtectedInvitationToken);
            return RefTest.IsValidTokenFormat(credential) && RefTest.HashToken(credential) == attempt.Token;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public Task StageInvitationAsync(RefTest attempt, InvitationIntent intent, DateTime? executeAfter,
        CancellationToken cancellationToken) =>
        jobs.EnqueueInvitationEmailAsync(attempt, executeAfter, saveChanges: false,
            unitOfWorkContext: _context, intent: intent, cancellationToken: cancellationToken);

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The session, attempts and cancelled jobs all have concurrency tokens. In particular
            // an invitation claimed since review causes the whole save to roll back.
            await _context.SaveChangesWithRetryAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A competing audit stream insert may fail before the entity's version check.
            throw new RefTestScheduleConflictException();
        }
        finally
        {
            _context.ChangeTracker.Clear();
        }
    }
}
