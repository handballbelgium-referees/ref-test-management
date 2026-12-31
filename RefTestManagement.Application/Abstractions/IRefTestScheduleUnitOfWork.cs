using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>One staff operation, independent of the page of results displayed by the client.</summary>
public sealed record ScheduleTarget(ExamSession? Session, IReadOnlyList<RefTest> Attempts, int TotalCount,
    ILookup<Guid, ScheduleInvitation> Invitations);

/// <summary>Only a pending request bound to the current credential can authorize a replacement.</summary>
public sealed record ScheduleInvitation(Job Job, InvitationEmailPayload? Payload);

/// <summary>Track the complete review set and save its changes and outbox in one transaction.</summary>
public interface IRefTestScheduleUnitOfWork : IAsyncDisposable
{
    Task<ScheduleTarget?> LoadAsync(Guid id, bool isExamSession, CancellationToken cancellationToken);
    Task<SessionPublicationCycle> GetClosedCycleAsync(ExamSession session, CancellationToken cancellationToken);
    bool HasValidInvitation(RefTest attempt);
    Task StageInvitationAsync(RefTest attempt, InvitationIntent intent, DateTime? executeAfter,
        CancellationToken cancellationToken);
    Task CommitAsync(CancellationToken cancellationToken);
}
