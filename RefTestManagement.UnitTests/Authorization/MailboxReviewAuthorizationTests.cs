using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Privacy;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authorization;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewAuthorizationTests
{
    [Theory]
    [InlineData(Permissions.Privacy.ReviewMailbox, true, true)]
    [InlineData(Permissions.Privacy.ReviewMailbox, false, false)]
    [InlineData("PRIVACY:REVIEW-MAILBOX", true, false)]
    [InlineData("privacy:*", true, false)]
    [InlineData(Permissions.Superadmin, true, false)]
    [InlineData(Permissions.Settings.All, true, false)]
    [InlineData(Permissions.RefTests.All, true, false)]
    public async Task CachedAndAnyOfPoliciesRequireTheAuthenticatedPrivacyGrant(
        string grant, bool authenticated, bool allowed)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("permissions", grant)], authenticated ? "test" : null));
        var single = new TaskPermissionRequirement(Permissions.Privacy.ReviewMailbox);
        var any = new AnyTaskPermissionRequirement(Permissions.Privacy.ReviewMailbox);
        var context = new AuthorizationHandlerContext([single, any], user, null);
        await new TaskPermissionHandler().HandleAsync(context);
        await new AnyTaskPermissionHandler().HandleAsync(context);
        Assert.Equal(allowed, context.HasSucceeded);
        if (!allowed) Assert.Equal(2, context.PendingRequirements.Count());
    }

    [Fact]
    public async Task AnOrdinaryAnyOfAlternativeRetainsItsWildcardBehaviour()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("permissions", Permissions.Settings.All)], "test"));
        var any = new AnyTaskPermissionRequirement(Permissions.Privacy.ReviewMailbox, Permissions.Settings.View);
        var context = new AuthorizationHandlerContext([any], user, null);
        await new AnyTaskPermissionHandler().HandleAsync(context);
        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public void ModelDiagnosticsExcludeTheSubmittedAddressAndConfirmation()
    {
        const string address = "fixture@example.invalid";
        const string confirmation = "synthetic-preview";
        var input = new PreviewMailboxReviewInput(address, MailboxReviewAction.RecordDispute);
        var decision = new ApplyMailboxReviewInput(address, input.Action, confirmation, true, false);
        Assert.Equal(nameof(PreviewMailboxReviewInput), input.ToString());
        Assert.Equal(nameof(ApplyMailboxReviewInput), decision.ToString());
    }
}
