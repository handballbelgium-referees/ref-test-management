using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;

namespace Handball.Belgium.RefTestManagement.Application.Privacy;

public enum MailboxReviewAction { RecordDispute, Retain, Acknowledge, Clear }
public enum MailboxInterruptionKind { Export, Withdrawal }

/// <summary>Only information needed for a single decision, without identifiers or source details.</summary>
public sealed record MailboxReviewReply(MailboxReviewAction[] AvailableActions, DateTime? RaisedAtUtc = null,
    DateTime? ReviewDueAtUtc = null, MailboxInterruptionKind? Interruption = null, DateTime? ReceivedAtUtc = null,
    string? Confirmation = null, string? ErrorCode = null)
{
    public override string ToString() => nameof(MailboxReviewReply);
}

public sealed record MailboxReviewCaller(string Identity, Func<CancellationToken, Task<bool>> Granted,
    Func<string, string> Protect, Func<string, string> Unprotect)
{
    public override string ToString() => nameof(MailboxReviewCaller);
}

/// <summary>One protected, sign-in-bound decision at a time. Evidence is kept only in the private register.</summary>
public sealed class MailboxReviewHandler(IMailboxReviewStore store, TimeProvider clock)
{
    private sealed record Confirmation(string Actor, string Mailbox, MailboxReviewAction Action,
        string Revision, DateTime Expires)
    {
        public override string ToString() => nameof(Confirmation);
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static MailboxReviewReply Fail(string code) => new([], ErrorCode: code);

    public async Task<MailboxReviewReply> PreviewAsync(string email, MailboxReviewAction action,
        MailboxReviewCaller caller, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(caller.Identity) || !await caller.Granted(ct)) return Fail("FORBIDDEN");
            if (!TryNormalize(email, action, out var mailbox)) return Fail("INVALID_INPUT");
            var now = Now;
            var (reply, revision) = await store.PreviewAsync(mailbox, now, ct);
            if (!reply.AvailableActions.Contains(action))
                return reply with { ErrorCode = "NOT_AVAILABLE" };

            var state = new Confirmation(TokenService.Hash(caller.Identity), TokenService.Hash(mailbox),
                action, revision, now.AddMinutes(5));
            return reply with { Confirmation = caller.Protect(JsonSerializer.Serialize(state)) };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Fail("REVIEW_UNAVAILABLE");
        }
    }

    public async Task<MailboxReviewReply> ApplyAsync(string email, MailboxReviewAction action, string confirmation,
        bool privatelyRecorded, bool ambiguityResolved, MailboxReviewCaller caller, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(caller.Identity) || !await caller.Granted(ct)) return Fail("FORBIDDEN");
            if (!TryNormalize(email, action, out var mailbox) || !privatelyRecorded ||
                ambiguityResolved != (action == MailboxReviewAction.Clear)) return Fail("INVALID_INPUT");

            if (confirmation is not { Length: > 0 and <= 4096 }) return Fail("INVALID_PREVIEW");
            Confirmation? preview;
            try
            {
                preview = JsonSerializer.Deserialize<Confirmation>(caller.Unprotect(confirmation));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Fail("INVALID_PREVIEW");
            }
            var now = Now;
            if (preview is null || preview.Expires <= now || preview.Action != action ||
                preview.Actor != TokenService.Hash(caller.Identity) || preview.Mailbox != TokenService.Hash(mailbox))
                return Fail("INVALID_PREVIEW");

            return await store.ApplyAsync(mailbox, action, preview.Revision, now,
                async token => await caller.Granted(token) && Now < preview.Expires, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Neither provider failures nor malformed protected input belong in a public error.
            return Fail("REVIEW_UNAVAILABLE");
        }
    }

    private static bool TryNormalize(string email, MailboxReviewAction action, out string mailbox)
    {
        mailbox = string.Empty;
        if (!Enum.IsDefined(action) || string.IsNullOrWhiteSpace(email) || email.Length > 256 ||
            email.Any(char.IsControl)) return false;
        mailbox = PrivacyWithdrawalChallenge.NormalizeEmail(email);
        return new EmailAddressAttribute().IsValid(mailbox) && !mailbox.Any(char.IsWhiteSpace) &&
            mailbox.IndexOfAny([',', ';', '<', '>', '*']) < 0;
    }
}
