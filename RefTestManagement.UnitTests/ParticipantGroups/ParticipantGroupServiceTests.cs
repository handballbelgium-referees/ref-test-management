using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly GroupRevision Group = new(Guid.NewGuid(), 1);
    private static readonly ParticipantGroupPageRequest Page = new(0, 50);
    private static readonly ParticipantGroupAccess Manager = new(true, true, false, false, true);
    private static readonly ParticipantGroupAccess Creator = new(true, false, true, true, true);

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task SwitchesAreIndependentAndDenialsNeverReachTheStore(bool manage, bool import)
    {
        var fixture = new Fixture();
        fixture.Set(FeatureManageParticipantGroups, manage);
        fixture.Set(FeatureImportParticipantGroups, import);
        var service = fixture.Service;
        Task Manage() => service.CreateAsync("Officials", _ => Task.FromResult(Manager), Ct);
        Task Pick() => service.ListAsync(ParticipantGroupPurpose.Standalone, null, Page, _ => Task.FromResult(Creator), Ct);
        if (manage) await Manage();
        else Assert.Equal(FeatureAccess.Disabled, (await Assert.ThrowsAsync<SettingsValidationException>(Manage)).Code);
        if (import) await Pick();
        else Assert.Equal(FeatureAccess.Disabled, (await Assert.ThrowsAsync<SettingsValidationException>(Pick)).Code);
        Assert.Equal(manage ? 1 : 0, fixture.Writes);
        Assert.Equal(import ? 1 : 0, fixture.Reads);
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("toggle")]
    [InlineData("outage")]
    [InlineData("expiry")]
    public async Task RecheckAfterMemberReadPreventsDisclosure(string loss)
    {
        var fixture = new Fixture();
        var grant = Creator;
        fixture.AfterRead = () =>
        {
            if (loss == "grant") grant = Creator with { View = false };
            if (loss == "toggle") fixture.Set(FeatureImportParticipantGroups, false);
            if (loss == "outage") fixture.Unavailable = true;
            if (loss == "expiry") fixture.Expired = true;
        };

        Task Read() => fixture.Service.MembersAsync(ParticipantGroupPurpose.Session, Group, Page,
            _ => Task.FromResult(grant), Ct);
        if (loss is "grant" or "expiry")
            Assert.Equal(loss == "grant" ? "GROUP_FORBIDDEN" : "GROUP_STALE",
                (await Assert.ThrowsAsync<ParticipantGroupException>(Read)).Code);
        else
            Assert.Equal(loss == "toggle" ? FeatureAccess.Disabled : FeatureAccess.Unavailable,
                (await Assert.ThrowsAsync<SettingsValidationException>(Read)).Code);
        Assert.Equal(1, fixture.Reads);
    }

    [Fact]
    public async Task RecheckAfterSummaryReadProtectsNamesCountsAndRevisions()
    {
        var fixture = new Fixture();
        fixture.AfterRead = () => fixture.Set(FeatureManageParticipantGroups, false);
        await Assert.ThrowsAsync<SettingsValidationException>(() =>
            fixture.Service.ListAsync(ParticipantGroupPurpose.Maintenance, null, Page, _ => Task.FromResult(Manager), Ct));
        Assert.Equal(1, fixture.Reads);
    }

    [Fact]
    public async Task InvalidPurposesBoundsAndMissingDestinationNeverReadMembers()
    {
        var fixture = new Fixture();
        var service = fixture.Service;
        Task Read(ParticipantGroupPurpose purpose, ParticipantGroupAccess grant, int offset = 0, int limit = 1) =>
            service.MembersAsync(purpose, Group, new(offset, limit), _ => Task.FromResult(grant), Ct);

        await Assert.ThrowsAsync<ParticipantGroupException>(() => Read((ParticipantGroupPurpose)42, Creator));
        await Assert.ThrowsAsync<ParticipantGroupException>(() => Read(ParticipantGroupPurpose.Maintenance, Creator));
        await Assert.ThrowsAsync<ParticipantGroupException>(() => Read(ParticipantGroupPurpose.Session, Manager));
        await Assert.ThrowsAsync<ParticipantGroupException>(() => Read(ParticipantGroupPurpose.Session, Creator, -1));
        await Assert.ThrowsAsync<ParticipantGroupException>(() => Read(ParticipantGroupPurpose.Session, Creator, int.MaxValue));
        await Assert.ThrowsAsync<ParticipantGroupException>(() => Read(ParticipantGroupPurpose.Session, Creator, 0, 51));
        fixture.Set(FeatureCreateSessions, false);
        await Assert.ThrowsAsync<SettingsValidationException>(() => Read(ParticipantGroupPurpose.Session, Creator));
        fixture.Set(FeatureSubmitForApproval, false);
        await Assert.ThrowsAsync<SettingsValidationException>(() => Read(ParticipantGroupPurpose.Standalone, Creator));
        Assert.Equal(0, fixture.Reads);
        await Read(ParticipantGroupPurpose.Standalone, Creator with { NeedsApproval = false });
        Assert.Equal(1, fixture.Reads);
    }

    private sealed class Fixture : IParticipantGroupStore, ISettingsStore
    {
        private SettingsValues _values = SettingsBaseline.Default.Values;
        internal bool Unavailable { get; set; }
        internal bool Expired { get; set; }
        internal Action? AfterRead { get; set; }
        internal int Reads { get; private set; }
        internal int Writes { get; private set; }
        internal ParticipantGroupService Service => new(this, FeatureCreationTests.Access(this), TimeProvider.System);

        internal Fixture()
        {
            Set(FeatureManageParticipantGroups, true);
            Set(FeatureImportParticipantGroups, true);
        }

        internal void Set(SettingId key, bool value) =>
            _values = _values with { Features = _values.Features.With(key, value) };

        public Task<GroupPage> ListAsync(string? search, int offset, int limit, CancellationToken ct)
        {
            Reads++;
            AfterRead?.Invoke();
            return Task.FromResult(new GroupPage([new(Group.Id, "Officials", 1, 1)], false));
        }

        public Task<GroupMemberPage> MembersAsync(GroupRevision group, int offset, int limit, CancellationToken ct)
        {
            Reads++;
            AfterRead?.Invoke();
            var expires = DateTime.UtcNow.AddDays(Expired ? -1 : 1);
            return Task.FromResult(new GroupMemberPage(
                [new(Guid.NewGuid(), 1, "Test", "Fixture", "fixture@example.invalid", expires.AddMonths(-12), expires)], false));
        }

        public Task<ParticipantGroup> CreateAsync(string name, CancellationToken ct)
        {
            Writes++;
            return Task.FromResult(ParticipantGroup.Create(name, DateTime.UtcNow));
        }

        public Task<ParticipantGroup> ChangeAsync(ParticipantGroupCommand command, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) =>
            Unavailable ? throw new InvalidOperationException() : Task.FromResult(SettingsResolver.Resolve(
                SettingsBaseline.Default with { Values = _values }, 0, ImmutableDictionary<SettingId, SettingValue>.Empty));

        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
