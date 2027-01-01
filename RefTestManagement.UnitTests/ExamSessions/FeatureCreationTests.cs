using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureCreationTests
{
    internal static FeatureAccess Access(ISettingsStore store) => new(store, (_, _) =>
        Task.FromResult(new SettingsHostStatus(true, false, 1, 1, 1, 1, 10, 5, false)));

    internal static FeatureAccess Access(SettingsValues? values = null) =>
        Access(new TestStore(values ?? SettingsBaseline.Default.Values));

    internal static ISettingsReader Reader(SettingsValues? values = null) => Access(values);

    private sealed class TestStore(SettingsValues values) : ISettingsStore
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) =>
            Task.FromResult(SettingsResolver.Resolve(SettingsBaseline.Default with { Values = values },
                0, ImmutableDictionary<SettingId, SettingValue>.Empty));

        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData(FeatureCreateStandalone)]
    [InlineData(FeatureCreateBatch)]
    [InlineData(FeatureCreateSessions)]
    [InlineData(FeatureSubmitForApproval)]
    [InlineData(FeatureChooseQuestions)]
    [InlineData(FeatureIndividualDraw)]
    [InlineData(FeatureCustomScoring)]
    [InlineData(FeatureCustomPublication)]
    [InlineData(FeatureNewAutoInvitations)]
    [InlineData(FeatureNewAutoResults)]
    public void ExplicitChoicesHaveIndependentRequirements(SettingId id)
    {
        void Submit(FeatureSelection selection, bool session) =>
            FeaturePolicy.RequireCreation(selection, session, 2, id == FeatureSubmitForApproval,
                id == FeatureChooseQuestions, id == FeatureIndividualDraw, id == FeatureNewAutoInvitations,
                id == FeatureNewAutoResults, null, null, 3600, id == FeatureCustomScoring, id == FeatureCustomPublication);
        foreach (var session in new[] { false, true })
        {
            Submit(FeatureSelection.Defaults, session);
            var disabled = FeatureSelection.Defaults.With(id, false);
            if (session && id is FeatureCreateStandalone or FeatureCreateBatch || !session && id == FeatureCreateSessions)
                Submit(disabled, session);
            else
            {
                var refusal = Assert.Throws<SettingsValidationException>(() => Submit(disabled, session));
                Assert.Equal(id, refusal.Id);
                Assert.Equal("FEATURE_DISABLED", refusal.Code);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DefaultScheduleSurvivesButNoAlternativeDateInputBypassesTheCheck(bool session)
    {
        var selection = FeatureSelection.Defaults.With(FeatureCustomWindows, false);
        var now = DateTimeOffset.UnixEpoch;
        var normal = new RefTestScheduleRequest(InvitationMode.AsSoonAsEligible, "Europe/Brussels",
            Validity: TimeSpan.FromHours(1));
        void Submit(RefTestScheduleRequest? schedule, DateTime? legacy = null) =>
            FeaturePolicy.RequireCreation(selection, session, 1, false, false, false,
                schedule?.Mode != InvitationMode.Disabled, false, legacy, schedule, 3600, false, false);
        Submit(null);
        Submit(normal);
        Submit(normal with { Mode = InvitationMode.Disabled });
        Assert.Throws<SettingsValidationException>(() => Submit(null, now.UtcDateTime));
        foreach (var changed in new[]
                 {
                     normal with { Mode = InvitationMode.Scheduled }, normal with { Mode = InvitationMode.AtOpening },
                     normal with { InvitationAt = now }, normal with { OpensAt = now }, normal with { StartBefore = now },
                     normal with { Validity = TimeSpan.FromSeconds(3599) }
                 })
            Assert.Equal(FeatureCustomWindows, Assert.Throws<SettingsValidationException>(() => Submit(changed)).Id);
    }

    [Fact]
    public async Task AFixedSessionRequiresCurrentCreationOptionsAndDefaultsBeforeContactingTheBank()
    {
        using var fixture = new ExamSessionFixture();
        var ct = TestContext.Current.CancellationToken;
        var command = ExamSessionFixture.Create(1, ExamQuestionSelection.Fixed);
        var defaults = SettingsBaseline.Default.Values;
        var current = new ExamSessionFixture.CreationSettings(defaults with
        {
            Features = defaults.Features.With(FeatureChooseQuestions, false)
        });
        var handler = fixture.Handler(settingsReader: current);
        var disabled = await Assert.ThrowsAsync<SettingsValidationException>(() => handler.HandleAsync(command, ct));
        Assert.Equal(FeatureChooseQuestions, disabled.Id);
        Assert.Equal("FEATURE_DISABLED", disabled.Code);
        current.Values = defaults;
        var stale = command with { Setup = command.Setup with { ExpectedCreationMarker = "obsolete" } };
        var refused = await Assert.ThrowsAsync<SettingsValidationException>(() => handler.HandleAsync(stale, ct));
        Assert.Equal("CREATION_DEFAULTS_STALE", refused.Code);
        Assert.Equal(0, fixture.Draws);
        await fixture.AssertEmptyAsync();
    }

    [Fact]
    public void AdditionsAreIndependentOfNewSittingsAndOldPolicyChoices()
    {
        var selection = FeatureSelection.Defaults.With(FeatureCreateSessions, false)
            .With(FeatureCustomScoring, false).With(FeatureCustomPublication, false)
            .With(FeatureNewAutoInvitations, false).With(FeatureNewAutoResults, false);
        FeaturePolicy.RequireAddition(selection, true);
        var restricted = selection.With(FeatureSubmitForApproval, false);
        FeaturePolicy.RequireAddition(restricted, false);
        Assert.Throws<SettingsValidationException>(() => FeaturePolicy.RequireAddition(restricted, true));
        Assert.Throws<SettingsValidationException>(() =>
            FeaturePolicy.RequireAddition(selection.With(FeatureAddSessionEntries, false), false));
    }
}
