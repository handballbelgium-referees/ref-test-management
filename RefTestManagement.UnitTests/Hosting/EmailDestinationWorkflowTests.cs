using System.Net;
using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class EmailDestinationWorkflowTests
{
    private const string Old = "https://previous.example.invalid";
    private const string Current = "https://current.example.invalid:8443";

    private static (SettingsValues Values, EmailDestinationPolicy Destinations) Bind(
        HostingMode mode, string candidate, string approved, bool resume)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["EmailConfiguration:BaseUrl"] = candidate;
        config["EmailTrust:ApplicationOrigin"] = approved;
        foreach (var feature in FeatureCatalog.All)
            config[feature.Key] = (resume && feature.Id == SettingId.FeatureDispatchInvitations).ToString();

        var services = new ServiceCollection();
        var baseline = DeploymentSettings.Create(config, mode, services);
        using var provider = services.BuildServiceProvider();
        return (baseline.Values, provider.GetRequiredService<EmailDestinationPolicy>());
    }

    [Theory]
    [InlineData(HostingMode.All, false)]
    [InlineData(HostingMode.Worker, false)]
    [InlineData(HostingMode.All, true)]
    [InlineData(HostingMode.Worker, true)]
    public async Task HeldInvitationUsesOnlyTheApprovedOriginAtDispatchAndExpiresNormally(
        HostingMode mode, bool expired)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        using var database = SqliteTestDatabase.Create();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var receipts = FeatureDeliveryTests.Receipts(database, clock);
        var capture = new Capture();
        using var client = new HttpClient(capture);
        var producer = Bind(mode == HostingMode.All ? mode : HostingMode.Api, Old, Old, false);
        Assert.All(FeatureCatalog.All, item => Assert.False(producer.Values.Features[item.Id]));

        await using var db = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        db.RefTestTitles.Add(title);
        await db.SaveChangesAsync(ct);
        var attempt = RefTest.Create(title.Id, "Sample", "Fixture", "test@example.invalid", 10, 30,
            ["q1"], sendInvitationAutomatically: true, sendResultsAutomatically: true, now: clock.Now);
        var issued = attempt.GetIssuedToken();
        attempt.StoreProtectedInvitationToken(protection.Protect(issued));
        var payload = JsonSerializer.Serialize(new InvitationEmailPayload(attempt.Id, attempt.Token,
            attempt.ScheduleRevision, InvitationIntent.Automatic));
        Assert.False(payload.Contains(Old, StringComparison.Ordinal));
        var job = Job.Create(JobType.InvitationEmail, payload, now: clock.Now, refTestId: attempt.Id);
        db.RefTests.Add(attempt);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);

        async Task ProcessAsync(string candidate, string approval, bool resume)
        {
            var (values, destinations) = Bind(mode, candidate, approval, resume);
            var mail = PersonalDataExportEmailTests.CreateService(client, NullLogger<EmailService>.Instance,
                destinations: destinations);
            var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService,
                InvitationEmailJobHandlerTests.NoOpSubscriptionProxy>();
            var handler = new InvitationEmailJobHandler(mail, db, subscriptions, protection,
                NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: clock,
                features: FeatureCreationTests.Access(values), receipts: receipts);
            job.MarkAsProcessing(TimeSpan.FromMinutes(2), clock.Now);
            await db.SaveChangesAsync(ct);
            await handler.HandleAsync(job, ct);
            await db.SaveChangesAsync(ct);
        }

        await ProcessAsync(Old, Old, false);
        Assert.Equal(JobDisposition.Held, job.Disposition);
        var version = job.Version;
        var error = await Assert.ThrowsAsync<MailConfigurationException>(() => ProcessAsync(Current, Old, false));
        Assert.Equal(MailField.BaseUrl, error.Field);
        Assert.Equal(version, (await db.Jobs.AsNoTracking().SingleAsync(ct)).Version);
        Assert.Empty(capture.Destinations);

        clock.Now = expired ? clock.Now.AddYears(1) : clock.Now.AddMinutes(2);
        await ProcessAsync(Current, Current, true);
        if (expired)
        {
            Assert.Equal(JobDisposition.Obsolete, job.Disposition);
            Assert.Empty(capture.Destinations);
            Assert.False(await db.MailDispatchReceipts.AnyAsync(ct));
            return;
        }

        Assert.True(capture.Destinations.Count == 1 && capture.Destinations[0] == Current);
        Assert.True(capture.IncludesToken(issued));
        Assert.Equal(DispatchState.Accepted, (await db.MailDispatchReceipts.SingleAsync(ct)).State);
        Assert.NotNull(attempt.InvitationSentAt);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTime Now { get; set; } = DateTime.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Capture : HttpMessageHandler
    {
        public List<string> Destinations { get; } = [];
        private string _html = "";
        public bool IncludesToken(string issued) =>
            _html.Contains($"{Current}/ref-test?lang=en#{Uri.EscapeDataString(issued)}'", StringComparison.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            _html = body.RootElement.GetProperty("htmlContent").GetString()!;
            Destinations.Add(_html.Contains(Old, StringComparison.Ordinal) ? Old :
                _html.Contains(Current, StringComparison.Ordinal) ? Current : "");
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
