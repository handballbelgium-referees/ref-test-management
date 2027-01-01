using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateAuditTests
{
    private static ReusableExamConfiguration Configuration(int minutes = 20) =>
        new(new(ExamQuestionSelection.Fixed, 1, ["UNLISTED-001"]), minutes, InvitationMode.Scheduled, true);

    [Fact]
    public async Task EachChangeUsesCurrentActorAndOnlySafeFieldNames()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var accessor = new HttpContextAccessor();
        var factory = database.Factory(new AuditSaveChangesInterceptor(accessor, new AuditLogOptions()));
        await using var provider = new ServiceCollection().AddInfrastructureServices().AddSingleton(factory)
            .BuildServiceProvider(validateScopes: true);
        var now = DateTime.UtcNow;
        var template = RefTestTemplate.Create("Private title", Configuration(), now);
        try
        {
            for (var revision = 1; revision <= 3; revision++)
            {
                accessor.HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, $"editor-{revision}")], "test"))
                };
                await using var scope = provider.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IRefTestTemplateStore>();
                switch (revision)
                {
                    case 1:
                        await store.CreateAsync(template, ct);
                        break;
                    case 2:
                        await store.UpdateAsync(template.Id, 1, "Private title", Configuration(40), now, ct);
                        await store.UpdateAsync(template.Id, 2, "Private title", Configuration(40), now, ct);
                        await Assert.ThrowsAsync<TemplateStoreException>(() => store.RetireAsync(template.Id, 1, now, ct));
                        break;
                    case 3:
                        await store.RetireAsync(template.Id, 2, now, ct);
                        break;
                }
            }
        }
        finally
        {
            accessor.HttpContext = null;
        }

        var events = await database.Db.AuditEvents.OrderBy(e => e.Version).ToArrayAsync(ct);
        Assert.Equal(["RefTestTemplateCreated", "RefTestTemplateUpdated", "RefTestTemplateRetired"],
            events.Select(e => e.Type));
        for (var i = 0; i < events.Length; i++)
        {
            var entry = events[i];
            Assert.Equal(template.Id.ToString(), entry.StreamId);
            Assert.Equal(i + 1, entry.Version);
            Assert.Equal($"editor-{i + 1}", entry.ActorName);
            Assert.NotNull(entry.Data);
            using var document = JsonDocument.Parse(entry.Data);
            var data = document.RootElement;
            Assert.Equal(["fields", "revision", "templateId"], data.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(template.Id, data.GetProperty("templateId").GetGuid());
            Assert.Equal(entry.Version, data.GetProperty("revision").GetInt64());
            string[] fields = i switch
            {
                0 => ["Name", "Questions", "Duration", "Invitations", "Results", "Scoring", "Publication"],
                1 => ["Duration"],
                _ => ["Retirement"]
            };
            Assert.Equal(fields, data.GetProperty("fields").EnumerateArray().Select(p => p.GetString()));
            Assert.DoesNotContain("Private title", entry.Data);
            Assert.DoesNotContain("UNLISTED", entry.Data);
        }
    }

    [Fact]
    public async Task DuplicateAuditRevisionRollsBackTheTemplateWithoutReportingANameOrEditConflict()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var now = DateTime.UtcNow;
        var created = await database.Store().CreateAsync(RefTestTemplate.Create("Original", Configuration(), now), ct);
        var failing = database.Store(new DuplicateRevision());
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            failing.UpdateAsync(created.Id, 1, "Edited", Configuration(30), now, ct));

        var stored = await database.Db.RefTestTemplates.AsNoTracking().SingleAsync(ct);
        Assert.Equal(1, stored.Version);
        Assert.Equal("Original", stored.Name);
        Assert.Equal(1, await database.Db.AuditEvents.CountAsync(ct));
    }

    private sealed class DuplicateRevision : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            // Exercise the real unique stream/version constraint in the same transaction.
            var audit = Assert.Single(eventData.Context!.ChangeTracker.Entries<AuditEvent>());
            audit.Property(e => e.Version).CurrentValue = 1;
            return ValueTask.FromResult(result);
        }
    }
}
