using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ExamSessions;

/// <summary>A failure on a committed row is distinct from an unconfirmed request outcome.</summary>
public sealed record ExamSessionRowReceipt(Guid RowKey, Guid EntryId, ExamEntryFailure? Failure);

/// <summary>The original committed submission. Reload the session for current eligibility and versions.</summary>
public sealed record ExamSessionReceipt(
    Guid SessionId, long Version, int Accepted, int Failed, bool Replayed, IReadOnlyList<ExamSessionRowReceipt> Rows)
{
    internal static ExamSessionReceipt From(ExamSessionCreationOutcome outcome) =>
        new(outcome.SessionId, outcome.CommittedVersion, outcome.Accepted, outcome.Rows.Count - outcome.Accepted,
            outcome.Replayed, [.. outcome.Rows.Select(row => new ExamSessionRowReceipt(row.RowKey, row.EntryId, row.Failure))]);
}
