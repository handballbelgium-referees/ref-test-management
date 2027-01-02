using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class AcceptPrivacyNoticeHandlerTests
{
    private static readonly DateTime Now = new(2026, 10, 10, 10, 11, 12, DateTimeKind.Utc);

    [Fact]
    public async Task AcceptsAndPersistsTheNoticeForTheResolvedParticipant()
    {
        var refTest = RefTest.Create(
            Guid.NewGuid(), "Ada", "Lovelace", "ada@example.org", 2, 30, ["q1", "q2"],
            sendInvitationAutomatically: false, sendResultsAutomatically: false,
            now: Now.AddHours(-1));
        var unitOfWork = new FakeUnitOfWork(refTest);
        var handler = new AcceptPrivacyNoticeHandler(unitOfWork, new FixedTimeProvider(Now));

        var choice = new PrivacyNoticeChoice(refTest.Id, refTest.Version, Guid.NewGuid(), "v2", "fr");
        var (accepted, receipt) = await handler.HandleAsync("credential", choice, TestContext.Current.CancellationToken);
        Assert.NotNull(receipt);

        Assert.Same(refTest, accepted);
        Assert.Equal("credential", unitOfWork.SearchedCredential);
        Assert.Equal("v2", refTest.PrivacyNoticeVersion);
        Assert.Equal(Now, refTest.PrivacyNoticeAcceptedAt);
        Assert.Equal(1, unitOfWork.SaveCount);
        Assert.Contains(refTest.DomainEvents, domainEvent => domainEvent is RefTestPrivacyNoticeAcceptedEvent);
    }

    [Fact]
    public async Task MissingParticipantIsReportedWithoutSaving()
    {
        var unitOfWork = new FakeUnitOfWork(null);
        var handler = new AcceptPrivacyNoticeHandler(unitOfWork, new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<RefTestNotFoundException>(
            () => handler.HandleAsync("credential", null, TestContext.Current.CancellationToken));

        Assert.Equal(0, unitOfWork.SaveCount);
    }

    private sealed class FakeUnitOfWork(RefTest? refTest) : IPrivacyNoticeAcceptanceUnitOfWork
    {
        public string? SearchedCredential { get; private set; }
        public int SaveCount { get; private set; }

        public Task<(RefTest Attempt, Guid? Receipt)> AcceptAsync(string credential, Func<RefTest, PrivacyNoticeChoice> validate,
            TimeProvider clock, CancellationToken cancellationToken)
        {
            SearchedCredential = credential;
            var attempt = refTest ?? throw new RefTestNotFoundException();
            var choice = validate(attempt);
            attempt.AcceptPrivacyNotice(choice.NoticeVersion, clock.GetUtcNow().UtcDateTime, choice.Language);
            SaveCount++;
            return Task.FromResult((attempt, (Guid?)Guid.NewGuid()));
        }
    }

    private sealed class FixedTimeProvider(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
