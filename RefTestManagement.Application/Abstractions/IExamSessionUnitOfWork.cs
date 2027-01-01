using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>One isolated submission. Disposing an uncommitted unit discards all tracked work.</summary>
public interface IExamSessionUnitOfWork : IAsyncDisposable
{
    IRefTestUnitOfWork RefTests { get; }
    Task<ExamSessionSubmission?> FindReceiptAsync(Guid? sessionId, Guid requestId, CancellationToken cancellationToken);
    Task<ExamSession?> LoadSessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task<RefTestTitle> ResolveTitleAsync(Guid? id, string? name, CancellationToken cancellationToken);
    Task<bool> AnyRowExistsAsync(Guid sessionId, Guid[] keys, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, ExamSessionEntry>> LoadEntriesAsync(
        Guid sessionId, Guid[] entryIds, CancellationToken cancellationToken);

    /// <summary>Save only rejected match counters. No attempts or jobs have been prepared yet.</summary>
    Task SaveRejectionsAsync(CancellationToken cancellationToken);

    /// <summary>Returns the durable winning receipt if a competing or ambiguous commit is recovered.</summary>
    /// <remarks>Contacts cover the entire validated submission, including failures. Never persist them on failed entries.</remarks>
    Task<ExamSessionSubmission?> CommitAsync(
        ExamSession session, ExamSessionSubmission receipt, IReadOnlyList<ExamSessionEntry> entries,
        CancellationToken cancellationToken, IReadOnlyCollection<ParticipantContact> contacts);
}
