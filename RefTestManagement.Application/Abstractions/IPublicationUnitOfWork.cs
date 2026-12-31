using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>One authorized target. Exclusions have no participant fields and can only be counted.</summary>
public sealed record PublicationTarget(ExamSession? Session, IReadOnlyList<RefTest> Attempts, int ExcludedCount);

public sealed class PublicationConflictException() : Exception("The publication target changed.");

/// <summary>One attempt at a guarded decision. Dispose on conflict and read the complete cohort again.</summary>
public interface IPublicationUnitOfWork : IAsyncDisposable
{
    IRefTestUnitOfWork RefTests { get; }
    Task<PublicationTarget?> LoadAsync(Guid id, bool inSession, CancellationToken ct);
    Task<PublicationReceipt?> FindReceiptAsync(Guid requestId, CancellationToken ct);
    void RecordReceipt(PublicationReceipt receipt);
    void RecordClose(SessionPublicationCycle cycle);
    Task CommitAsync(CancellationToken ct);
}
