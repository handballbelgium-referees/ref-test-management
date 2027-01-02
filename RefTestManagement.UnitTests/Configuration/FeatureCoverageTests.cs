using System.Reflection;
using System.Text.RegularExpressions;
using Handball.Belgium.RefTestManagement.Api.Controllers;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Independent inventory. A new endpoint, switch or job must be deliberately classified.</summary>
public sealed class FeatureCoverageTests
{
    // Test-only projection so a future option can be rehearsed without reserving a production ID.
    private sealed record Registration(SettingId Id, string Key, FeatureImpactKind Impact, string Test, bool? DefaultEnabled);

    private static Registration[] Registered() => FeatureCatalog.All.Select(entry =>
        new Registration(entry.Id, entry.Key, entry.Impact, entry.Test, entry.DefaultEnabled)).ToArray();

    private sealed record Surface(string Area, string Names, string? ProtectedReason, params SettingId[] Controls)
    {
        public IEnumerable<string> Keys => Names.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => $"{Area}.{name}");
    }

    // A mixed operation can have both an essential path and restricted optional choices.
    private static readonly Surface[] Inventory =
    [
        new("Query", "applicationSettings", "Operators must be able to recover from a restrictive configuration"),
        new("Query", "enabledLanguages scoreConfiguration resultsEmailDelayMinutes identityProvider",
            "Public bootstrap values contain no feature inventory or private deployment information"),
        new("Query", "privacyNotice refTestByToken", "Participant access uses the notice and token checks"),
        new("PrivacyNoticeDto", "controllerName controllerAddress contactEmail noticeVersion noticeEffectiveDate " +
            "retentionYears revision currentRevision superseded format serverTimeUtc refreshAtUtc document",
            "Public, immutable notice details for informed participant choices"),
        new("PrivacyNoticeDocument", "language consent linkLabel title updated sections",
            "Reviewing one published translation cannot depend on optional controls"),
        new("PrivacyNoticeSection", "key title paragraphs linkLabel", "Published plain text and fixed link roles"),
        new("Query", "refTests refTest examSessions examSession", "Staff must still support existing exams and review totals"),
        new("Query", "publicationDefaults examCreationDefaults", "Existing authorized creators can inspect inherited defaults"),
        new("Query", "previewRefTestPublication previewExamSessionPublication", "Staff must review releases already owed"),
        new("Query", "refTestTitles", null, FeatureSuggestTitles),
        new("Query", "searchQuestionsByNumber", null, FeatureSearchQuestions),
        new("Query", "questionsByNumber", null, FeatureLookupQuestions),
        new("Query", "auditLogs", null, FeatureAuditBrowser),
        new("Query", "refTestTemplates previewRefTestTemplate", null, FeatureTemplates, FeatureCreateStandalone,
            FeatureCreateSessions, FeatureSubmitForApproval),
        new("Mutation", "createRefTestTemplate updateRefTestTemplate", null, FeatureTemplates, FeatureCreateStandalone,
            FeatureCreateSessions, FeatureSubmitForApproval, FeatureChooseQuestions, FeatureLookupQuestions,
            FeatureIndividualDraw, FeatureCustomWindows, FeatureNewAutoInvitations, FeatureNewAutoResults,
            FeatureCustomScoring, FeatureCustomPublication),
        new("Mutation", "retireRefTestTemplate", null, FeatureTemplates, FeatureCreateStandalone,
            FeatureCreateSessions, FeatureSubmitForApproval),
        new("RefTestTemplatePage", "items hasMore", null, FeatureTemplates),
        new("RefTestTemplateItem", "id name version", null, FeatureTemplates),
        new("RefTestTemplatePreview", "id name version defaults numberOfQuestions maxTimeInMinutes problems " +
            "inheritScoring inheritPublication", null, FeatureTemplates),
        new("RefTestTemplatePreview", "selection specificQuestionNumbers", null,
            FeatureTemplates, FeatureChooseQuestions, FeatureLookupQuestions, FeatureIndividualDraw),
        new("RefTestTemplatePreview", "invitationMode", null, FeatureTemplates, FeatureCustomWindows, FeatureNewAutoInvitations),
        new("RefTestTemplatePreview", "sendAutomatedResults", null, FeatureTemplates, FeatureNewAutoResults),
        new("RefTestTemplatePreview", "scoringOverride", null, FeatureTemplates, FeatureCustomScoring),
        new("RefTestTemplatePreview", "publicationOverride", null, FeatureTemplates, FeatureCustomPublication),
        new("RefTestTemplateScoring", "passingPercentage inCorrect notAnswered negativeScore penalizeGuessingStrategy",
            null, FeatureTemplates, FeatureCustomScoring),
        new("RefTestTemplatePublication", "score review", null, FeatureTemplates, FeatureCustomPublication),
        new("RefTestTemplateProblem", "field code position", null, FeatureTemplates, FeatureLookupQuestions),
        new("Query", "participantGroups participantGroupMembers", null, FeatureManageParticipantGroups,
            FeatureImportParticipantGroups, FeatureCreateStandalone, FeatureCreateSessions, FeatureSubmitForApproval),
        new("Mutation", "createParticipantGroup renameParticipantGroup retireParticipantGroup " +
            "addParticipantGroupMember correctParticipantGroupMember removeParticipantGroupMember renewParticipantGroupMember",
            null, FeatureManageParticipantGroups),
        new("ParticipantGroupPage", "items hasMore", null, FeatureManageParticipantGroups, FeatureImportParticipantGroups),
        new("ParticipantGroupItem", "id name version count", null, FeatureManageParticipantGroups, FeatureImportParticipantGroups),
        new("ParticipantGroupMemberPage", "items hasMore", null, FeatureManageParticipantGroups, FeatureImportParticipantGroups),
        new("ParticipantGroupMemberItem", "id version firstName lastName email confirmedAtUtc expiresAtUtc",
            null, FeatureManageParticipantGroups, FeatureImportParticipantGroups),
        new("CreateParticipantGroupPayload", "id version errorCode", null, FeatureManageParticipantGroups),
        new("RenameParticipantGroupPayload", "id version errorCode", null, FeatureManageParticipantGroups),
        new("RetireParticipantGroupPayload", "id version errorCode", null, FeatureManageParticipantGroups),
        new("AddParticipantGroupMemberPayload", "id version errorCode", null, FeatureManageParticipantGroups),
        new("CorrectParticipantGroupMemberPayload", "id version errorCode", null, FeatureManageParticipantGroups),
        new("RemoveParticipantGroupMemberPayload", "id version errorCode", null, FeatureManageParticipantGroups),
        new("RenewParticipantGroupMemberPayload", "id version errorCode", null, FeatureManageParticipantGroups),

        new("Mutation", "previewApplicationSettings applyApplicationSettings", "Settings recovery requires both live grants"),
        new("Mutation", "previewMailboxReview applyMailboxReview", "Mandatory private review requires its own live grant"),
        new("PreviewMailboxReviewPayload", "availableActions raisedAtUtc reviewDueAtUtc interruption receivedAtUtc confirmation errorCode",
            "The privacy owner must be able to review one exact mailbox"),
        new("ApplyMailboxReviewPayload", "availableActions raisedAtUtc reviewDueAtUtc interruption receivedAtUtc confirmation errorCode",
            "Private decisions must remain available during operational pauses"),
        new("Mutation", "createRefTestSession acceptPrivacyNotice startRefTest saveRefTestProgress completeRefTest",
            "A participant can enter, resume and finish an authorized attempt"),
        new("Mutation", "withdrawConsent requestPrivacyWithdrawal confirmPrivacyWithdrawal",
            "Consent withdrawal remains available"),
        new("Mutation", "requestPersonalDataExport confirmPersonalDataExport", "Personal data access remains available"),
        new("Mutation", "publishRefTestResults publishExamSessionResults", "Publication commitments survive a pause"),
        new("Mutation", "retryExamSessionEntries", "An unchanged retry recovers an already committed enrollment"),
        new("Mutation", "createRefTests", null, FeatureCreateStandalone, FeatureCreateBatch, FeatureChooseQuestions,
            FeatureSubmitForApproval, FeatureIndividualDraw, FeatureCustomWindows, FeatureCustomScoring,
            FeatureCustomPublication, FeatureNewAutoInvitations, FeatureNewAutoResults, FeatureNotifyApprovers,
            FeatureImportParticipantGroups),
        new("Mutation", "createExamSession", "Replay of an existing receipt does not create another sitting",
            FeatureCreateSessions, FeatureSubmitForApproval, FeatureChooseQuestions, FeatureIndividualDraw,
            FeatureCustomWindows, FeatureCustomScoring, FeatureCustomPublication, FeatureNewAutoInvitations,
            FeatureNewAutoResults, FeatureNotifyApprovers, FeatureImportParticipantGroups),
        new("Mutation", "addExamSessionEntries", "An existing receipt stays recoverable",
            FeatureAddSessionEntries, FeatureSubmitForApproval, FeatureNotifyApprovers),
        new("Mutation", "approveRefTests rejectRefTests", "A single approval decision remains available",
            FeatureBulkActions, FeatureNotifyDecisions),
        new("Mutation", "updateRefTestDetails", "Basic corrections remain available without discretionary delivery",
            FeatureRequestInvitations, FeatureDispatchInvitations),
        new("Mutation", "updateRefTestConfiguration", null, FeatureChangeConfiguration, FeatureRedrawQuestions,
            FeatureChooseQuestions),
        new("Mutation", "updateRefTestNotificationSettings", "Opting out does not enroll anyone",
            FeatureChangeNotifications, FeatureNewAutoInvitations, FeatureNewAutoResults),
        new("Mutation", "extendRefTestTime", null, FeatureGrantExtraTime),
        new("Mutation", "regenerateRefTestToken", null, FeatureRotateLink, FeatureRequestInvitations, FeatureDispatchInvitations),
        new("Mutation", "resetRefTests", null, FeatureSoftReset, FeatureHardReset, FeatureRotateLink, FeatureBulkActions,
            FeatureMoveAttemptWindow, FeatureChangeNotifications, FeatureNewAutoInvitations, FeatureRequestInvitations,
            FeatureDispatchInvitations),
        new("Mutation", "reviveRefTests", null, FeatureRevive, FeatureBulkActions, FeatureMoveAttemptWindow,
            FeatureChangeNotifications, FeatureNewAutoInvitations, FeatureDispatchInvitations),
        new("Mutation", "rescheduleRefTest", null, FeatureMoveAttemptWindow, FeatureChangeNotifications, FeatureNewAutoInvitations),
        new("Mutation", "rescheduleExamSession", null, FeatureMoveSessionWindow, FeatureChangeNotifications, FeatureNewAutoInvitations),
        new("Mutation", "deleteRefTests", null, FeatureDeleteTests, FeatureBulkActions),
        new("Mutation", "sendInvitations", null, FeatureBulkActions, FeatureRequestInvitations, FeatureDispatchInvitations),
        new("Mutation", "sendResults", null, FeatureBulkActions, FeatureRequestResults),
        new("Mutation", "sendReport", null, FeatureRequestReports, FeatureReportPdf, FeatureReportExcel, FeatureDispatchReports),

        new("Subscription", "refTestsUpdated refTestUpdated", null, FeatureStaffLiveUpdates),
        new("Subscription", "refTestTimeExtended refTestSessionLock", "Participant timing and session ownership must stay current"),
        new("RefTest", "questions selectedAnswerIds wrongQuestionIds wrongAnswerIds", null, FeatureStaffQuestionReview),
        new("RefTest", "recipientCorrectionOutcome", "Authorized staff need confirmation of mandatory access renewal even when mail is disabled"),
        new("RefTest", "id version title firstName lastName name email canEditParticipantDetails invitationSent " +
            "sendInvitationsAutomatically maxTimeInMinutes numberOfQuestions createdAt startedAt completedAt scoringPolicy " +
            "scoringOutcome publication percentage questionScore answerScore questionTotal answerTotal resultsSent " +
            "sendResultsAutomatically status currentQuestionIndex language rejectionReason scheduledAt schedule " +
            "canReschedule isAnonymized anonymizedAt", "Authorized staff retain non-review fields on existing exams"),
        new("RefTestCompleted", "selectedAnswerIds", null, FeatureStaffLiveUpdates, FeatureStaffQuestionReview),
        new("RefTestCompleted", "id status completedAt questionScore questionTotal answerScore answerTotal percentage language",
            null, FeatureStaffLiveUpdates),
        new("ExamSessionSettings", "specificQuestionNumbers sharedQuestionIds", null, FeatureStaffQuestionReview),
        new("ExamSessionSettings", "numberOfQuestions maxTimeInMinutes selection sendAutomatedInvitations " +
            "sendAutomatedResults scheduledAt schedule scoringPolicy", "Existing sessions retain their frozen settings"),
        new("ExamSession", "id name titleId title createdAtUtc rosterLockedAtUtc version settings publication canReschedule roster",
            "Staff retain the roster and release controls for existing sittings"),
        new("ExamSessionRosterEntry", "id position submittedAtUtc version excluded status failure retryExpiresAtUtc " +
            "retryBlockedUntilUtc refTestId invitationSent isScheduleOverride schedule name email percentage " +
            "scoringOutcome passingPercentage questionScore answerScore answerTotal", "Roster support and totals need no answer key"),
        new("Question", "id number phrase answers", null, FeatureStaffQuestionReview, FeatureSearchQuestions, FeatureLookupQuestions),
        new("Answer", "id number phrase isCorrect", null, FeatureStaffQuestionReview, FeatureSearchQuestions, FeatureLookupQuestions),
        new("ParticipantRefTest", "id noticeOfferRevision noticeReceiptId name email numberOfQuestions maxTimeInMinutes serverTimeUtc opensAtUtc startBeforeUtc " +
            "timeZoneId availability scoreAvailability reviewAvailability startedAt status currentQuestionIndex selectedAnswerIds " +
            "questionTotal questionScore answerScore answerTotal percentage passingPercentage scoringOutcome " +
            "sendResultsAutomatically resultsSent questions", "Token, timing and release checks govern participant data"),
        new("ParticipantQuestion", "id number phrase answers", "Running exams and released reviews use the participant projection"),
        new("ParticipantAnswer", "id number phrase isCorrect", "Only a released review can reveal answer correctness"),

        new("GET", "Account/Login Account/Session Account/User Account/IsAuthenticated", "Required staff authentication and verification"),
        new("POST", "Account/Logout", "Required sign-out for the verified staff session"),
        new("GET", "Account/Permissions Account/Capabilities", "Identity-bound authorization and capability discovery"),
        new("Job", "InvitationEmail", null, FeatureDispatchInvitations),
        new("Job", "ResultEmail", null, FeatureDispatchResults),
        new("Job", "ReportEmail", null, FeatureDispatchReports),
        new("Job", "ApprovalNotificationEmail", null, FeatureDispatchApproverNotices),
        new("Job", "ApprovalDecisionEmail", null, FeatureDispatchDecisionNotices),
        new("Job", "RefTestExpiration", "Expired exams must still be finalized"),
        new("Job", "PersonalDataExportChallengeEmail PersonalDataExportDeliveryEmail", "Personal data access and verification"),
        new("Job", "PrivacyWithdrawalChallengeEmail PrivacyWithdrawalBatch", "Withdrawal verification and privacy cleanup"),
    ];

    [Fact]
    public async Task CompiledGraphQlControllerAndJobSurfacesHaveNoImplicitExemptions()
    {
        await using var provider = AuthorizationSchemaTests.BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames), TestContext.Current.CancellationToken);
        var schema = executor.Schema;
        var actual = new List<string>();
        AddFields(schema.QueryType);
        AddFields(Assert.IsAssignableFrom<IComplexTypeDefinition>(schema.MutationType));
        AddFields(Assert.IsAssignableFrom<IComplexTypeDefinition>(schema.SubscriptionType));
        foreach (var name in new[] { "RefTest", "RefTestCompleted", "ExamSessionSettings", "ExamSession",
                     "ExamSessionRosterEntry", "Question", "Answer", "ParticipantRefTest", "ParticipantQuestion", "ParticipantAnswer",
                     "PrivacyNoticeDto", "PrivacyNoticeDocument", "PrivacyNoticeSection",
                     "RefTestTemplatePage", "RefTestTemplateItem", "RefTestTemplatePreview", "RefTestTemplateScoring",
                     "RefTestTemplatePublication", "RefTestTemplateProblem", "ParticipantGroupPage", "ParticipantGroupItem",
                     "ParticipantGroupMemberPage", "ParticipantGroupMemberItem",
                     "PreviewMailboxReviewPayload", "ApplyMailboxReviewPayload",
                     "CreateParticipantGroupPayload",
                     "RenameParticipantGroupPayload",
                     "RetireParticipantGroupPayload",
                     "AddParticipantGroupMemberPayload",
                     "CorrectParticipantGroupMemberPayload",
                     "RemoveParticipantGroupMemberPayload",
                     "RenewParticipantGroupMemberPayload" })
            AddFields(schema.Types.GetType<IComplexTypeDefinition>(name));

        var services = new ServiceCollection().AddLogging();
        services.AddControllers().AddApplicationPart(typeof(AccountController).Assembly);
        await using var mvc = services.BuildServiceProvider();
        var actions = mvc.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items;
        foreach (var action in actions.OfType<ControllerActionDescriptor>())
        {
            var verbs = Assert.Single(action.ActionConstraints!.OfType<HttpMethodActionConstraint>()).HttpMethods;
            foreach (var verb in verbs) actual.Add($"{verb}.{action.AttributeRouteInfo!.Template}");
        }

        foreach (var job in Enum.GetValues<JobType>())
        {
            var key = $"Job.{job}";
            actual.Add(key);
            var mapping = Assert.Single(Inventory, row => row.Keys.Contains(key));
            Assert.Equal(mapping.Controls.Cast<SettingId?>().SingleOrDefault(), FeatureDispatchPolicy.DispatchSetting(job));
        }
        VerifySurfaces(actual, Inventory, Registered());

        void AddFields(IComplexTypeDefinition type) => actual.AddRange(type.Fields
            .Where(field => !field.Name.StartsWith("__", StringComparison.Ordinal))
            .Select(field => $"{type.Name}.{field.Name}"));
    }

    private static void VerifySurfaces(IEnumerable<string> actual, Surface[] mappings, IEnumerable<Registration> entries)
    {
        var expected = mappings.SelectMany(row => row.Keys).ToArray();
        var names = actual.ToArray();
        var registered = entries.Select(entry => entry.Id).ToHashSet();
        var missing = names.Except(expected).ToArray();
        var orphaned = expected.Except(names).ToArray();
        if (missing.Length != 0 || orphaned.Length != 0 || expected.Distinct().Count() != expected.Length ||
            names.Distinct().Count() != names.Length)
            throw new InvalidOperationException($"Unclassified [{string.Join(", ", missing)}], orphaned [{string.Join(", ", orphaned)}]");

        foreach (var mapping in mappings)
        {
            if (mapping.Controls.Length == 0 && string.IsNullOrWhiteSpace(mapping.ProtectedReason))
                throw new InvalidOperationException($"Missing protected reason for {mapping.Names}");
            if (mapping.Controls.Any(id => !registered.Contains(id)))
                throw new InvalidOperationException($"Unknown switch on {mapping.Names}");
        }
        var controlled = mappings.SelectMany(row => row.Controls).ToHashSet();
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.DefaultEnabled is null)
                throw new InvalidOperationException("Missing key or default");
            if (entry.Impact != FeatureImpactKind.Browser && !controlled.Contains(entry.Id))
                throw new InvalidOperationException($"No server mapping for {entry.Key}");
        }
    }

    [Fact]
    public void InventoryFailsClosedForNewOperationsOrRemovedClassifications()
    {
        var actual = Inventory.SelectMany(surface => surface.Keys).ToArray();
        var features = Registered();
        VerifySurfaces(actual, Inventory, features);
        foreach (var addition in new[] { "Mutation.futureAction", "Subscription.futureTopic", "Query.futureLookup",
                     "RefTest.futureAnswers", "GET.Exports/Download", "Job.FutureDelivery" })
            Assert.Throws<InvalidOperationException>(() => VerifySurfaces([.. actual, addition], Inventory, features));
        Assert.Throws<InvalidOperationException>(() => VerifySurfaces(actual, Inventory[1..], features));
        Assert.Throws<InvalidOperationException>(() => VerifySurfaces(actual[1..], Inventory, features));
        Assert.Throws<InvalidOperationException>(() => VerifySurfaces(actual,
            [Inventory[0] with { ProtectedReason = "" }, .. Inventory[1..]], features));
        Assert.Throws<InvalidOperationException>(() => VerifySurfaces(actual, Inventory, features.Where(f => f.Id != FeatureAuditBrowser)));
    }

    [Fact]
    public async Task BrowserToolsAndStaffActionsMatchTheProjectionWhenEnabledAndDenied()
    {
        var definitions = FeatureCatalog.All;
        var active = definitions.Aggregate(FeatureSelection.Defaults, (selection, item) => selection.With(item.Id, true));
        var grants = new HashSet<string> { Permissions.Superadmin };
        var clients = ClientActions();
        foreach (var (version, actions) in clients)
        {
            var staff = await StaffCapabilities.ForAsync(grants, active, version);
            Assert.Equal(version, staff.Version);
            Assert.Distinct(actions);
            Assert.Equal(actions.Order(), staff.Actions.Order());
            Assert.Equal(["PDF", "XLSX"], staff.ReportFormats);
            Assert.Empty((await StaffCapabilities.ForAsync(new HashSet<string>(), active, version)).Actions);
        }
        Assert.Equal(["Templates"], clients[3].Except(clients[2]));
        Assert.Equal(["ManageParticipantGroups", "ImportParticipantGroups"], clients[4].Except(clients[3]));
        var client = clients[4];
        Assert.Equal(Enum.GetValues<SettingId>().Where(id => id.ToString().StartsWith("Feature", StringComparison.Ordinal)).Order(),
            definitions.Select(item => item.Id).Order());
        Assert.Equal(definitions.Select(d => d.Key).Order(), SettingCatalog.All
            .Where(item => item.Key.StartsWith("Features:", StringComparison.Ordinal)).Select(item => item.Key).Order());
        // Notice delivery and report internals are not exposed as UI action identifiers.
        SettingId[] privateSettings = [FeatureNotifyApprovers, FeatureDispatchApproverNotices, FeatureNotifyDecisions,
            FeatureDispatchDecisionNotices, FeatureReportPdf, FeatureReportExcel, FeatureDispatchReports];
        Assert.Equal(definitions.Where(d => !privateSettings.Contains(d.Id)).Select(d => d.Action).Order(), client.Order());
        foreach (var entry in definitions)
        {
            Assert.Equal(entry.DefaultEnabled, FeatureSelection.Defaults[entry.Id]);
            var disabled = active.With(entry.Id, false);
            var denied = await StaffCapabilities.ForAsync(grants, disabled, 4);
            Assert.DoesNotContain(entry.Action, denied.Actions);
            Assert.False(disabled.Available(entry.Id));
            if (entry.Id is FeatureReportPdf or FeatureReportExcel)
                Assert.Equal(entry.Id == FeatureReportPdf ? "XLSX" : "PDF", Assert.Single(denied.ReportFormats));
            if (entry.Id is FeatureDispatchReports or FeatureRequestReports)
                Assert.Empty(denied.ReportFormats);
        }
    }

    private static Dictionary<int, string[]> ClientActions()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "RefTestManagement.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var client = File.ReadAllText(Path.Combine(root.FullName, "RefTestManagement.Ui", "src", "app", "services",
            "feature-capabilities.ts"));
        string[] Read(string pattern)
        {
            var body = Regex.Match(client, pattern).Groups[1].Value;
            Assert.NotEmpty(body);
            return Regex.Matches(body, """['"]([A-Za-z][A-Za-z0-9]*)['"]""")
                .Select(match => match.Groups[1].Value).ToArray();
        }

        var version2 = Read(@"const\s+version2Actions\s*=\s*\[([^\]]+)\]");
        var templates = Read(@"const\s+version3Actions\s*=\s*\[\s*\.\.\.version2Actions\s*,([^\]]+)\]");
        var groups = Read(@"export\s+const\s+featureActions\s*=\s*\[\s*\.\.\.version3Actions\s*,([^\]]+)\]");
        return new()
        {
            [2] = version2,
            [3] = [.. version2, .. templates],
            [4] = [.. version2, .. templates, .. groups]
        };
    }

    private sealed record Evidence(Type Suite, string Method, params SettingId[] Switches);

    private static readonly Evidence[] Cases =
    [
        new(typeof(ParticipantGroupAuthorizationTests), nameof(ParticipantGroupAuthorizationTests.BothSwitchesGateOnlyTheirOwnPurposes),
            FeatureManageParticipantGroups),
        new(typeof(ParticipantGroupAuthorizationTests), nameof(ParticipantGroupAuthorizationTests.GroupedCreationRequiresLiveImportBeforeAnyReviewOrDraw),
            FeatureImportParticipantGroups),
        new(typeof(TemplateAuthorizationTests), nameof(TemplateAuthorizationTests.DisabledOrDeniedOperationsHaveNoLookupAndNoSideEffects),
            FeatureTemplates),
        new(typeof(FeatureCoverageTests), nameof(BrowserToolsAndStaffActionsMatchTheProjectionWhenEnabledAndDenied),
            FeaturePasteParticipants, FeaturePasteQuestions, FeatureColumnPreferences),
        new(typeof(FeatureCreationTests), nameof(FeatureCreationTests.ExplicitChoicesHaveIndependentRequirements),
            FeatureCreateStandalone, FeatureCreateBatch, FeatureCreateSessions, FeatureSubmitForApproval, FeatureChooseQuestions,
            FeatureIndividualDraw, FeatureCustomScoring, FeatureCustomPublication, FeatureNewAutoInvitations, FeatureNewAutoResults),
        new(typeof(FeatureCreationTests), nameof(FeatureCreationTests.DefaultScheduleSurvivesButNoAlternativeDateInputBypassesTheCheck),
            FeatureCustomWindows),
        new(typeof(FeatureCreationTests), nameof(FeatureCreationTests.AdditionsAreIndependentOfNewSittingsAndOldPolicyChoices),
            FeatureAddSessionEntries),
        new(typeof(FeatureReadTests), nameof(FeatureReadTests.AliasedLookupRequiresPermissionAndLiveFeature),
            FeatureSuggestTitles, FeatureSearchQuestions, FeatureLookupQuestions, FeatureAuditBrowser),
        new(typeof(ExamSessionQueryTests), nameof(ExamSessionQueryTests.QuestionReviewRedactsSessionSelectionsAndRestoresWithoutLosingRosterAccess),
            FeatureStaffQuestionReview),
        new(typeof(FeatureSubscriptionTests), nameof(FeatureSubscriptionTests.RevocationOrOutageDropsAlreadyBufferedEventsAndClosesOnce),
            FeatureStaffLiveUpdates),
        new(typeof(RefTestAtomicMutationTests), nameof(RefTestAtomicMutationTests.DisabledConfigurationAndExtensionRequestsFailBeforeResolvingATitleOrLoadingAnAttempt),
            FeatureChangeConfiguration, FeatureRedrawQuestions, FeatureGrantExtraTime),
        new(typeof(RefTestUpdateHandlerTests), nameof(RefTestUpdateHandlerTests.EnablingBothNotificationsRefusesTheWholeChangeWhenOneIsDisabled),
            FeatureChangeNotifications),
        new(typeof(RefTestReschedulingTests), nameof(RefTestReschedulingTests.Disabled_change_rejects_a_reviewed_enrollment_without_touching_the_manual_request),
            FeatureMoveAttemptWindow),
        new(typeof(ExamSessionScheduleTests), nameof(ExamSessionScheduleTests.Session_window_control_is_independent_of_attempt_rescheduling_and_bulk_actions),
            FeatureMoveSessionWindow),
        new(typeof(RefTestResetHandlerTests), nameof(RefTestResetHandlerTests.Denied_reset_keeps_all_results_tokens_and_jobs),
            FeatureRotateLink, FeatureSoftReset, FeatureHardReset),
        new(typeof(RefTestResetHandlerTests), nameof(RefTestResetHandlerTests.Revival_rechecks_replacement_and_delivery_before_rotation),
            FeatureRevive),
        new(typeof(FeatureActionTests), nameof(FeatureActionTests.DisabledActionsCannotStartProcessing),
            FeatureDeleteTests, FeatureRequestInvitations, FeatureRequestResults),
        new(typeof(FeatureActionTests), nameof(FeatureActionTests.BulkDenialIsAtomicAcrossAllDecisionAndEmailPaths),
            FeatureBulkActions),
        new(typeof(ExamSessionMutationTests), nameof(ExamSessionMutationTests.Approval_proposals_and_their_optional_notices_have_separate_controls),
            FeatureNotifyApprovers),
        new(typeof(FeatureReleaseTests), nameof(FeatureReleaseTests.SingleDecisionsRemainAvailableWithAllOptionalFeaturesOff),
            FeatureNotifyDecisions),
        new(typeof(FeatureDispatchTests), nameof(FeatureDispatchTests.PauseAfterRenderingReadsAgainBeforeHandoff),
            FeatureDispatchInvitations, FeatureDispatchResults, FeatureDispatchApproverNotices, FeatureDispatchDecisionNotices, FeatureDispatchReports),
        new(typeof(FeatureReportTests), nameof(FeatureReportTests.GraphQlAcceptsOptionalFormatConfirmationAndReturnsTheStaleCode),
            FeatureRequestReports),
        new(typeof(FeatureReportTests), nameof(FeatureReportTests.LaterChangesCannotExpandTheReviewedAttachmentsOrRecipients),
            FeatureReportPdf, FeatureReportExcel),
    ];

    private static void VerifyCases(IEnumerable<Registration> entries, IEnumerable<Evidence> cases)
    {
        var assembly = typeof(FeatureCoverageTests).Assembly;
        var checks = cases.SelectMany(item => item.Switches.Select(id => (id, item))).ToDictionary(t => t.id, t => t.item);
        foreach (var entry in entries)
        {
            var suite = assembly.GetType($"{typeof(FeatureCoverageTests).Namespace}.{entry.Test}");
            if (suite is null || !suite.GetMethods().Any(Executable) ||
                !checks.Remove(entry.Id, out var test) || !Executable(test.Suite.GetMethod(test.Method)))
                throw new InvalidOperationException($"Missing executable test for {entry.Key}");
        }
        if (checks.Count > 0) throw new InvalidOperationException("Orphan test registration");

        static bool Executable(MethodInfo? method) =>
            method?.GetCustomAttribute<FactAttribute>() is { Skip: null, Explicit: false };
    }

    [Fact]
    public void FutureOptionRequiresAnOffDefaultOperationTestAndEveryTranslationBeforeAdoption()
    {
        const SettingId future = (SettingId)int.MaxValue;
        var option = new Registration(future, "Features:FutureChoice", FeatureImpactKind.StaffAction,
            nameof(FeatureCoverageTests), false);
        Assert.False(Enum.IsDefined(future));
        Assert.DoesNotContain(FeatureCatalog.All, item => item.Key == option.Key);
        var actual = Inventory.SelectMany(surface => surface.Keys).Append("Mutation.futureAction").ToArray();
        Surface[] mapped = [.. Inventory, new("Mutation", "futureAction", null, future)];
        Evidence[] tested = [.. Cases, new(typeof(FeatureCoverageTests),
            nameof(InventoryFailsClosedForNewOperationsOrRemovedClassifications), future)];
        var locales = FeatureDocumentationTests.ReadLocales();
        string[] labels = ["settingsCatalog.label.Features_FutureChoice", "settingsCatalog.help.FEATURE_FUTURE_CHOICE"];

        void Check(Registration candidate, Surface[] mappings, Evidence[] cases)
        {
            if (candidate.DefaultEnabled == true)
                throw new InvalidOperationException("Future optional features must start disabled");
            Registration[] entries = [.. Registered(), candidate];
            VerifySurfaces(actual, mappings, entries);
            VerifyCases(entries, cases);
            if (FeatureDocumentationTests.LocalizationGaps(locales, labels).Any())
                throw new InvalidOperationException("Incomplete language coverage");
        }

        // Only mutate the in-memory fixture. Leave the feature out of deployed settings and locale files.
        Assert.Throws<InvalidOperationException>(() => Check(option, mapped, tested));
        foreach (var (language, locale) in locales)
        {
            locale["settingsCatalog"]!["label"]!["Features_FutureChoice"] = $"{language} label";
            locale["settingsCatalog"]!["help"]!["FEATURE_FUTURE_CHOICE"] = $"{language} explanation";
        }
        Check(option, mapped, tested);
        Assert.Throws<InvalidOperationException>(() => Check(option with { Key = "" }, mapped, tested));
        Assert.Throws<InvalidOperationException>(() => Check(option with { DefaultEnabled = null }, mapped, tested));
        Assert.Throws<InvalidOperationException>(() => Check(option with { DefaultEnabled = true }, mapped, tested));
        Assert.Throws<InvalidOperationException>(() => Check(option, Inventory, tested));
        Assert.Throws<InvalidOperationException>(() => Check(option, mapped, Cases));
        locales["fr"]["settingsCatalog"]!["help"]!["FEATURE_FUTURE_CHOICE"] = null;
        Assert.Throws<InvalidOperationException>(() => Check(option, mapped, tested));
    }

    [Fact]
    public void TestDeclarationsAndMixedDependencyEdgesFailClosed()
    {
        var entries = Registered();
        FeatureCatalog.Check(FeatureCatalog.All);
        VerifyCases(entries, Cases);
        Assert.Throws<InvalidOperationException>(() => VerifyCases(entries, Cases[1..]));
        Assert.Throws<InvalidOperationException>(() => VerifyCases(entries, [Cases[0] with { Method = "Missing" }, .. Cases[1..]]));
        Assert.Throws<InvalidOperationException>(() => VerifyCases(entries.Skip(1), Cases));
        Assert.Throws<InvalidOperationException>(() => VerifyCases(entries.Select(item =>
            item.Id == FeaturePasteQuestions ? item with { Test = "FutureTests" } : item), Cases));
        var session = FeatureCatalog.Get(FeatureCreateSessions);
        var approval = FeatureCatalog.Get(FeatureSubmitForApproval);
        Assert.Throws<SettingsValidationException>(() => FeatureCatalog.Check(FeatureCatalog.All.Select(item =>
            item == session ? item with { Requires = [approval.Id] } : item)));
        Assert.Throws<SettingsValidationException>(() => FeatureCatalog.Check(FeatureCatalog.All.Where(item => item.Id != session.Id)));
    }
}
