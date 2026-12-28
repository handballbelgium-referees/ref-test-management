using System.Reflection;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Controllers;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class AssistantSummaryTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task RequiresBothPermissions(bool assistant, bool list, bool expected)
    {
        Assert.Contains(Permissions.Assistant.Use, Permissions.All);
        var policies = typeof(AssistantSummaryController).GetCustomAttributes<AuthorizeAttribute>().ToList();
        Assert.Contains(policies, attribute => attribute.Policy is null);
        var requirements = policies.Where(p => p.Policy is not null)
            .Select(p => new TaskPermissionRequirement(p.Policy!)).ToArray();
        var identity = new ClaimsIdentity("test");
        if (assistant) identity.AddClaim(new Claim("permissions", Permissions.Assistant.Use));
        if (list) identity.AddClaim(new Claim("permissions", Permissions.RefTests.ViewList));
        var context = new AuthorizationHandlerContext(requirements, new ClaimsPrincipal(identity), null);
        await new TaskPermissionHandler().HandleAsync(context);
        Assert.Equal(expected, context.HasSucceeded);
    }

    [Fact]
    public async Task DisabledByDefault()
    {
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var controller = new AssistantSummaryController(new ConfigurationBuilder().Build());
        Assert.IsType<NoContentResult>(await controller.Get(context, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(5, "5–9")]
    [InlineData(10, "10–24")]
    [InlineData(25, "25–49")]
    [InlineData(50, "50+")]
    public async Task CountsDistinctMailboxesWithoutIdentifiersOrTotals(int size, string? band)
    {
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var token = TestContext.Current.CancellationToken;
        var title = RefTestTitle.Create("Test");
        context.RefTestTitles.Add(title);
        RefTest Pending(int id) => RefTest.Create(title.Id, "Sample", "User", $"sample{id}@example.org",
            2, 30, ["q1", "q2"], sendInvitationAutomatically: false, sendResultsAutomatically: false);
        for (var i = 0; i < size; i++) context.RefTests.Add(Pending(i));
        context.RefTests.Add(Pending(0));
        var erased = Pending(size);
        erased.Anonymize();
        context.RefTests.Add(erased);
        await context.SaveChangesAsync(token);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Assistant:Enabled"] = "true" }).Build();
        var result = Assert.IsType<OkObjectResult>(await new AssistantSummaryController(config).Get(context, token));
        Assert.Equal(new AssistantSummary(band, null, null, null), Assert.IsType<AssistantSummary>(result.Value));
    }
}
