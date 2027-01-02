using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Microsoft.EntityFrameworkCore;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

public sealed class EfPrivacyNoticeAcceptanceUnitOfWork(
    RefTestManagementContext context,
    IRefTestSessionTokenService sessionTokenService) : IPrivacyNoticeAcceptanceUnitOfWork
{
    public Task<(RefTest Attempt, Guid? Receipt)> AcceptAsync(string credential, Func<RefTest, PrivacyNoticeChoice> validate,
        TimeProvider clock, CancellationToken cancellationToken) =>
        context.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            // The context belongs to this mutation. Never reuse the tracked loser on retry.
            for (var pass = 0; ; pass++)
            {
                context.ChangeTracker.Clear();
                var attempt = await context.RefTests.FindByParticipantCredentialAsync(credential, sessionTokenService, ct)
                    ?? throw new RefTestNotFoundException();
                var choice = validate(attempt);
                if (choice.Purpose == NoticePurpose.Confirmation &&
                    attempt.Status is RefTestStatus.InProgress or RefTestStatus.Completed)
                {
                    // A late response can only reconcile the actual start. It never grants a fresh receipt.
                    if (attempt.PrivacyNoticeVersion == choice.NoticeVersion && attempt.StartedAt.HasValue &&
                        await context.RefTestNoticeEvidence.AnyAsync(e => e.RefTestId == attempt.Id &&
                            e.Purpose == NoticePurpose.Confirmation && e.StartedAtUtc == attempt.StartedAt &&
                            e.EditionId == choice.EditionId && e.Language == choice.Language &&
                            e.OfferedRevision == choice.OfferedRevision, ct))
                        return (attempt, (Guid?)null);
                    throw new PrivacyNoticeChangedException();
                }

                var version = attempt.Version;
                try
                {
                    var receipt = await PrivacyNoticeEvidenceStore.StageAsync(context, attempt, choice, clock, ct);
                    if (context.ChangeTracker.HasChanges())
                    {
                        await using var transaction = await context.Database.BeginTransactionAsync(ct);
                        await context.SaveChangesAsync(ct);
                        await PrivacyNoticeEvidenceStore.CheckWinnerAsync(context, choice.EditionId, clock, () =>
                        {
                            if (!RefTest.IsValidTokenFormat(credential) &&
                                (!sessionTokenService.TryUnprotect(credential, out var claims) || claims == null ||
                                    !sessionTokenService.IsValidFor(claims, attempt)))
                                throw new RefTestNotFoundException();
                        }, ct);
                        await transaction.CommitAsync(ct);
                    }
                    return (attempt, receipt);
                }
                catch (DbUpdateException) when (pass == 0 && !ct.IsCancellationRequested)
                {
                    context.ChangeTracker.Clear();
                    // A unique receipt or audit stream can report the conflict before the parent UPDATE.
                    if (await context.RefTests.AsNoTracking().AnyAsync(t => t.Id == attempt.Id && t.Version == version, ct))
                        throw;
                }
                catch
                {
                    context.ChangeTracker.Clear();
                    throw;
                }
            }
        }, cancellationToken);
}
