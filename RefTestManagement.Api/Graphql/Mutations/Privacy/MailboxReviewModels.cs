using Handball.Belgium.RefTestManagement.Application.Privacy;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Privacy;

public sealed record PreviewMailboxReviewInput(string Email, MailboxReviewAction Action)
{
    public override string ToString() => nameof(PreviewMailboxReviewInput);
}

public sealed record ApplyMailboxReviewInput(string Email, MailboxReviewAction Action, string Confirmation,
    bool PrivatelyRecorded, bool AmbiguityResolved)
{
    public override string ToString() => nameof(ApplyMailboxReviewInput);
}

/// <summary>Only the decisions and dates needed to handle one mailbox in the restricted register.</summary>
public abstract class MailboxReviewPayload(MailboxReviewReply reply)
{
    public MailboxReviewAction[] AvailableActions => reply.AvailableActions;
    public DateTime? RaisedAtUtc => reply.RaisedAtUtc;
    public DateTime? ReviewDueAtUtc => reply.ReviewDueAtUtc;
    public MailboxInterruptionKind? Interruption => reply.Interruption;
    public DateTime? ReceivedAtUtc => reply.ReceivedAtUtc;
    public string? Confirmation => reply.Confirmation;
    public string? ErrorCode => reply.ErrorCode;
}

public sealed class PreviewMailboxReviewPayload(MailboxReviewReply reply) : MailboxReviewPayload(reply);
public sealed class ApplyMailboxReviewPayload(MailboxReviewReply reply) : MailboxReviewPayload(reply);
