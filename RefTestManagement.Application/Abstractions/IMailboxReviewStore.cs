using Handball.Belgium.RefTestManagement.Application.Privacy;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>Bind the preview to the actual mailbox sources. Never project the revision through GraphQL.</summary>
public interface IMailboxReviewStore
{
    Task<(MailboxReviewReply Reply, string Revision)> PreviewAsync(string normalized, DateTime now, CancellationToken ct);

    Task<MailboxReviewReply> ApplyAsync(string normalized, MailboxReviewAction action, string revision,
        DateTime now, Func<CancellationToken, Task<bool>> reauthorize, CancellationToken ct);
}
