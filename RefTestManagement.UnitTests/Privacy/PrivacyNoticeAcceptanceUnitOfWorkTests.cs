using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Microsoft.EntityFrameworkCore;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticeAcceptanceUnitOfWorkTests
{
    [Fact]
    public async Task FindsByInvitationOrSessionCredentialAndPersistsAggregateChanges()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var sessionTokenService = new RefTestSessionTokenService(
            new EphemeralDataProtectionProvider(),
            TimeProvider.System);

        var refTest = RefTest.Create(
            Guid.NewGuid(), "Ada", "Lovelace", "ada@example.org", 2, 30, ["q1", "q2"],
            sendInvitationAutomatically: false, sendResultsAutomatically: false);
        refTest.AcceptPrivacyNotice("v1");
        var now = DateTime.UtcNow;
        PrivacyNoticeChoice choice;
        var invitationToken = refTest.GetIssuedToken();

        await using (var seedContext = database.CreateContext())
        {
            var edition = await PrivacyNoticeTestData.PublishAsync(seedContext, now, "v2");
            var title = RefTestTitle.Create("Season 2026");
            seedContext.RefTestTitles.Add(title);
            refTest.UpdateTestConfiguration(title.Id, 2, 30, ["q1", "q2"]);
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(cancellationToken);
            choice = new PrivacyNoticeChoice(refTest.Id, refTest.Version, edition.Id, "v2", "en");
        }

        var clock = new PrivacyNoticeTestData.Clock(now);
        Guid? receipt;
        var sessionCredential = sessionTokenService.Create(refTest);
        await using (var context = database.CreateContext())
        {
            var unitOfWork = new EfPrivacyNoticeAcceptanceUnitOfWork(context, sessionTokenService);
            var handler = new AcceptPrivacyNoticeHandler(unitOfWork, clock);
            var (foundByInvitation, saved) = await handler.HandleAsync(invitationToken, choice, cancellationToken);
            receipt = Assert.IsType<Guid>(saved);
            Assert.Equal(refTest.Id, foundByInvitation.Id);
        }

        await using (var context = database.CreateContext())
        {
            var unitOfWork = new EfPrivacyNoticeAcceptanceUnitOfWork(context, sessionTokenService);
            var handler = new AcceptPrivacyNoticeHandler(unitOfWork, clock);
            var (foundBySession, replay) = await handler.HandleAsync(sessionCredential, choice, cancellationToken);
            Assert.Equal(receipt, replay);
            Assert.Single(await context.RefTestNoticeEvidence.ToListAsync(cancellationToken));
            Assert.Equal("v2", foundBySession.PrivacyNoticeVersion);
            Assert.NotNull(foundBySession.PrivacyNoticeAcceptedAt);
        }
    }
}
