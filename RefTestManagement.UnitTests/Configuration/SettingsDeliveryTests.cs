using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.PublicationCompletionTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsDeliveryTests
{
    [Theory]
    [InlineData(0, 25)]
    [InlineData(25, 0)]
    public async Task Separate_hosts_apply_the_current_delay_once_without_retiming_existing_jobs(
        int originalMinutes, int newMinutes)
    {
        var now = new DateTime(2031, 3, 5, 10, 0, 0, DateTimeKind.Utc);
        using var fixture = new ExamSessionFixture { Now = now };
        var staff = new EfSettingsStore(fixture, SettingsBaseline.Default);
        var api = new EfSettingsStore(fixture, SettingsBaseline.Default);
        var worker = new EfSettingsStore(fixture, SettingsBaseline.Default);

        async Task<Guid> CompleteAsync(EfSettingsStore host, string title, RefTestCompletionSource source)
        {
            await using var db = fixture.CreateDbContext();
            var attempt = await StartAsync(db, RefTestPublicationDefaults.Rules(false), title);
            await Handler(fixture, settings: new EffectiveSettingsReader(host))
                .HandleAsync(attempt, [], "en", source, Work(db, fixture), Cancellation);
            return attempt.Id;
        }

        await staff.CommitAsync(0, [new(SettingId.ScheduledDelayMinutes, new(Number: originalMinutes))], Cancellation);
        var first = await CompleteAsync(api, "First", RefTestCompletionSource.Participant);
        await staff.CommitAsync(1, [new(SettingId.ScheduledDelayMinutes, new(Number: newMinutes))], Cancellation);
        var second = await CompleteAsync(worker, "Second", RefTestCompletionSource.ExpirationService);

        await using var read = fixture.CreateDbContext();
        var intents = await read.ResultDeliveryIntents.ToListAsync(Cancellation);
        var jobs = await read.Jobs.ToListAsync(Cancellation);
        Assert.Equal(2, intents.Count);
        Assert.Equal(2, jobs.Count);
        foreach (var (id, minutes) in new[] { (first, originalMinutes), (second, newMinutes) })
        {
            var intent = Assert.Single(intents, i => i.RefTestId == id);
            Assert.True(intent.IsAutomatic);
            Assert.Equal(now.AddMinutes(minutes), intent.DueAtUtc);
            var job = Assert.Single(jobs, j => j.RefTestId == id);
            Assert.Equal(JobType.ResultEmail, job.JobType);
            Assert.Equal(intent.DueAtUtc, job.ExecuteAfter);
            using var payload = JsonDocument.Parse(job.Payload);
            Assert.Equal(2, payload.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(intent.Id, payload.RootElement.GetProperty("intentId").GetGuid());
        }
    }

    internal static void AssertPlanningJob(Job job, RefTest attempt, PublicationContent content)
    {
        Assert.Equal(JobType.ResultEmail, job.JobType);
        Assert.Equal(attempt.Id, job.RefTestId);
        using var document = JsonDocument.Parse(job.Payload);
        var payload = document.RootElement;
        // The job may identify the release. A recipient, grade, answer or dispatch intent must never be embedded.
        Assert.Equal(new[] { "completionId", "content", "refTestId", "version" },
            payload.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(3, payload.GetProperty("version").GetInt32());
        Assert.Equal(attempt.Id, payload.GetProperty("refTestId").GetGuid());
        Assert.Equal(attempt.CompletionId, payload.GetProperty("completionId").GetGuid());
        Assert.Equal((int)content, payload.GetProperty("content").GetInt32());
    }
}
