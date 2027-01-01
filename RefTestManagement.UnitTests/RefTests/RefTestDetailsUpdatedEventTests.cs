using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests.Events;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class RefTestDetailsUpdatedEventTests
{
    private static readonly DateTime Now = new(2031, 1, 1, 9, 0, 0, DateTimeKind.Utc);
    private const string Original = "candidate@example.invalid";
    private const string Corrected = "corrected@example.invalid";

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static RefTest Create(bool requiresApproval = false) =>
        RefTest.Create(Guid.NewGuid(), "Test", "Candidate", Original, 1, 30, ["q1"],
            sendInvitationAutomatically: true, sendResultsAutomatically: false, requiresApproval: requiresApproval,
            now: Now, schedule: new(InvitationMode.AtOpening, Now, Now, Now.AddDays(7), "UTC"),
            scoringPolicy: new(new(75, 1, -1, 0, false, false), ScoringOrigin.Override, Now, 1));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CorrectionRevokesBothCredentialsAndRecordsOnlyTheMailboxThenRenewal(bool sent)
    {
        var attempt = Create();
        var invitation = attempt.GetIssuedToken();
        var sessions = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), new Clock());
        Assert.True(sessions.TryUnprotect(sessions.Create(attempt), out var session));
        Assert.True(sessions.IsValidFor(session!, attempt));
        attempt.StoreProtectedInvitationToken("retry-copy");
        if (sent)
            attempt.SendInvitation(Now);
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.ClearDomainEvents();

        attempt.UpdateBasicDetails("Test", "Candidate", $"  {Corrected} ");

        Assert.Equal(Corrected, attempt.Email);
        Assert.True(attempt.EmailLookupKey.AsSpan().SequenceEqual(TokenService.HashBytes(Corrected.ToUpperInvariant())));
        Assert.False(attempt.Token == RefTest.HashToken(invitation));
        Assert.False(sessions.IsValidFor(session!, attempt));
        Assert.True(RefTest.IsValidTokenFormat(attempt.GetIssuedToken()));
        Assert.True(attempt.Token == RefTest.HashToken(attempt.GetIssuedToken()));
        Assert.Null(attempt.ProtectedInvitationToken);
        Assert.Null(attempt.InvitationSentAt);
        Assert.Null(attempt.PrivacyNoticeVersion);
        Assert.Null(attempt.PrivacyNoticeAcceptedAt);
        Assert.Throws<RefTestValidationException>(() => attempt.Start("v1", Now));
        Assert.Collection(attempt.DomainEvents,
            first =>
            {
                var details = Assert.IsType<RefTestDetailsUpdatedEvent>(first);
                var changes = JsonSerializer.SerializeToElement(details.GetChanges());
                var email = Assert.Single(changes.EnumerateObject());
                Assert.Equal("email", email.Name);
                Assert.Equal(Original, email.Value.GetProperty("old").GetString());
                Assert.Equal(Corrected, email.Value.GetProperty("new").GetString());
            },
            second => Assert.Null(Assert.IsType<RefTestTokenRegeneratedEvent>(second).GetChanges()));
    }

    [Fact]
    public void ReturningToTheOriginalAddressDoesNotRestoreEitherEarlierInvitation()
    {
        var attempt = Create();
        var first = attempt.Token;
        attempt.UpdateBasicDetails("Test", "Candidate", "cándidate@example.invalid");
        var second = attempt.Token;
        Assert.False(first == second);

        attempt.UpdateBasicDetails("Test", "Candidate", Original);

        Assert.False(first == attempt.Token);
        Assert.False(second == attempt.Token);
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.Start("v1", Now);
        Assert.Equal(RefTestStatus.InProgress, attempt.Status);
    }

    [Theory]
    [InlineData("Test", Original, true)]
    [InlineData("Test", " CANDIDATE@Example.Invalid  ", false)]
    [InlineData("Changed", Original, false)]
    [InlineData("Changed", " CANDIDATE@Example.Invalid  ", true)]
    public void EquivalentMailboxPreservesAccessConsentAndDelivery(string firstName, string email, bool sent)
    {
        var attempt = Create();
        var sessions = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), new Clock());
        Assert.True(sessions.TryUnprotect(sessions.Create(attempt), out var session));
        if (sent)
            attempt.SendInvitation(Now);
        else
            attempt.StoreProtectedInvitationToken("retry-copy");
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.ClearDomainEvents();

        attempt.UpdateBasicDetails(firstName, "Candidate", email);

        Assert.Equal(Original, attempt.Email);
        Assert.Equal(firstName, attempt.FirstName);
        Assert.True(sessions.IsValidFor(session!, attempt));
        Assert.Equal(sent ? Now : (DateTime?)null, attempt.InvitationSentAt);
        Assert.Equal(sent ? null : "retry-copy", attempt.ProtectedInvitationToken);
        Assert.Equal("v1", attempt.PrivacyNoticeVersion);
        Assert.Equal(Now, attempt.PrivacyNoticeAcceptedAt);
        if (firstName == "Test")
            Assert.Empty(attempt.DomainEvents);
        else
        {
            var details = Assert.IsType<RefTestDetailsUpdatedEvent>(Assert.Single(attempt.DomainEvents));
            var changes = JsonSerializer.SerializeToElement(details.GetChanges());
            Assert.Equal("firstName", Assert.Single(changes.EnumerateObject()).Name);
        }
    }

    [Theory]
    [InlineData(RefTestStatus.Pending)]
    [InlineData(RefTestStatus.PendingApproval)]
    [InlineData(RefTestStatus.Rejected)]
    [InlineData(RefTestStatus.Expired)]
    public void CorrectionPreservesTheExamAndDoesNotBroadenVoluntaryRotation(RefTestStatus status)
    {
        var attempt = Create(status is RefTestStatus.PendingApproval or RefTestStatus.Rejected);
        attempt.FreezePublication(new(new(PublicationMode.Immediate, PublicationMode.Manual),
            false, PublicationOrigin.Override, Now, 1));
        if (status == RefTestStatus.Rejected)
            attempt.Reject("Review required");
        if (status == RefTestStatus.Expired)
            attempt.Expire(Now.AddDays(7));
        var previous = attempt.Token;
        var before = (attempt.Id, attempt.CreatedAt, attempt.Schedule, attempt.ScheduleRevision,
            attempt.RejectionReason, attempt.ExpiredAt, attempt.ScoringPolicy, attempt.PublicationPolicy);

        attempt.UpdateBasicDetails("Test", "Candidate", Corrected);

        Assert.False(previous == attempt.Token);
        Assert.Equal(status, attempt.Status);
        Assert.Equal(before, (attempt.Id, attempt.CreatedAt, attempt.Schedule, attempt.ScheduleRevision,
            attempt.RejectionReason, attempt.ExpiredAt, attempt.ScoringPolicy, attempt.PublicationPolicy));
        Assert.True(attempt.SendInvitationsAutomatically);
        Assert.False(attempt.SendResultsAutomatically);
        Assert.Equal("q1", Assert.Single(attempt.QuestionIds));
        if (status != RefTestStatus.Pending)
            Assert.Throws<InvalidRefTestStatusException>(() => attempt.RegenerateToken());
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("running")]
    [InlineData("completed")]
    [InlineData("anonymized")]
    public void ProtectedAttemptsRejectTheWholeEdit(string state)
    {
        var attempt = Create();
        if (state == "linked")
        {
            var session = ExamSession.Create(Guid.NewGuid(), "Sitting", attempt.TitleId,
                new(1, 30, ExamQuestionSelection.SharedRandom, [], ["q1"], true, false, null), Now);
            session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, Now).LinkAttempt(attempt, Now);
        }
        if (state is "running" or "completed")
        {
            attempt.AcceptPrivacyNotice("v1", Now);
            attempt.Start("v1", Now);
            if (state == "completed")
                attempt.Complete(1, 1, 1, 100, [], [], [], now: Now);
        }
        if (state == "anonymized")
            attempt.Anonymize(Now);
        attempt.ClearDomainEvents();
        var previous = attempt.Token;
        var before = (attempt.FirstName, attempt.LastName, attempt.Email, attempt.PrivacyNoticeAcceptedAt);

        Assert.Throws<InvalidRefTestStatusException>(() => attempt.UpdateBasicDetails("New", "Name", Corrected));

        Assert.True(previous == attempt.Token);
        Assert.Equal(before, (attempt.FirstName, attempt.LastName, attempt.Email, attempt.PrivacyNoticeAcceptedAt));
        Assert.Empty(attempt.DomainEvents);
    }

    [Fact]
    public void MalformedUnicodeAndOversizedAddressesCannotChangeTheLookupKey()
    {
        var attempt = Create();
        var key = attempt.EmailLookupKey;
        attempt.ClearDomainEvents();

        Assert.Throws<ArgumentException>(() => attempt.UpdateBasicDetails("Test", "Candidate", "\uD800@example.invalid"));
        Assert.Throws<ArgumentException>(() => attempt.UpdateBasicDetails("Test", "Candidate",
            new string('a', 257 - "@example.invalid".Length) + "@example.invalid"));

        Assert.Same(key, attempt.EmailLookupKey);
        Assert.Equal(Original, attempt.Email);
        Assert.Empty(attempt.DomainEvents);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("missing-domain")]
    [InlineData("two@@example.invalid")]
    [InlineData("space inside@example.invalid")]
    [InlineData("line@example.invalid\r\n")]
    public void InvalidAddressRejectsTheWholeEdit(string email)
    {
        var attempt = Create();
        attempt.SendInvitation(Now);
        attempt.ClearDomainEvents();
        var previous = attempt.Token;

        Assert.Throws<ArgumentException>(() => attempt.UpdateBasicDetails("New", "Name", email));

        Assert.True(previous == attempt.Token);
        Assert.Equal("Test Candidate", attempt.FullName);
        Assert.Equal(Original, attempt.Email);
        Assert.Equal(Now, attempt.InvitationSentAt);
        Assert.Empty(attempt.DomainEvents);
    }
}
