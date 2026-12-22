using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>Serialize the last eligibility check with erasure, without holding locks over provider I/O.</summary>
internal sealed class MailDispatch(RefTestManagementContext db, Job job, RefTest test)
{
    internal const string ErasedDuringHandoff = "Erased during mail handoff. Provider outcome unknown, reconcile before retry.";
    // Null means the service failed before the final check. An earlier, uncertain
    // reservation for this same job must never be released by such an attempt.
    private bool? reserved;

    // Called after template/PDF generation and serialization, immediately before the HTTP request.
    public async Task<bool> ReserveAsync(CancellationToken ct)
    {
        test.ReserveMailDispatch(job.Id);
        // Compare both original versions in one SaveChanges. Even a claim change that leaves
        // the participant untouched must prevent this worker from handing over the message.
        db.Entry(job).Property(j => j.Version).IsModified = true;
        try
        {
            await db.SaveChangesWithRetryAsync(ct);
            reserved = true;
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // The worker loop would otherwise complete a superseded claim on return.
            db.ChangeTracker.Clear();
            reserved = false;
            return false;
        }
        catch
        {
            // A later save in this batch must never flush a failed reservation.
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<bool> FinishAsync(bool accepted, CancellationToken ct)
    {
        if (reserved == false) return false;
        if (reserved is null)
            throw new EmailException(test.Email); // No handoff, e.g. provider configuration missing.

        test.ReleaseMailDispatch(job.Id);
        try
        {
            if (!accepted)
            {
                await db.SaveChangesWithRetryAsync(ct);
                throw new EmailException(test.Email);
            }

            if (job.JobType == JobType.InvitationEmail) test.SendInvitation();
            else test.SendResults();
            var sentAt = job.JobType == JobType.InvitationEmail ? test.InvitationSentAt : test.ResultsSentAt;
            await EfJobQueueStore.CommitAcceptanceAsync(db, job, sentAt!.Value, ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Erasure can still win after handoff. Keep its cancellation and empty payload,
            // record only the provider outcome, and never publish a stale participant event.
            db.ChangeTracker.Clear();
            var erased = await db.Jobs.SingleOrDefaultAsync(j => j.Id == job.Id &&
                j.Status == JobStatus.Cancelled && j.ErrorMessage == ErasedDuringHandoff, ct);
            if (erased is null) throw;
            erased.Cancel(accepted ? "Erased during mail handoff. Provider accepted."
                : "Erased during mail handoff. Provider rejected.", erased.CompletedAt);
            await db.SaveChangesWithRetryAsync(ct);
            return false;
        }
    }
}
