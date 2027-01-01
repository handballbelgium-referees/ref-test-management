using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Controllers;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class AccountControllerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapabilitiesRequiresStaffAuthenticationEvenWithAnExamToken(bool participant)
    {
        var method = typeof(AccountController).GetMethod(nameof(AccountController.GetCapabilities))!;
        Assert.Single(method.GetCustomAttributes(typeof(AuthorizeAttribute), false));
        var cache = Assert.IsType<ResponseCacheAttribute>(Assert.Single(
            method.GetCustomAttributes(typeof(ResponseCacheAttribute), false)));
        Assert.True(cache.NoStore);
        Assert.Equal(ResponseCacheLocation.None, cache.Location);

        var controller = Staff(new Snapshot(Permissions.Superadmin));
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        if (participant)
            controller.Request.QueryString = QueryString.Create("token", Guid.NewGuid().ToString("N"));
        Assert.IsType<UnauthorizedResult>(await controller.GetCapabilities(Access(), CancellationToken.None));
    }

    [Fact]
    public async Task CapabilitiesFailsClosedOnPermissionOrSettingsOutage()
    {
        foreach (var controller in new[] { Staff(new NullPermissionSnapshotService()), Staff(new Snapshot(Permissions.Superadmin)) })
        {
            var result = await controller.GetCapabilities(Access(healthy: false), CancellationToken.None);
            Assert.Equal(503, Assert.IsType<StatusCodeResult>(result).StatusCode);
            Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(Permissions.Settings.View)]
    [InlineData(Permissions.Settings.Edit)]
    [InlineData(Permissions.Settings.All)]
    public async Task CapabilitiesDoesNotExposeTheCatalogOrReuseCookieGrants(string grant)
    {
        var controller = Staff(grant.Length == 0 ? new Snapshot() : new Snapshot(grant));
        var response = await controller.GetCapabilities(Access(), CancellationToken.None);
        var contract = Assert.IsType<StaffCapabilities>(Assert.IsType<OkObjectResult>(response).Value);
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
        var json = JsonSerializer.SerializeToElement(contract, JsonSerializerOptions.Web);
        Assert.Equal(["version", "actions", "reportFormats"], json.EnumerateObject().Select(p => p.Name));
        Assert.Equal(2, json.GetProperty("version").GetInt32());
        Assert.Empty(contract.Actions);
        Assert.Empty(contract.ReportFormats);
    }

    [Fact]
    public async Task GroupActionsRequireIndependentLiveGrantsAndAnEligibleDestinationForImport()
    {
        const string view = Permissions.ParticipantGroups.View;
        const string edit = Permissions.ParticipantGroups.Edit;
        const string create = Permissions.RefTests.Create;
        const string session = Permissions.RefTests.CreateExamSession;
        var both = FeatureSelection.Defaults.With(SettingId.FeatureManageParticipantGroups, true)
            .With(SettingId.FeatureImportParticipantGroups, true);
        static async Task<string[]> Offered(FeatureSelection selection, params string[] permissions) =>
            (await StaffCapabilities.ForAsync(permissions.ToHashSet(), selection, 4))
                .Actions.Where(action => action.EndsWith("ParticipantGroups", StringComparison.Ordinal)).ToArray();

        Assert.Empty(await Offered(FeatureSelection.Defaults, Permissions.Superadmin));
        Assert.Empty(await Offered(both, view));
        Assert.Empty(await Offered(both, edit, create));
        Assert.Empty(await Offered(both, Permissions.RefTests.All, Permissions.Templates.All,
            Permissions.AuditLogs.All, Permissions.Settings.All));
        Assert.Equal(["ManageParticipantGroups"], await Offered(both, view, edit));
        Assert.Equal(["ManageParticipantGroups"], await Offered(both, Permissions.ParticipantGroups.All));
        Assert.Equal(["ImportParticipantGroups"], await Offered(both, view, create));
        Assert.Equal(["ManageParticipantGroups", "ImportParticipantGroups"],
            await Offered(both, Permissions.Superadmin));
        Assert.Equal(["ManageParticipantGroups"], await Offered(
            both.With(SettingId.FeatureImportParticipantGroups, false), Permissions.Superadmin));
        Assert.Equal(["ImportParticipantGroups"], await Offered(
            both.With(SettingId.FeatureManageParticipantGroups, false), Permissions.Superadmin));

        var sessions = both.With(SettingId.FeatureCreateStandalone, false);
        Assert.Empty(await Offered(sessions, view, session));
        Assert.Empty(await Offered(sessions, view, create));
        Assert.Equal(["ImportParticipantGroups"], await Offered(sessions, view, create, session));
        var noApproval = sessions.With(SettingId.FeatureSubmitForApproval, false);
        Assert.Empty(await Offered(noApproval, view, create, session));
        Assert.Equal(["ImportParticipantGroups"],
            await Offered(noApproval, view, create, session, Permissions.RefTests.Approve));
        Assert.Equal(["ManageParticipantGroups"], await Offered(
            sessions.With(SettingId.FeatureCreateSessions, false), Permissions.Superadmin));
    }

    [Fact]
    public async Task VersionFourDoesNotReinstateRevokedGrantsFromTheCookie()
    {
        var controller = Staff(new Snapshot(Permissions.RefTests.Create));
        controller.Request.QueryString = new QueryString("?version=4");
        var response = await controller.GetCapabilities(Access(libraries: true), CancellationToken.None);
        var contract = Assert.IsType<StaffCapabilities>(Assert.IsType<OkObjectResult>(response).Value);
        Assert.Contains("CreateStandalone", contract.Actions);
        Assert.DoesNotContain("Templates", contract.Actions);
        Assert.DoesNotContain("ManageParticipantGroups", contract.Actions);
        Assert.DoesNotContain("ImportParticipantGroups", contract.Actions);
    }

    [Theory]
    [InlineData("?version=")]
    [InlineData("?version=5")]
    [InlineData("?version=04")]
    [InlineData("?version=4&version=4")]
    [InlineData("?version=other")]
    [InlineData("?version=2&version=3")]
    public async Task CapabilitiesRejectsUnsupportedOrAmbiguousVersions(string query)
    {
        var controller = Staff(new Snapshot(Permissions.Superadmin));
        controller.Request.QueryString = new QueryString(query);
        Assert.IsType<BadRequestResult>(await controller.GetCapabilities(Access(), CancellationToken.None));
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("", 2)]
    [InlineData("?version=2", 2)]
    [InlineData("?version=3", 3)]
    [InlineData("?version=4", 4)]
    public async Task CapabilitiesOfferOnlyActionsRecognizedByTheNegotiatedVersion(string query, int version)
    {
        var controller = Staff(new Snapshot(Permissions.Superadmin));
        controller.Request.QueryString = new QueryString(query);
        var response = await controller.GetCapabilities(Access(libraries: true), CancellationToken.None);
        var contract = Assert.IsType<StaffCapabilities>(Assert.IsType<OkObjectResult>(response).Value);
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal(version, contract.Version);
        Assert.Equal(version >= 3, contract.Actions.Contains("Templates"));
        Assert.Equal(version == 4, contract.Actions.Contains("ManageParticipantGroups"));
        Assert.Equal(version == 4, contract.Actions.Contains("ImportParticipantGroups"));
        Assert.Distinct(contract.Actions);
        var legacy = await Project(FeatureSelection.Defaults, Permissions.Superadmin);
        Assert.Equal(legacy.Actions, contract.Actions.Where(action =>
            action is not ("Templates" or "ManageParticipantGroups" or "ImportParticipantGroups")));
        Assert.Contains("CreateStandalone", contract.Actions);
        Assert.Equal(legacy.ReportFormats, contract.ReportFormats);
    }

    [Fact]
    public async Task TemplatesNeedALiveViewGrantAndAnEligibleCreatorEvenOnTheNewContract()
    {
        const string view = Permissions.Templates.View;
        const string create = Permissions.RefTests.Create;
        var on = FeatureSelection.Defaults.With(SettingId.FeatureTemplates, true);
        var sessionsOnly = on.With(SettingId.FeatureCreateStandalone, false);
        static async Task<bool> Offered(FeatureSelection selection, params string[] permissions) =>
            (await StaffCapabilities.ForAsync(permissions.ToHashSet(), selection, 3)).Actions.Contains("Templates");

        Assert.False(await Offered(FeatureSelection.Defaults, Permissions.Superadmin));
        Assert.False(await Offered(on, view));
        Assert.False(await Offered(on, create, Permissions.Templates.Edit));
        Assert.False(await Offered(on, Permissions.RefTests.All, Permissions.Settings.All));
        Assert.False(await Offered(on.With(SettingId.FeatureSubmitForApproval, false), create, view));
        Assert.False(await Offered(sessionsOnly, create, view));
        Assert.True(await Offered(sessionsOnly, create, Permissions.RefTests.CreateExamSession, view));
        Assert.True(await Offered(on, create, view));
        Assert.True(await Offered(on, create, Permissions.Templates.All));
        Assert.True(await Offered(on.With(SettingId.FeatureSubmitForApproval, false), Permissions.Superadmin));
    }

    [Fact]
    public async Task CapabilitiesReflectsTaskGrantsPrerequisitesAndDisabledActionsAcrossCallers()
    {
        var features = FeatureSelection.Defaults.With(SettingId.FeatureReportPdf, false)
            .With(SettingId.FeatureDispatchInvitations, false);
        var creator = await Project(features, Permissions.RefTests.Create);
        Assert.Contains("CreateStandalone", creator.Actions);
        Assert.DoesNotContain("CustomScoring", creator.Actions);
        Assert.DoesNotContain("CreateSessions", creator.Actions);
        Assert.DoesNotContain("AuditBrowser", creator.Actions);
        Assert.Empty(creator.ReportFormats);

        var manager = await Project(features, Permissions.RefTests.All);
        Assert.Contains("CreateSessions", manager.Actions);
        Assert.Contains("AddSessionEntries", manager.Actions);
        Assert.Contains("CustomScoring", manager.Actions);
        Assert.Contains("RequestInvitations", manager.Actions);
        Assert.DoesNotContain("DispatchInvitations", manager.Actions);
        Assert.DoesNotContain("PasteQuestions", manager.Actions);
        Assert.DoesNotContain("AuditBrowser", manager.Actions);
        Assert.Equal(["XLSX"], manager.ReportFormats);

        var admin = await Project(features.With(SettingId.FeatureDispatchReports, false), Permissions.Superadmin);
        Assert.Contains("AuditBrowser", admin.Actions);
        Assert.Contains("PasteQuestions", admin.Actions);
        Assert.DoesNotContain("DispatchInvitations", admin.Actions);
        Assert.DoesNotContain("RequestReports", admin.Actions);
        Assert.DoesNotContain("DispatchDecisionNotices", admin.Actions);
        Assert.Empty(admin.ReportFormats);
        Assert.Distinct(admin.Actions);
    }

    [Fact]
    public async Task CapabilitiesRetainsWindowReplacementForAnEligibleSingleReset()
    {
        var available = FeatureSelection.Defaults.With(SettingId.FeatureSoftReset, false);
        var staff = await Project(available, Permissions.RefTests.Reset, Permissions.RefTests.Reschedule);
        Assert.Contains("MoveAttemptWindow", staff.Actions);
        Assert.DoesNotContain("RotateLink", staff.Actions);
        var disabled = await Project(available.With(SettingId.FeatureHardReset, false),
            Permissions.RefTests.Reset, Permissions.RefTests.Reschedule);
        Assert.DoesNotContain("MoveAttemptWindow", disabled.Actions);
    }

    [Fact]
    public async Task CapabilitiesAppliesApprovalAndSessionPrerequisitesWithoutBlockingExistingWork()
    {
        var features = FeatureSelection.Defaults.With(SettingId.FeatureSubmitForApproval, false);
        var creator = await Project(features, Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession);
        Assert.Empty(creator.Actions);

        var approver = await Project(features, Permissions.RefTests.Create, Permissions.RefTests.Approve,
            Permissions.RefTests.AddExamSessionEntries, Permissions.RefTests.ViewExamSession);
        Assert.Contains("CreateStandalone", approver.Actions);
        Assert.DoesNotContain("AddSessionEntries", approver.Actions);
        var existing = await Project(features.With(SettingId.FeatureCreateSessions, false), Permissions.RefTests.All);
        Assert.DoesNotContain("CreateSessions", existing.Actions);
        Assert.Contains("AddSessionEntries", existing.Actions);
    }

    private static Task<StaffCapabilities> Project(FeatureSelection features, params string[] permissions) =>
        StaffCapabilities.ForAsync(permissions.ToHashSet(), features);

    private static AccountController Staff(IPermissionSnapshotService service) =>
        new(service, CreateEnvironment("Production"), new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("permissions", Permissions.Superadmin)], "staff"))
                }
            }
        };

    private static FeatureAccess Access(bool healthy = true, bool libraries = false) => new(new Store(libraries), (_, _) =>
        Task.FromResult(new SettingsHostStatus(healthy, !healthy, 1, 1, 1, 1, null, null, false)));

    private sealed class Store(bool libraries) : ISettingsStore
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) =>
            Task.FromResult(SettingsResolver.Resolve(SettingsBaseline.Default, 0,
                System.Collections.Immutable.ImmutableDictionary<SettingId, SettingValue>.Empty
                    .Add(SettingId.FeatureTemplates, new(Flag: libraries))
                    .Add(SettingId.FeatureManageParticipantGroups, new(Flag: libraries))
                    .Add(SettingId.FeatureImportParticipantGroups, new(Flag: libraries))));

        public Task<SettingsSnapshot> CommitAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes,
            CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Snapshot(params string[] grants) : IPermissionSnapshotService
    {
        public Task<IReadOnlySet<string>?> GetCurrentPermissionsAsync(ClaimsPrincipal principal,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>?>(grants.ToHashSet());

        public Task<IReadOnlySet<string>?> RefreshForSubjectAsync(ClaimsPrincipal principal,
            CancellationToken cancellationToken = default) =>
            GetCurrentPermissionsAsync(principal, cancellationToken);
    }

    [Fact]
    public async Task GetPermissionsReturnsServiceUnavailableWhenSnapshotIsUnavailable()
    {
        var controller = new AccountController(
            new NullPermissionSnapshotService(),
            CreateEnvironment("Production"),
            new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var result = Assert.IsType<StatusCodeResult>(
            await controller.GetPermissions(CancellationToken.None));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
    }

    [Theory]
    [InlineData(
        "Development",
        "http://localhost:4200/ref-tests?status=completed#/results",
        "http://localhost:4200/ref-tests?status=completed#/results")]
    [InlineData("Development", "https://attacker.example/path", "/")]
    [InlineData("Development", "http://localhost.attacker.example:4200/path", "/")]
    [InlineData("Development", "http://localhost:4201/path", "/")]
    [InlineData("Production", "http://localhost:4200/ref-tests", "/")]
    [InlineData("Production", "/ref-tests?status=completed", "/ref-tests?status=completed")]
    public async Task LoginOnlyAllowsLocalDevelopmentUiReturnUrls(
        string environmentName,
        string returnUrl,
        string expectedRedirectUri)
    {
        var authenticationService = new CapturingAuthenticationService();
        using var serviceProvider = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(authenticationService)
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = serviceProvider };
        var controller = new AccountController(
            new NullPermissionSnapshotService(),
            CreateEnvironment(environmentName),
            new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };
        controller.Url = new UrlHelper(new ActionContext(
            httpContext,
            new RouteData(),
            new ControllerActionDescriptor()));

        await controller.Login(returnUrl);

        Assert.Equal("Auth0", authenticationService.ChallengedScheme);
        Assert.Equal(expectedRedirectUri, authenticationService.ChallengedProperties?.RedirectUri);
    }

    private static IHostEnvironment CreateEnvironment(string environmentName)
    {
        var environment = Host.CreateApplicationBuilder().Environment;
        environment.EnvironmentName = environmentName;
        return environment;
    }

    private sealed class CapturingAuthenticationService : IAuthenticationService
    {
        public AuthenticationProperties? ChallengedProperties { get; private set; }
        public string? ChallengedScheme { get; private set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            throw new NotSupportedException();

        public Task ChallengeAsync(
            HttpContext context,
            string? scheme,
            AuthenticationProperties? properties)
        {
            ChallengedScheme = scheme;
            ChallengedProperties = properties;
            return Task.CompletedTask;
        }

        public Task ForbidAsync(
            HttpContext context,
            string? scheme,
            AuthenticationProperties? properties) =>
            throw new NotSupportedException();

        public Task SignInAsync(
            HttpContext context,
            string? scheme,
            ClaimsPrincipal principal,
            AuthenticationProperties? properties) =>
            throw new NotSupportedException();

        public Task SignOutAsync(
            HttpContext context,
            string? scheme,
            AuthenticationProperties? properties) =>
            throw new NotSupportedException();
    }

    private sealed class NullPermissionSnapshotService : IPermissionSnapshotService
    {
        public Task<IReadOnlySet<string>?> GetCurrentPermissionsAsync(
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>?>(null);

        public Task<IReadOnlySet<string>?> RefreshForSubjectAsync(
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default) =>
            GetCurrentPermissionsAsync(principal, cancellationToken);
    }
}
