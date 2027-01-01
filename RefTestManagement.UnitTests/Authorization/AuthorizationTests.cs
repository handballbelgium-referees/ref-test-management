using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authorization;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class AuthorizationTests
{
    [Fact]
    public void PrivacyReviewIsRegisteredOnlyAsAnExplicitIndependentGrant()
    {
        const string permission = Permissions.Privacy.ReviewMailbox;
        Assert.Equal("privacy:review-mailbox", permission);
        Assert.Single(Permissions.All, name => name == permission);
        Assert.DoesNotContain("privacy:*", Permissions.All);
        Assert.False(PermissionMatcher.IsSatisfied([Permissions.Superadmin, "privacy:*"], permission.ToUpperInvariant()));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Superadmin, permission], permission));
        Assert.False(PermissionMatcher.IsSatisfied([permission], Permissions.RefTests.ViewDetail));
    }

    [Theory]
    [InlineData(Permissions.ParticipantGroups.View, Permissions.ParticipantGroups.Edit, "participant-groups:view")]
    [InlineData(Permissions.ParticipantGroups.Edit, Permissions.ParticipantGroups.View, "participant-groups:edit")]
    public void ParticipantGroupGrantsAreIndependentOfResultsAndEachOther(string required, string other, string expected)
    {
        Assert.Equal(expected, required);
        Assert.Equal("participant-groups:*", Permissions.ParticipantGroups.All);
        Assert.Single(Permissions.All, name => name == required);
        Assert.DoesNotContain(Permissions.ParticipantGroups.All, Permissions.All);
        Assert.False(PermissionMatcher.IsSatisfied(
            [other, Permissions.Settings.All, Permissions.Templates.All, Permissions.RefTests.All,
                Permissions.Questions.All, Permissions.AuditLogs.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([required], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.ParticipantGroups.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Superadmin], required));
        foreach (var unrelated in new[] { Permissions.RefTests.Create, Permissions.RefTests.ViewDetail,
                     Permissions.RefTests.ViewList, Permissions.Templates.View, Permissions.Settings.View })
            Assert.False(PermissionMatcher.IsSatisfied([Permissions.ParticipantGroups.All], unrelated));
    }

    [Theory]
    [InlineData(Permissions.Templates.View, Permissions.Templates.Edit, "templates:view")]
    [InlineData(Permissions.Templates.Edit, Permissions.Templates.View, "templates:edit")]
    public void TemplatePermissionsAreConcreteAndIndependentOfExamAndSettingsGrants(
        string required, string other, string expected)
    {
        Assert.Equal(expected, required);
        Assert.Single(Permissions.All, name => name == required);
        Assert.DoesNotContain(Permissions.Templates.All, Permissions.All);
        Assert.False(PermissionMatcher.IsSatisfied(
            [other, Permissions.Settings.All, Permissions.RefTests.All, Permissions.Questions.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([required], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Templates.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Superadmin], required));
        Assert.False(PermissionMatcher.IsSatisfied([Permissions.Templates.All], Permissions.RefTests.Create));
    }

    [Theory]
    [InlineData(Permissions.Settings.View, Permissions.Settings.Edit, "settings:view")]
    [InlineData(Permissions.Settings.Edit, Permissions.Settings.View, "settings:edit")]
    public void SettingsGrantsAreIndependentOfOneAnotherAndOfExamManagement(
        string required, string other, string expected)
    {
        Assert.Equal(expected, required);
        Assert.Single(Permissions.All, name => name == required);
        Assert.DoesNotContain(Permissions.Settings.All, Permissions.All);
        Assert.False(PermissionMatcher.IsSatisfied(
            [other, Permissions.RefTests.All, Permissions.AuditLogs.All, Permissions.Questions.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([required], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Settings.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Superadmin], required));
        Assert.False(PermissionMatcher.IsSatisfied([Permissions.Settings.All], Permissions.RefTests.Create));
    }

    [Fact]
    public void Publication_configuration_is_a_separate_creator_grant()
    {
        const string required = Permissions.RefTests.ConfigurePublication;
        Assert.Single(Permissions.All, name => name == required);
        Assert.False(PermissionMatcher.IsSatisfied(
            [Permissions.RefTests.ConfigureScoring, Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession,
             Permissions.RefTests.Approve, Permissions.RefTests.UpdateConfiguration], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.RefTests.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Superadmin], required));
    }

    [Theory]
    [InlineData(Permissions.RefTests.Reschedule, Permissions.RefTests.RescheduleExamSession)]
    [InlineData(Permissions.RefTests.RescheduleExamSession, Permissions.RefTests.Reschedule)]
    public void Rescheduling_permissions_are_registered_independent_grants(string required, string other)
    {
        Assert.Single(Permissions.All, name => name == required);
        Assert.False(PermissionMatcher.IsSatisfied(
            [other, Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession, Permissions.RefTests.Approve,
             Permissions.RefTests.UpdateConfiguration, Permissions.RefTests.ViewDetail, Permissions.RefTests.ViewList,
             Permissions.RefTests.ViewExamSession], required));
        Assert.True(PermissionMatcher.IsSatisfied([required], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.RefTests.All], required));
        Assert.True(PermissionMatcher.IsSatisfied([Permissions.Superadmin], required));
    }

    [Fact]
    public async Task AnonymousUsersCannotSatisfyRefTestDetailPolicy()
    {
        var requirement = new TaskPermissionRequirement(Permissions.RefTests.ViewDetail);
        var context = new AuthorizationHandlerContext(
            [requirement],
            new ClaimsPrincipal(new ClaimsIdentity()),
            null);

        await new TaskPermissionHandler().HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task RefTestDetailPermissionSatisfiesItsPolicy()
    {
        var requirement = new TaskPermissionRequirement(Permissions.RefTests.ViewDetail);
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("permissions", Permissions.RefTests.ViewDetail)]));
        var context = new AuthorizationHandlerContext([requirement], user, null);

        await new TaskPermissionHandler().HandleAsync(context);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task QuestionDetailPermissionDoesNotGrantRefTestDetail()
    {
        var requirement = new TaskPermissionRequirement(Permissions.RefTests.ViewDetail);
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("permissions", Permissions.RefTests.ViewDetailQuestions)]));
        var context = new AuthorizationHandlerContext([requirement], user, null);

        await new TaskPermissionHandler().HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task AnonymousUsersCannotSatisfyQuestionNumberAnyOfPolicy()
    {
        var requirement = new AnyTaskPermissionRequirement(
            Permissions.RefTests.ViewDetailQuestions,
            Permissions.Questions.Search,
            Permissions.Questions.View);
        var context = new AuthorizationHandlerContext(
            [requirement],
            new ClaimsPrincipal(new ClaimsIdentity()),
            null);

        await new AnyTaskPermissionHandler().HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

}
