using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Application.Privacy.MailboxReviewAction;
using static Handball.Belgium.RefTestManagement.UnitTests.PersonalDataExportDeliveryTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewWorkflowTests
{
    private const string Address = "workflow@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DisputeAtProviderHandoffRequiresPrivateDispositionAndFreshVerificationEvenDuringSettingsOutage()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        var factory = MailboxReviewUpgradeTests.Audited(database);
        var now = DateTime.UtcNow;
        var group = ParticipantGroup.Create("Fixture", now);
        group.Add(1, ParticipantContact.Create("Synthetic", "Entry", Address), true, false, now);
        db.ParticipantGroups.Add(group);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await using (var migration = await factory.CreateDbContextAsync(Ct))
            await MailboxReviewMaintenance.ReconcileAsync(migration, now, Ct);

        var switches = FeatureCatalog.All.Aggregate(FeatureSelection.Defaults, (flags, entry) => flags.With(entry.Id, false));
        FeaturePolicy.Validate(switches);
        var baseline = SettingsBaseline.Default with
        {
            Locks = [.. FeatureCatalog.All.Select(f => f.Id)],
            Values = SettingsBaseline.Default.Values with { Features = switches }
        };
        var unavailable = false;
        var features = new FeatureAccess(new EfSettingsStore(factory, baseline), (_, _) => unavailable
            ? throw new InvalidOperationException("Simulated optional settings outage.")
            : Task.FromResult(new SettingsHostStatus(true, false, 1, 1, 1, 1, 10, 5, false)));
        var locked = await features.ReadAsync(Ct);
        Assert.All(FeatureCatalog.All, entry =>
        {
            Assert.Equal(SettingSource.Locked, locked.Source(entry.Id));
            Assert.False(locked.Values.Features.Available(entry.Id));
        });

        var keys = new EphemeralDataProtectionProvider();
        var protection = new PersonalDataExportKeyProtection(keys);
        var reviewer = keys.CreateProtector(nameof(MailboxReviewWorkflowTests));
        var caller = new MailboxReviewCaller("synthetic-session", _ => Task.FromResult(true),
            text => reviewer.Protect(text), text => reviewer.Unprotect(text));
        var actor = new HttpContextAccessor();
        var mail = new RecordingEmailService();
        var pdf = new RecordingPdfService();
        await using var services = new ServiceCollection()
            .AddSingleton<ISettingsReader>(features)
            .AddScoped(_ => factory.CreateDbContext())
            .AddScoped(_ => new MailboxReviewHandler(new EfMailboxReviewStore(factory), TimeProvider.System))
            .AddScoped(provider =>
            {
                var context = provider.GetRequiredService<RefTestManagementContext>();
                var queue = new JobEnqueueService(context, new RefTestInvitationTokenProtection(keys),
                    NullLogger<JobEnqueueService>.Instance, settingsReader: provider.GetRequiredService<ISettingsReader>());
                return new PersonalDataExportRequestService(context, queue, protection, new(),
                    NullLogger<PersonalDataExportRequestService>.Instance);
            })
            .AddScoped(provider => CreateHandler(provider.GetRequiredService<RefTestManagementContext>(),
                pdf, mail, new() { LockDurationMinutes = 5, MaxAttempts = 3 }, NullLoggerFactory.Instance))
            .BuildServiceProvider(validateScopes: true);

        async Task RequestAsync()
        {
            await using var api = services.CreateAsyncScope();
            await api.ServiceProvider.GetRequiredService<PersonalDataExportRequestService>().RequestAsync(Address, Ct);
        }

        async Task<bool> ConfirmAsync(string key)
        {
            await using var api = services.CreateAsyncScope();
            return await api.ServiceProvider.GetRequiredService<PersonalDataExportRequestService>().ConfirmAsync(key, Ct);
        }

        async Task<MailboxReviewReply> PreviewAsync(MailboxReviewAction action)
        {
            await using var api = services.CreateAsyncScope();
            return await api.ServiceProvider.GetRequiredService<MailboxReviewHandler>().PreviewAsync(Address, action, caller, Ct);
        }

        async Task<string?> ApplyAsync(MailboxReviewAction action, string? confirmation, bool resolved = false)
        {
            Assert.False(string.IsNullOrEmpty(confirmation));
            await using var api = services.CreateAsyncScope();
            try
            {
                actor.HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "reviewer")], "fixture"))
                };
                var reply = await api.ServiceProvider.GetRequiredService<MailboxReviewHandler>()
                    .ApplyAsync(Address, action, confirmation!, true, resolved, caller, Ct);
                return reply.ErrorCode;
            }
            finally
            {
                actor.HttpContext = null;
            }
        }

        async Task DeliverAsync()
        {
            await using var worker = services.CreateAsyncScope();
            var context = worker.ServiceProvider.GetRequiredService<RefTestManagementContext>();
            await MailboxReviewMaintenance.EnsureReadyAsync(context, Ct);
            var job = await context.Jobs.SingleAsync(j =>
                j.JobType == JobType.PersonalDataExportDeliveryEmail && j.Status == JobStatus.Pending, Ct);
            job.MarkAsProcessing(TimeSpan.FromMinutes(5));
            await context.SaveChangesAsync(Ct);
            await worker.ServiceProvider.GetRequiredService<PersonalDataExportDeliveryEmailJobHandler>().HandleAsync(job, Ct);
        }

        await RequestAsync();
        var original = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        var oldKey = protection.Unprotect(Assert.IsType<string>(original.ProtectedDeliveryKey));
        Assert.True(await ConfirmAsync(oldKey));
        // A separate staff request records a dispute after the PDF is rendered
        // but before the worker makes its final decision to contact the provider.
        mail.PrepareEmailAsync = async _ =>
        {
            Assert.NotNull(pdf.Document);
            Assert.Null(await ApplyAsync(RecordDispute, (await PreviewAsync(RecordDispute)).Confirmation));
        };
        await DeliverAsync();
        mail.PrepareEmailAsync = null;
        Assert.Equal(1, mail.PreparationCount);
        Assert.Empty(mail.Recipients);
        var marker = await db.MailboxReviewRequirements.AsNoTracking().SingleAsync(Ct);
        var stream = marker.Id.ToString();
        var held = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(marker.Id, held.MailboxReviewRequirementId);
        Assert.NotNull(held.VerifiedAt);
        Assert.Empty(held.Email);
        Assert.Equal("NOT_AVAILABLE", (await PreviewAsync(Clear)).ErrorCode);

        unavailable = true;
        Assert.Null(await features.TryReadAsync(Ct));
        var review = await PreviewAsync(Acknowledge);
        Assert.Equal(MailboxInterruptionKind.Export, review.Interruption);
        Assert.Null(await ApplyAsync(Acknowledge, review.Confirmation));
        Assert.Equal("INVALID_PREVIEW", await ApplyAsync(Acknowledge, review.Confirmation));
        await RequestAsync();
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(r => r.KeyHash != null, Ct));
        var release = await PreviewAsync(Clear);
        Assert.Equal("INVALID_INPUT", await ApplyAsync(Clear, release.Confirmation));
        Assert.True(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.Null(await ApplyAsync(Clear, release.Confirmation, resolved: true));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.False(await ConfirmAsync(oldKey));
        Assert.Empty(mail.Recipients);

        await RequestAsync();
        var fresh = await db.PersonalDataExportRequests.AsNoTracking().SingleAsync(r => r.KeyHash != null, Ct);
        Assert.NotEqual(original.Id, fresh.Id);
        var newKey = protection.Unprotect(Assert.IsType<string>(fresh.ProtectedDeliveryKey));
        Assert.True(await ConfirmAsync(newKey));
        await DeliverAsync();
        Assert.Single(mail.Recipients);
        Assert.Single(Assert.IsType<Application.Models.PersonalDataExportDocumentData>(pdf.Document).Memberships);
        var delivered = await db.AuditEvents.SingleAsync(e => e.Type == PersonalDataExportDeliveredEvent.EventType, Ct);
        Assert.Equal(fresh.Id.ToString(), delivered.StreamId);
        var followUp = await db.AuditEvents.SingleAsync(e => e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Ct);
        Assert.Equal(original.Id.ToString(), followUp.StreamId);
        Assert.Equal("""{"followUpRequired":true}""", followUp.Data);
        var history = await db.AuditEvents.Where(e => e.StreamId == stream).OrderBy(e => e.Version).ToArrayAsync(Ct);
        Assert.Equal(["MailboxReviewRaised", "MailboxReviewInterruptionHandled", "MailboxReviewCleared"],
            history.Select(e => e.Type));
        Assert.All(history, e =>
        {
            Assert.Equal("reviewer", e.ActorName);
            Assert.Empty(e.ActorEmail);
            Assert.Null(e.Data);
        });
    }
}
