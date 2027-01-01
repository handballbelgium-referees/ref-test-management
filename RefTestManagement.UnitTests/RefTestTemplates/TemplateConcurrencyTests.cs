using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateConcurrencyTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ReusableExamConfiguration Original = new(
        new(ExamQuestionSelection.SharedRandom, 10), 30, InvitationMode.Disabled, false);
    private static readonly ReusableExamConfiguration Edited = new(
        new(ExamQuestionSelection.RandomPerParticipant, 15), 45, InvitationMode.AtOpening, true);

    // Both contexts observe the original state before either writes. The winner commits while
    // the loser's audit entry is already staged, without relying on task scheduling or sleeps.
    private sealed class BeforeWrite(Func<CancellationToken, Task> competingWrite) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await competingWrite(cancellationToken);
            return result;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OnlyOneChangeAndItsAuditSurviveCompetingEditsAndRetirement(
        bool winnerRetires, bool loserRetires)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var winner = database.Store();
        var template = await winner.CreateAsync(RefTestTemplate.Create("Original", Original, Now), ct);
        var id = template.Id;
        var next = Now.AddMinutes(1);
        var loser = database.Store(new BeforeWrite(token => winnerRetires
            ? winner.RetireAsync(id, 1, next, token)
            : winner.UpdateAsync(id, 1, "Winner", Edited, next, token)));

        var conflict = await Assert.ThrowsAsync<TemplateStoreException>(() => loserRetires
            ? loser.RetireAsync(id, 1, next, ct)
            : loser.UpdateAsync(id, 1, "Loser", Original, next, ct));
        Assert.Equal("TEMPLATE_CONFLICT", conflict.Code);
        var stale = await Assert.ThrowsAsync<TemplateStoreException>(() =>
            database.Store().UpdateAsync(id, template.Version, "Stale", Original, next, ct));
        Assert.Equal(winnerRetires ? "TEMPLATE_NOT_FOUND" : "TEMPLATE_CONFLICT", stale.Code);

        var stored = await database.Db.RefTestTemplates.AsNoTracking().SingleAsync(ct);
        Assert.Equal(2, stored.Version);
        Assert.Equal(winnerRetires, stored.RetiredAtUtc.HasValue);
        Assert.Equal(winnerRetires ? "Original" : "Winner", stored.Name);
        Assert.Equal(winnerRetires ? Original : Edited, stored.Configuration);
        var history = await database.Db.AuditEvents.OrderBy(e => e.Version).Select(e => e.Type).ToArrayAsync(ct);
        Assert.Equal(["RefTestTemplateCreated", winnerRetires ? "RefTestTemplateRetired" : "RefTestTemplateUpdated"], history);
    }

    [Fact]
    public async Task CanonicalActiveNameIsUniqueEvenWhenAnotherWriterCreatesOrRenamesFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var winner = database.Store();
        var first = RefTestTemplate.Create("Été", Original, Now);
        var loser = database.Store(new BeforeWrite(token => winner.CreateAsync(first, token)));
        var create = await Assert.ThrowsAsync<TemplateStoreException>(() =>
            loser.CreateAsync(RefTestTemplate.Create(" e\u0301te\u0301 ", Edited, Now), ct));
        Assert.Equal("TEMPLATE_NAME_TAKEN", create.Code);
        Assert.Equal(first.Id, (await database.Db.RefTestTemplates.SingleAsync(ct)).Id);
        Assert.Equal(1, await database.Db.AuditEvents.CountAsync(ct));

        // Different accents remain distinct even under an accent-insensitive database collation.
        var second = await winner.CreateAsync(RefTestTemplate.Create("Ete", Original, Now), ct);
        var next = Now.AddHours(1);
        var rename = database.Store(new BeforeWrite(token =>
            winner.UpdateAsync(first.Id, 1, "Final", Edited, next, token)));
        var conflict = await Assert.ThrowsAsync<TemplateStoreException>(() =>
            rename.UpdateAsync(second.Id, 1, " FINAL ", Edited, next, ct));
        Assert.Equal("TEMPLATE_NAME_TAKEN", conflict.Code);
        var unchanged = Assert.IsType<RefTestTemplate>(await winner.ReadAsync(second.Id, ct));
        Assert.Equal("Ete", unchanged.Name);
        Assert.Equal(1, unchanged.Version);
        Assert.Equal(Original, unchanged.Configuration);
        Assert.Equal(first.Id, Assert.Single((await winner.ListAsync("final", 0, 20, ct)).Items).Id);
        Assert.Equal(2, await database.Db.RefTestTemplates.CountAsync(ct));
        Assert.Equal(3, await database.Db.AuditEvents.CountAsync(ct));
    }
}
