using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Approval;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Deletion;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Email;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.Settings;
using HotChocolate;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureActionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FeatureAccess Without(SettingId id) => FeatureCreationTests.Access(SettingsBaseline.Default.Values with
    {
        Features = FeatureSelection.Defaults.With(id, false)
    });

    // Deliberately omit the persistence and service collaborators. A refused command must
    // terminate before it touches the first target, even on an earlier client.
    [Theory]
    [InlineData(FeatureRequestInvitations)]
    [InlineData(FeatureDispatchInvitations)]
    [InlineData(FeatureRequestResults)]
    [InlineData(FeatureRequestReports)]
    [InlineData(FeatureDispatchReports)]
    [InlineData(FeatureDeleteTests)]
    public async Task DisabledActionsCannotStartProcessing(SettingId id)
    {
        var access = Without(id);
        var ids = new List<Guid> { Guid.NewGuid() };
        Task Invoke() => id switch
        {
            FeatureRequestInvitations or FeatureDispatchInvitations => RefTestEmailMutations.SendInvitationsAsync(
                new(ids), null!, null!, null!, null!, Ct, features: access),
            FeatureRequestResults => RefTestEmailMutations.SendResultsAsync(new(ids), null!, null!, null!, null!, Ct,
                features: access),
            FeatureDeleteTests => RefTestDeletionMutations.DeleteRefTestsAsync(
                new(ids), null!, null!, null!, null!, null!, null!, Ct, features: access),
            _ => RefTestEmailMutations.SendReportAsync(new(ids), null!, null!, null!, null!, null!, Ct, features: access)
        };
        var error = Assert.Single((await Assert.ThrowsAsync<GraphQLException>(Invoke)).Errors);
        Assert.Equal(FeatureAccess.Disabled, error.Code);
        Assert.DoesNotContain("Features:", error.Message);
    }

    [Fact]
    public async Task BulkDenialIsAtomicAcrossAllDecisionAndEmailPaths()
    {
        var ids = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        var access = Without(FeatureBulkActions);
        Func<Task>[] commands =
        [
            () => RefTestApprovalMutations.ApproveRefTestsAsync(new(ids), null!, null!, null!, null!, null!, Ct, features: access),
            () => RefTestApprovalMutations.RejectRefTestsAsync(new(ids, "reason"), null!, null!, null!, null!, null!, Ct, features: access),
            () => RefTestDeletionMutations.DeleteRefTestsAsync(new(ids), null!, null!, null!, null!, null!, null!, Ct, access),
            () => RefTestEmailMutations.SendInvitationsAsync(new(ids), null!, null!, null!, null!, Ct, features: access),
            () => RefTestEmailMutations.SendResultsAsync(new(ids), null!, null!, null!, null!, Ct, features: access)
        ];
        foreach (var command in commands)
            Assert.Equal(FeatureAccess.Disabled, Assert.Single((await Assert.ThrowsAsync<GraphQLException>(command)).Errors).Code);
        await MutationErrorHandling.RequireFeaturesAsync(access, 1, Ct, FeatureRequestResults);
    }

    [Fact]
    public async Task ResultAdmissionIsIndependentOfHandoffAndMissingStateCannotAuthorizeIt()
    {
        var decision = await MutationErrorHandling.RequireFeaturesAsync(Without(FeatureDispatchResults), 1, Ct,
            FeatureRequestResults);
        Assert.False(decision.Values.Features[FeatureDispatchResults]);
        var failure = await Assert.ThrowsAsync<GraphQLException>(() =>
            MutationErrorHandling.RequireFeaturesAsync(null, 1, Ct, FeatureRequestResults));
        Assert.Equal(FeatureAccess.Unavailable, Assert.Single(failure.Errors).Code);
    }
}
