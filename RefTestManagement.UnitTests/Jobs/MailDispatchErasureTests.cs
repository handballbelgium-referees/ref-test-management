using System.Net;
using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailDispatchErasureTests
{
    [Theory]
    [InlineData(true, "before")]
    [InlineData(false, "before")]
    [InlineData(true, "prepare")]
    [InlineData(false, "prepare")]
    [InlineData(true, "accepted")]
    [InlineData(false, "accepted")]
    [InlineData(true, "rejected")]
    [InlineData(false, "rejected")]
    [InlineData(true, "unknown")]
    [InlineData(false, "unknown")]
    public async Task ErasureWinsDuringPreparationAndRedactsInFlightHandoffs(bool invitation, string phase)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var worker = db.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (_, job) = invitation
            ? await InvitationEmailJobHandlerTests.CreateInvitationJobAsync(worker, protection, ct)
            : await ResultEmailJobHandlerTests.CreateResultJobAsync(worker, ct);
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        await worker.SaveChangesAsync(ct);

        async Task Erase()
        {
            await using var eraser = db.CreateContext();
            var row = await eraser.RefTests.SingleAsync(ct);
            await new RefTestPrivacyErasureService(eraser).EraseAsync(row, ErasureInitiator.Participant, ct);
        }

        if (phase == "before") await Erase();
        var transport = new Transport(phase, Erase);
        using var client = new HttpClient(transport);
        var templates = DispatchProxy.Create<IEmailTemplateService, Preparation>();
        var pdf = DispatchProxy.Create<IRefTestResultsPdfService, Preparation>();
        if (phase == "prepare")
        {
            object preparation = invitation ? templates : pdf;
            ((Preparation)preparation).DuringPreparation = Erase;
        }
        var mail = new EmailService(NullLogger<EmailService>.Instance,
            new EmailConfiguration { BrevoApiKey = "fixture", BrevoApiUrl = "https://mail.example.invalid" },
            LanguageConfiguration.CreateDefault(), new ScoreConfiguration(), new RefTestExpirationConfiguration(),
            pdf, templates, new TranslationService(), client);
        var events = DispatchProxy.Create<IRefTestSubscriptionService, ResultEmailJobHandlerTests.NoOpSubscriptionProxy>();
        IJobHandler handler = invitation
            ? new InvitationEmailJobHandler(mail, worker, events, protection, NullLogger<InvitationEmailJobHandler>.Instance)
            : new ResultEmailJobHandler(mail,
                DispatchProxy.Create<IIhfRulesQuestionsService, ResultEmailJobHandlerTests.QuestionServiceProxy>(),
                worker, events, NullLogger<ResultEmailJobHandler>.Instance);

        if (phase == "unknown")
            await Assert.ThrowsAsync<EmailException>(() => handler.HandleAsync(job, ct));
        else
            await handler.HandleAsync(job, ct);

        Assert.Equal(phase is "before" or "prepare" ? 0 : 1, transport.Requests);
        await using var verify = db.CreateContext();
        var erased = await verify.RefTests.SingleAsync(ct);
        Assert.True(erased.IsAnonymized);
        Assert.Null(erased.InvitationDispatchJobId);
        Assert.Null(erased.ResultsSentAt);
        Assert.Null(erased.InvitationSentAt);
        var cancelled = await verify.Jobs.SingleAsync(ct);
        Assert.Equal(JobStatus.Cancelled, cancelled.Status);
        Assert.Empty(cancelled.Payload);
        if (transport.Requests != 0)
            Assert.Contains(phase, cancelled.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        var queue = new EfJobQueueStore(verify, NullLogger<EfJobQueueStore>.Instance);
        Assert.Null(await queue.ClaimJobAsync(job.Id, 3, TimeSpan.FromMinutes(1), ct));
    }

    public class Preparation : DispatchProxy
    {
        public Func<Task>? DuringPreparation { get; set; }

        protected override object Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(IRefTestResultsPdfService.GenerateRefTestResultsPdfAsync) => PrepareAsync(new byte[] { 1 }),
            nameof(IEmailTemplateService.BuildCompleteInvitationEmailAsync) or
            nameof(IEmailTemplateService.BuildCompleteResultsEmailAsync) => PrepareAsync("Fixture"),
            _ => throw new NotSupportedException()
        };

        private async Task<T> PrepareAsync<T>(T result)
        {
            if (DuringPreparation is { } run)
            {
                DuringPreparation = null;
                await run();
            }
            return result;
        }
    }

    private sealed class Transport(string phase, Func<Task> erase) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (phase != "prepare") await erase();
            if (phase == "unknown") throw new HttpRequestException("Response lost");
            return new HttpResponseMessage(phase == "rejected" ? HttpStatusCode.BadRequest : HttpStatusCode.Accepted);
        }
    }
}
