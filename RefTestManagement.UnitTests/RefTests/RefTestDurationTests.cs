using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class RefTestDurationTests
{
    private static RefTest Create(int minutes, Guid? title = null) =>
        RefTest.Create(title ?? Guid.NewGuid(), "Test", "Fixture", "test@example.invalid", 1,
            minutes, ["q1"], false, false);

    [Theory]
    [InlineData(1441)]
    [InlineData(int.MaxValue)]
    public void InvalidTotalCannotChangeState(int minutes)
    {
        Assert.Throws<RefTestValidationException>(() => Create(minutes));
        var test = Create(1440);
        Assert.Throws<RefTestValidationException>(() =>
            test.UpdateTestConfiguration(Guid.NewGuid(), 1, minutes, ["q1"]));
        test.AcceptPrivacyNotice("v1");
        test.Start("v1");
        test.ClearDomainEvents();
        Assert.Throws<RefTestValidationException>(() => test.ExtendTime(minutes));
        Assert.Throws<RefTestValidationException>(() => test.ExtendTime(1));
        Assert.Equal(1440, test.MaxTimeInMinutes);
        Assert.Empty(test.DomainEvents);
    }

    [Fact]
    public async Task CompetingExtensionsCanOnlyUseTheLastMinuteOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var test = Create(1439, title.Id);
        test.AcceptPrivacyNotice("v1");
        test.Start("v1");
        a.AddRange(title, test);
        await a.SaveChangesAsync(ct);
        var other = await b.RefTests.SingleAsync(ct);
        test.ExtendTime(1);
        other.ExtendTime(1);
        await a.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync(ct));
        await b.Entry(other).ReloadAsync(ct);
        Assert.Equal(1440, other.MaxTimeInMinutes);
        Assert.Throws<RefTestValidationException>(() => other.ExtendTime(1));
    }
}
