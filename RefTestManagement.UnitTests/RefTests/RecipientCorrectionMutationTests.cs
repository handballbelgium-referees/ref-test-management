using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RecipientCorrectionMutationTests : IAsyncLifetime
{
    private const string Original = "original@example.invalid";
    private const string Corrected = "corrected@example.invalid";
    private const string Mutation = """
        mutation Edit($input: UpdateRefTestDetailsInput!) {
          updateRefTestDetails(input: $input) {
            refTest { id result: recipientCorrectionOutcome }
            errors { __typename }
          }
        }
        """;
    private const string Detail = """
        query Read($id: ID!) {
          refTest(id: $id) { ... on RefTest { result: recipientCorrectionOutcome } }
        }
        """;
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2031, 1, 1, 9, 0, 0, DateTimeKind.Utc);
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();
    private readonly RefTestSubscriptionStreamTests.Grants _live = new(UpdateDetails, ViewDetail, SendInvitations);
    private readonly Settings _settings = new();
    private readonly Clock _clock = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private RefTest _attempt = null!;
    private string _id = null!;

    public async ValueTask InitializeAsync()
    {
        var factory = new SettingsTestFactory(() => _database.CreateContext(new AuditSaveChangesInterceptor(
            new HttpContextAccessor(), new AuditLogOptions().ExcludeEntity<Job>().ExcludeEntity<MailDispatchReceipt>())));
        await using (var seed = factory.CreateDbContext())
        {
            var title = RefTestTitle.Create("Correction");
            _attempt = RefTest.Create(title.Id, "Test", "Fixture", Original, 1, 30, ["q1"], true, false,
                now: Now, schedule: new(InvitationMode.AtOpening, Now, Now, Now.AddDays(1), "UTC"));
            _attempt.SendInvitation(Now);
            _attempt.AcceptPrivacyNotice("v1", Now);
            seed.AddRange(title, _attempt);
            await seed.SaveChangesAsync(Cancellation);
        }
        var keys = new EphemeralDataProtectionProvider();
        _app = await StartApiTestServerAsync(factory, services =>
        {
            services.AddSingleton<ILivePermissionVerifier>(_live);
            services.AddSingleton(FeatureCreationTests.Access(_settings));
            services.AddSingleton<IRecipientCorrectionUnitOfWork>(new EfRecipientCorrectionUnitOfWork(factory,
                new RefTestInvitationTokenProtection(keys), keys, _clock, new(), new()));
        });
        _client = _app.GetTestClient();
        _client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using var list = await ExecuteGraphQlAsync(_client, "{ refTests(first: 1) { nodes { id } } }", Cancellation, ViewList);
        Assert.Empty(GraphQlErrors(list));
        _id = list.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes")[0].GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task UnknownPersistenceOutcomeDoesNotExposeTheUnderlyingFailure()
    {
        var error = await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() =>
            RefTestUpdateMutations.UpdateRefTestDetailsAsync(
                new(_attempt.Id, "Test", "Fixture", Corrected, ExpectedVersion: _attempt.Version,
                    ConfirmSameParticipant: true), new UnavailableStore(), Cancellation));
        var detail = Assert.Single(error.Errors);
        Assert.Equal("REFTEST_OUTCOME_UNKNOWN", detail.Code);
        Assert.DoesNotContain("private-canary", detail.Message);
        Assert.Null(detail.Exception);
        Assert.Null(error.InnerException);
    }

    private sealed class UnavailableStore : IRecipientCorrectionUnitOfWork
    {
        public Task<RecipientCorrectionResult> ExecuteAsync(RecipientCorrection command, CancellationToken cancellationToken) =>
            throw new DbUpdateException("private-canary");
    }

    [Fact]
    public async Task LegacyUnconfirmedAndDuplicateWritesCannotChangeACommittedDecision()
    {
        using var legacy = await ExecuteGraphQlWithVariablesAsync(_client,
            Mutation.Replace("result: recipientCorrectionOutcome", "firstName lastName email"),
            new { input = new { id = _id, firstName = "Test", lastName = "Fixture", email = Corrected } },
            Cancellation, ViewDetail, UpdateDetails);
        AssertCode(legacy, RecipientCorrectionException.Stale);
        using var unconfirmed = await EditAsync(Input(confirm: false), ViewDetail, UpdateDetails);
        AssertCode(unconfirmed, RecipientCorrectionException.Confirmation);
        await AssertOriginalAsync();

        var command = Input(send: true);
        using var queued = await EditAsync(command, ViewDetail, UpdateDetails, SendInvitations);
        var payload = SuccessfulAttempt(queued);
        Assert.Equal("REQUESTED", payload.GetProperty("result").GetString());
        Assert.Equal(_id, payload.GetProperty("id").GetString());
        using var duplicate = await EditAsync(command, ViewDetail, UpdateDetails, SendInvitations);
        AssertCode(duplicate, RecipientCorrectionException.Stale);
        using var reversal = await EditAsync(Input(email: Original), ViewDetail, UpdateDetails);
        AssertCode(reversal, RecipientCorrectionException.Stale);

        await using var check = _database.CreateContext();
        var stored = await check.RefTests.SingleAsync(Cancellation);
        Assert.Equal(Corrected, stored.Email);
        Assert.Equal(_attempt.Version + 1, stored.Version);
        Assert.Null(stored.InvitationSentAt);
        Assert.NotNull(stored.ProtectedInvitationToken);
        Assert.Equal(JobType.InvitationEmail, (await check.Jobs.SingleAsync(Cancellation)).JobType);
        Assert.False(queued.RootElement.GetRawText().Contains(stored.Token, StringComparison.Ordinal));
        Assert.False(queued.RootElement.GetRawText().Contains(stored.ProtectedInvitationToken, StringComparison.Ordinal));
        using var reread = await ExecuteGraphQlWithVariablesAsync(_client, Detail, new { id = _id },
            Cancellation, ViewDetail, UpdateDetails);
        Assert.Empty(GraphQlErrors(reread));
        Assert.Equal(JsonValueKind.Null, reread.RootElement.GetProperty("data").GetProperty("refTest")
            .GetProperty("result").ValueKind);
    }

    [Fact]
    public async Task LiveUpdateAndSendChecksAreIndependentAndRevocationNeedsNoOptionalFeature()
    {
        _live.Permissions.Remove(UpdateDetails);
        using var revoked = await EditAsync(Input(), UpdateDetails, ViewDetail);
        AssertCode(revoked, "AUTH_NOT_AUTHORIZED");
        _live.Permissions.Add(UpdateDetails);
        using var absent = await EditAsync(Input(send: true), UpdateDetails, ViewDetail);
        AssertCode(absent, "REFTEST_FORBIDDEN");
        _live.Permissions.Remove(SendInvitations);
        using var lost = await EditAsync(Input(send: true), UpdateDetails, ViewDetail, SendInvitations);
        AssertCode(lost, "REFTEST_FORBIDDEN");
        await AssertOriginalAsync();

        _settings.Outage = true;
        using var result = await ExecuteGraphQlWithVariablesAsync(_client,
            Mutation.Replace("result: recipientCorrectionOutcome", ""), new { input = Input() }, Cancellation, UpdateDetails);
        Assert.Equal(_id, SuccessfulAttempt(result).GetProperty("id").GetString());
        await using var check = _database.CreateContext();
        var stored = await check.RefTests.SingleAsync(Cancellation);
        Assert.Equal(Corrected, stored.Email);
        Assert.False(_attempt.Token == stored.Token);
        Assert.Null(stored.InvitationSentAt);
        Assert.False(await check.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task ChangedSwitchesUnavailableSettingsAndTheExclusiveDeadlineRejectTheWholeRequest()
    {
        foreach (var feature in new[] { SettingId.FeatureRequestInvitations, SettingId.FeatureDispatchInvitations })
        {
            _settings.Disabled = feature;
            using var paused = await EditAsync(Input(send: true), UpdateDetails, ViewDetail, SendInvitations);
            AssertCode(paused, FeatureAccess.Disabled);
        }
        _settings.Disabled = null;
        _settings.Outage = true;
        using var unavailable = await EditAsync(Input(send: true), UpdateDetails, ViewDetail, SendInvitations);
        AssertCode(unavailable, FeatureAccess.Unavailable);
        _settings.Outage = false;
        _clock.Current = Now.AddDays(1);
        using var closed = await EditAsync(Input(send: true), UpdateDetails, ViewDetail, SendInvitations);
        AssertCode(closed, "REFTEST_WINDOW_CLOSED");
        await AssertOriginalAsync();

        using var deferred = await EditAsync(Input(), UpdateDetails, ViewDetail);
        Assert.Equal("INELIGIBLE", SuccessfulAttempt(deferred).GetProperty("result").GetString());
        await using var check = _database.CreateContext();
        Assert.False(await check.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task AliasStillRequiresBothFieldPoliciesAndCredentialsCannotBeSelected()
    {
        using var detailOnly = await ExecuteGraphQlWithVariablesAsync(_client, Detail, new { id = _id },
            Cancellation, ViewDetail);
        AssertCode(detailOnly, "AUTH_NOT_AUTHORIZED");
        foreach (var field in new[] { "token", "protectedInvitationToken", "issuedToken" })
        {
            using var projection = await ExecuteGraphQlWithVariablesAsync(_client,
                Mutation.Replace("recipientCorrectionOutcome", field), new { input = Input() }, Cancellation,
                UpdateDetails, ViewDetail, SendInvitations);
            Assert.NotEmpty(GraphQlErrors(projection));
            using var node = await ExecuteGraphQlWithVariablesAsync(_client,
                Detail.Replace("refTest(id:", "node(id:").Replace("recipientCorrectionOutcome", field),
                new { id = _id }, Cancellation, All);
            Assert.NotEmpty(GraphQlErrors(node));
        }
        await AssertOriginalAsync();
        // Avoid committing a mailbox change just to ask for a field without detail access.
        using var updateOnly = await EditAsync(Input(email: Original, confirm: false), UpdateDetails);
        AssertCode(updateOnly, "AUTH_NOT_AUTHORIZED");
        await AssertOriginalAsync();
    }

    [Fact]
    public async Task PrivateReviewAndTypedStatusErrorsRemainDistinct()
    {
        await using var db = _database.CreateContext();
        await db.AuditEvents.Where(e => e.Type == "RefTestCreated").ExecuteDeleteAsync(Cancellation);
        using var review = await EditAsync(Input(), UpdateDetails, ViewDetail);
        AssertCode(review, RecipientCorrectionException.Review);
        await AssertOriginalAsync();

        var attempt = await db.RefTests.SingleAsync(Cancellation);
        attempt.Start("v1", Now);
        await db.SaveChangesAsync(Cancellation);
        using var started = await EditAsync(Input(version: attempt.Version), UpdateDetails, ViewDetail);
        AssertTypedError(started, "InvalidRefTestStatusError");
        db.RefTests.Remove(attempt);
        await db.SaveChangesAsync(Cancellation);
        using var missing = await EditAsync(Input(), UpdateDetails, ViewDetail);
        AssertTypedError(missing, "RefTestNotFoundError");
    }

    private object Input(bool send = false, bool confirm = true, string email = Corrected, long? version = null) => new
    {
        id = _id, firstName = "Test", lastName = "Fixture", email,
        expectedVersion = version ?? _attempt.Version, confirmSameParticipant = confirm, resendInvitation = send
    };

    private Task<JsonDocument> EditAsync(object input, params string[] permissions) =>
        ExecuteGraphQlWithVariablesAsync(_client, Mutation, new { input }, Cancellation, permissions);

    private static JsonElement SuccessfulAttempt(JsonDocument response)
    {
        Assert.Empty(GraphQlErrors(response));
        var payload = response.RootElement.GetProperty("data").GetProperty("updateRefTestDetails");
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("errors").ValueKind);
        return payload.GetProperty("refTest");
    }

    private static void AssertTypedError(JsonDocument response, string type)
    {
        Assert.Empty(GraphQlErrors(response));
        var payload = response.RootElement.GetProperty("data").GetProperty("updateRefTestDetails");
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("refTest").ValueKind);
        Assert.Equal(type, Assert.Single(payload.GetProperty("errors").EnumerateArray()).GetProperty("__typename").GetString());
    }

    private void AssertCode(JsonDocument response, string code)
    {
        var error = Assert.Single(GraphQlErrors(response));
        Assert.Equal(code, error.GetProperty("extensions").GetProperty("code").GetString());
        foreach (var value in new[] { Original, Corrected, _attempt.Token, _attempt.GetIssuedToken() })
            Assert.False(error.GetRawText().Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    private async Task AssertOriginalAsync()
    {
        await using var db = _database.CreateContext();
        var current = await db.RefTests.SingleAsync(Cancellation);
        Assert.Equal(_attempt.Version, current.Version);
        Assert.Equal(Original, current.Email);
        Assert.True(_attempt.Token == current.Token);
        Assert.NotNull(current.PrivacyNoticeAcceptedAt);
        Assert.NotNull(current.InvitationSentAt);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTime Current { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class Settings : ISettingsStore
    {
        internal SettingId? Disabled { get; set; }
        internal bool Outage { get; set; }

        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            if (Outage) throw new InvalidOperationException();
            var features = FeatureSelection.Defaults.With(SettingId.FeatureRotateLink, false);
            return FeatureCreationTests.Reader(SettingsBaseline.Default.Values with
            {
                Features = Disabled is { } feature ? features.With(feature, false) : features
            }).ReadAsync(ct);
        }

        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _database.Dispose();
    }
}
