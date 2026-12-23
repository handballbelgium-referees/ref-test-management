using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Controllers;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class OrganizerReturnCompletionTests
{
    public static IEnumerable<object[]> Providers()
    {
        yield return ["SQLite"];
        foreach (var provider in new[] { "PG", "MYSQL", "MSSQL" })
            if (Environment.GetEnvironmentVariable($"R81_{provider}_PORT") is not null)
                yield return [provider];
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task OnlyOneServerMayCompleteEachAttempt(string provider)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new OrganizerReturnDatabaseFixture(provider);
        await database.InitializeAsync(ct);
        var keys = new EphemeralDataProtectionProvider();
        var clock = new Clock();
        var grants = new Grants();
        var barrier = new BeforeInsert();
        var organizer = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "fixture")], "test"));

        async Task<WebApplication> Start()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddControllers().AddApplicationPart(typeof(AccountController).Assembly);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton<IPermissionSnapshotService>(grants);
            builder.Services.AddSingleton<ILivePermissionVerifier>(grants);
            builder.Services.AddSingleton(new OrganizerReturnIntent(keys, clock));
            builder.Services.AddScoped<OrganizerReturnCompletion>();
            builder.Services.AddDbContextFactory<RefTestManagementContext>(options =>
            {
                database.Configure(options);
                options.AddInterceptors(barrier);
            });
            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                context.User = context.Request.Headers["X-Fixture-Identity"].ToString() switch
                {
                    "signed-out" => new ClaimsPrincipal(new ClaimsIdentity()),
                    "other" => new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "other")], "test")),
                    _ => organizer
                };
                await next();
            });
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync(ct);
            return app;
        }

        await using var first = await Start();
        await using var second = await Start();
        using var a = new HttpClient { BaseAddress = new Uri(first.Urls.Single()) };
        using var b = new HttpClient { BaseAddress = new Uri(second.Urls.Single()) };

        async Task<Session> Issue() =>
            (await a.GetFromJsonAsync<Session>("/Account/Session", ct))!;

        async Task<bool> Claim(HttpClient client, string reference, string? who = null, bool protocol = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Account/CompleteReturn");
            request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            if (who is not null) request.Headers.Add("X-Fixture-Identity", who);
            if (protocol) request.Headers.Add("X-Organizer-Return-Protocol", "3");
            request.Headers.Add("X-Organizer-Return", reference);
            request.Headers.Add("X-Organizer-Target", "questions");
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<Decision>(ct))!.Accepted;
        }

        async Task<bool> Cancel(HttpClient client, string evidence, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Account/CancelReturn");
            request.Headers.Add("Origin", origin ?? client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            request.Headers.Add("X-Fixture-Identity", "signed-out");
            request.Headers.Add("X-Organizer-Return-Protocol", "3");
            request.Headers.Add("X-Organizer-Cancellation", evidence);
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            return (await response.Content.ReadFromJsonAsync<Cancellation>(ct))!.Canceled;
        }

        using var get = await a.GetAsync("/Account/CompleteReturn", ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        await using var verify = database.Open();
        var business = new OperationReceiptStore(verify, "business", "unrelated", clock.GetUtcNow().UtcDateTime.AddDays(1));
        business.Stage("existing");
        await verify.SaveChangesAsync(ct);

        var reference = (await Issue()).ReturnReference;
        grants.AllowQuestions = false;
        Assert.False(await Claim(a, reference));
        grants.AllowQuestions = true;
        Assert.False(await Claim(b, "unrecognized"));
        barrier.Unavailable = true;
        Assert.False(await Claim(b, reference));
        barrier.Unavailable = false;
        Assert.Equal(1, await verify.OperationReceipts.CountAsync(ct));

        for (var repeat = 0; repeat < 3; repeat++)
        {
            var current = repeat == 0 ? reference : (await Issue()).ReturnReference;
            barrier.SynchronizePair();
            var results = await Task.WhenAll(Claim(a, current), Claim(b, current));
            Assert.Single(results, won => won);
            Assert.False(await Claim(a, current));
            Assert.False(await Claim(b, current));
            Assert.Equal(repeat + 2, await verify.OperationReceipts.CountAsync(ct));
        }
        using var cancelGet = await a.GetAsync("/Account/CancelReturn", ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, cancelGet.StatusCode);
        var canceled = await Issue();
        Assert.False(await Cancel(a, canceled.ReturnReference));
        Assert.False(await Claim(a, canceled.ReturnCancellation));
        Assert.False(await Cancel(a, canceled.ReturnCancellation, "https://unrelated.invalid"));
        Assert.False(await Claim(a, canceled.ReturnReference, "other"));
        Assert.False(await Claim(a, canceled.ReturnReference, protocol: false));
        barrier.Unavailable = true;
        Assert.False(await Cancel(a, canceled.ReturnCancellation));
        barrier.Unavailable = false;
        Assert.Equal(4, await verify.OperationReceipts.CountAsync(ct));

        for (var repeat = 0; repeat < 3; repeat++)
        {
            var cancellationFirst = repeat == 0 ? canceled : await Issue();
            Assert.True(await Cancel(a, cancellationFirst.ReturnCancellation));
            Assert.True(await Cancel(b, cancellationFirst.ReturnCancellation));
            Assert.False(await Claim(b, cancellationFirst.ReturnReference));

            var completionFirst = await Issue();
            Assert.True(await Claim(b, completionFirst.ReturnReference));
            Assert.False(await Cancel(a, completionFirst.ReturnCancellation));
            Assert.False(await Claim(a, completionFirst.ReturnReference));

            var race = await Issue();
            barrier.SynchronizePair();
            var results = await Task.WhenAll(Cancel(a, race.ReturnCancellation), Claim(b, race.ReturnReference));
            Assert.Single(results, won => won);
            Assert.Equal(results[0], await Cancel(b, race.ReturnCancellation));
            Assert.False(await Claim(a, race.ReturnReference));
        }

        Assert.Equal(13, await verify.OperationReceipts.CountAsync(ct));
        var expired = await Issue();
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(await Claim(a, expired.ReturnReference));
        Assert.False(await Cancel(b, expired.ReturnCancellation));
        await OperationReceiptCleanupService.RemoveExpiredAsync(verify, clock, ct);
        Assert.Equal(13, await verify.OperationReceipts.CountAsync(ct));
        clock.Advance(TimeSpan.FromHours(2));
        await OperationReceiptCleanupService.RemoveExpiredAsync(verify, clock, ct);
        Assert.Equal("business", (await verify.OperationReceipts.AsNoTracking().SingleAsync(ct)).Id);
        Assert.False(await Claim(b, reference));
        Assert.False(await Cancel(a, canceled.ReturnCancellation));
        Assert.True(await Claim(a, (await Issue()).ReturnReference));
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
    }

    private sealed record Session(string ReturnReference, string ReturnCancellation);
    private sealed record Decision(bool Accepted);
    private sealed record Cancellation(bool Canceled);

    private sealed class BeforeInsert : SaveChangesInterceptor
    {
        private TaskCompletionSource? ready;
        private int remaining;
        public bool Unavailable { get; set; }

        public void SynchronizePair()
        {
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            remaining = 2;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Unavailable) throw new DbUpdateException("Simulated store interruption");
            if (ready is not null && !ready.Task.IsCompleted)
            {
                if (Interlocked.Decrement(ref remaining) == 0) ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
            return result;
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class Grants : IPermissionSnapshotService, ILivePermissionVerifier
    {
        public bool AllowQuestions { get; set; }
        public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string permission, CancellationToken ct = default) =>
            Task.FromResult(permission == Permissions.RefTests.ViewDetail ||
                (AllowQuestions && permission == Permissions.RefTests.ViewDetailQuestions));

        public Task<IReadOnlySet<string>?> GetCurrentPermissionsAsync(ClaimsPrincipal principal, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<string>?>(new HashSet<string> { Permissions.RefTests.All });

        public Task<IReadOnlySet<string>?> RefreshForSubjectAsync(ClaimsPrincipal principal, CancellationToken ct = default) =>
            GetCurrentPermissionsAsync(principal, ct);
    }
}
