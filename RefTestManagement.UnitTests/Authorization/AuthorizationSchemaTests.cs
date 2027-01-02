using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Privacy;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Types;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class AuthorizationSchemaTests
{
    private const string NestedQuestionId = "nested-question-id";
    private const string ResultQuestionId = "result-question-id";
    private const string ResultAnswerId = "result-answer-id";
    private const string SelectedAnswerId = "selected-answer-id";

    [Fact]
    public async Task RecipientOutcomeRequiresBothStaffPoliciesAndHasNoCredentialProjection()
    {
        await using var provider = BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var schema = (await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames),
            TestContext.Current.CancellationToken)).Schema;
        var mutations = Assert.IsAssignableFrom<IComplexTypeDefinition>(schema.MutationType);
        var update = Assert.Single(mutations.Fields, field => field.Name == "updateRefTestDetails");
        Assert.DoesNotContain(update.Name, AnonymousFields(mutations));
        var input = Assert.IsAssignableFrom<InputObjectType>(Assert.Single(update.Arguments).Type.NamedType());
        Assert.Equal(["confirmSameParticipant", "email", "expectedVersion", "firstName", "id", "lastName",
            "resendInvitation"], input.Fields.Select(f => f.Name).Order());
        var version = input.Fields.Single(f => f.Name == "expectedVersion");
        Assert.Equal("Long", version.Type.NamedType().Name);
        Assert.IsNotType<NonNullType>(version.Type);
        var staff = schema.Types.GetType<IComplexTypeDefinition>("RefTest");
        var field = Assert.Single(staff.Fields, f => f.Name == "recipientCorrectionOutcome");
        Assert.Equal(2, field.Directives.Count(d => d.Definition.Name == "authorize"));
        Assert.Equal("RecipientCorrectionOutcome", field.Type.NamedType().Name);
        Assert.IsNotType<NonNullType>(field.Type);
        var participant = schema.Types.GetType<IComplexTypeDefinition>("ParticipantRefTest");
        Assert.DoesNotContain(participant.Fields, f => f.Name == field.Name);
        foreach (var type in new[] { staff, participant })
            Assert.DoesNotContain(type.Fields, f => f.Name.Contains("token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetailsMappingDiscardsIssuedCredentialsAndDoesNotPersistTheOutcome()
    {
        var attempt = RefTest.Create(Guid.NewGuid(), "Test", "Fixture", "test@example.invalid", 1, 30,
            ["q1"], false, false);
        attempt.UpdateBasicDetails(attempt.FirstName, attempt.LastName, "corrected@example.invalid");
        Assert.NotNull(attempt.IssuedToken);
        foreach (var outcome in Enum.GetValues<RecipientCorrectionOutcome>())
        {
            var response = new RecipientCorrectionResult(attempt, outcome).ToDto();
            Assert.Null(response.Token);
            Assert.Equal(outcome, response.RecipientCorrectionOutcome);
        }
        Assert.Null(attempt.ToDto().RecipientCorrectionOutcome);
    }

    [Fact]
    public void PrivacyWithdrawalResolversArePublicMutationFields()
    {
        var mutationType = typeof(PrivacyWithdrawalMutations);
        Assert.NotNull(mutationType.GetCustomAttribute<MutationTypeAttribute>());

        var methods = mutationType
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .OrderBy(method => method.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            ["ConfirmPrivacyWithdrawalAsync", "RequestPrivacyWithdrawalAsync"],
            methods.Select(method => method.Name));
        Assert.DoesNotContain(
            methods,
            method => method.GetCustomAttribute<AuthorizeAttribute>() is not null);
    }

    [Fact]
    public async Task ParticipantGroupsExposeOnlyPurposeBoundPagesAndRevisionCheckedCommands()
    {
        await using var provider = BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var schema = (await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames),
            TestContext.Current.CancellationToken)).Schema;
        var mutations = Assert.IsAssignableFrom<IComplexTypeDefinition>(schema.MutationType);
        foreach (var name in new[] { "participantGroups", "participantGroupMembers" })
        {
            var read = Assert.Single(schema.QueryType.Fields, field => field.Name == name);
            Assert.DoesNotContain(name, AnonymousFields(schema.QueryType));
            Assert.DoesNotContain(mutations.Fields, field => field.Name == name);
            var purpose = Assert.Single(read.Arguments, argument => argument.Name == "purpose");
            Assert.Equal("ParticipantGroupPurpose", purpose.Type.NamedType().Name);
            Assert.IsType<NonNullType>(purpose.Type);
            string[] arguments = name == "participantGroups"
                ? ["limit", "offset", "purpose", "search"]
                : ["expectedVersion", "groupId", "limit", "offset", "purpose"];
            Assert.Equal(arguments, read.Arguments.Select(a => a.Name).Order());
        }

        string[] Fields(string type) => [.. schema.Types.GetType<ObjectType>(type).Fields
            .Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order()];
        Assert.Equal(["hasMore", "items"], Fields("ParticipantGroupPage"));
        Assert.Equal(["hasMore", "items"], Fields("ParticipantGroupMemberPage"));
        Assert.Equal(["count", "id", "name", "version"], Fields("ParticipantGroupItem"));
        Assert.Equal(["confirmedAtUtc", "email", "expiresAtUtc", "firstName", "id", "lastName", "version"],
            Fields("ParticipantGroupMemberItem"));
        Assert.DoesNotContain(schema.Types, t => t.Name is "ParticipantGroup" or "ParticipantGroupMember");

        var writes = new Dictionary<string, string[]>
        {
            ["createParticipantGroup"] = ["name"],
            ["renameParticipantGroup"] = ["expectedVersion", "groupId", "name"],
            ["retireParticipantGroup"] = ["expectedVersion", "groupId"],
            ["addParticipantGroupMember"] = ["confirmDistinct", "email", "expectedVersion", "firstName", "groupId",
                "lastName", "storageAuthorized"],
            ["correctParticipantGroupMember"] = ["confirmDistinct", "email", "expectedMemberVersion", "expectedVersion",
                "firstName", "groupId", "lastName", "memberId", "storageAuthorized"],
            ["removeParticipantGroupMember"] = ["expectedMemberVersion", "expectedVersion", "groupId", "memberId"],
            ["renewParticipantGroupMember"] = ["expectedMemberVersion", "expectedVersion", "groupId", "memberId",
                "storageAuthorized"]
        };
        foreach (var (name, expected) in writes)
        {
            var write = Assert.Single(mutations.Fields, field => field.Name == name);
            Assert.Equal(2, write.Directives.Count(d => d.Definition.Name == "authorize"));
            Assert.DoesNotContain(schema.QueryType.Fields, field => field.Name == name);
            Assert.Equal(["errorCode", "id", "version"], Fields(write.Type.NamedType().Name));
            var input = Assert.Single(write.Arguments);
            Assert.Equal("input", input.Name);
            var type = Assert.IsAssignableFrom<InputObjectType>(input.Type.NamedType());
            Assert.Equal(expected, type.Fields.Select(field => field.Name).Order());
            Assert.All(type.Fields, field => Assert.IsType<NonNullType>(field.Type));
        }
    }

    [Fact]
    public async Task TemplateOperationsAreStaffOnlyWithNoGenericEntityOrSensitiveInputs()
    {
        await using var provider = BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames),
            TestContext.Current.CancellationToken);
        var schema = executor.Schema;
        var mutations = Assert.IsAssignableFrom<IComplexTypeDefinition>(schema.MutationType);
        foreach (var name in new[] { "refTestTemplates", "previewRefTestTemplate" })
        {
            Assert.DoesNotContain(name, AnonymousFields(schema.QueryType));
            Assert.DoesNotContain(mutations.Fields, field => field.Name == name);
            Assert.Contains(schema.QueryType.Fields, field => field.Name == name);
        }
        foreach (var name in new[] { "createRefTestTemplate", "updateRefTestTemplate", "retireRefTestTemplate" })
        {
            Assert.DoesNotContain(name, AnonymousFields(mutations));
            Assert.Contains(mutations.Fields, field => field.Name == name);
            Assert.DoesNotContain(schema.QueryType.Fields, field => field.Name == name);
        }
        Assert.DoesNotContain(schema.Types, type => type.Name == "RefTestTemplate");
        var input = schema.Types.GetType<InputObjectType>("RefTestTemplateConfigurationInput");
        Assert.Equal(["invitationMode", "maxTimeInMinutes", "numberOfQuestions", "publicationOverride",
            "scoringOverride", "selection", "sendAutomatedResults", "specificQuestionNumbers"],
            input.Fields.Select(field => field.Name).Order());
    }

    [Fact]
    public async Task MailboxReviewsArePrivateLiveMutationsWithNoContactProjection()
    {
        await using var provider = BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var schema = (await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames),
            TestContext.Current.CancellationToken)).Schema;
        var mutations = Assert.IsAssignableFrom<IComplexTypeDefinition>(schema.MutationType);
        foreach (var verb in new[] { "Preview", "Apply" })
        {
            var stem = verb + "MailboxReview";
            var name = verb.ToLowerInvariant() + "MailboxReview";
            var method = typeof(MailboxReviewMutations).GetMethod(stem + "Async")!;
            var authorization = Assert.Single(method.GetCustomAttributes<AuthorizeAttribute>());
            Assert.Equal("live:" + Permissions.Privacy.ReviewMailbox, authorization.Policy);
            Assert.DoesNotContain(schema.QueryType.Fields, field => field.Name == name);
            Assert.DoesNotContain(name, AnonymousFields(mutations));
            var mutation = Assert.Single(mutations.Fields, field => field.Name == name);
            var input = Assert.IsAssignableFrom<InputObjectType>(Assert.Single(mutation.Arguments).Type.NamedType());
            Assert.Equal(stem + "Input", input.Name);
            string[] expected = verb == "Preview" ? ["action", "email"] :
                ["action", "ambiguityResolved", "confirmation", "email", "privatelyRecorded"];
            Assert.Equal(expected, input.Fields.Select(f => f.Name).Order());
            var payload = Assert.IsAssignableFrom<IComplexTypeDefinition>(mutation.Type.NamedType());
            Assert.Equal(stem + "Payload", payload.Name);
            Assert.Equal(["availableActions", "confirmation", "errorCode", "interruption", "raisedAtUtc",
                "receivedAtUtc", "reviewDueAtUtc"], AnonymousFields(payload));
            Assert.Equal("MailboxReviewAction", payload.Fields["availableActions"].Type.NamedType().Name);
            Assert.Equal("MailboxInterruptionKind", payload.Fields["interruption"].Type.NamedType().Name);
        }
    }

    [Fact]
    public async Task SettingsOperationsStayProtectedAndWritesAreOnlyAvailableOnMutation()
    {
        await using var provider = BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames),
            TestContext.Current.CancellationToken);
        var queries = executor.Schema.QueryType;
        var mutations = Assert.IsAssignableFrom<IComplexTypeDefinition>(executor.Schema.MutationType);
        var read = Assert.Single(queries.Fields, field => field.Name == "applicationSettings");
        Assert.Contains(read.Directives, directive => directive.Definition.Name == "authorize");
        Assert.DoesNotContain(mutations.Fields, field => field.Name == "applicationSettings");
        foreach (var name in new[] { "previewApplicationSettings", "applyApplicationSettings" })
        {
            var write = Assert.Single(mutations.Fields, field => field.Name == name);
            Assert.Contains(write.Directives, directive => directive.Definition.Name == "authorize");
            Assert.DoesNotContain(queries.Fields, field => field.Name == name);
        }

        var publicFields = AnonymousFields(queries);
        Assert.Contains("enabledLanguages", publicFields);
        Assert.Contains("scoreConfiguration", publicFields);
        Assert.Contains("resultsEmailDelayMinutes", publicFields);
        Assert.Contains("identityProvider", publicFields);
        Assert.DoesNotContain("publicationDefaults", publicFields);
        Assert.DoesNotContain("examCreationDefaults", publicFields);
        Assert.DoesNotContain("applicationSettings", publicFields);
    }

    [Fact]
    public async Task PublicWithdrawalSchemaUsesAnonymousMutationConventionFields()
    {
        await using var provider = BuildApiSchemaProvider();
        var executorProvider = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executorProvider.GetExecutorAsync(
            Assert.Single(executorProvider.SchemaNames),
            TestContext.Current.CancellationToken);
        var mutation = Assert.IsAssignableFrom<IComplexTypeDefinition>(executor.Schema.MutationType);
        var requestField = mutation.Fields.Single(field => field.Name == "requestPrivacyWithdrawal");
        var confirmationField = mutation.Fields.Single(field => field.Name == "confirmPrivacyWithdrawal");

        Assert.DoesNotContain(
            requestField.Directives,
            directive => directive.Definition.Name is "authorize" or "authorizeByRole");
        Assert.DoesNotContain(
            confirmationField.Directives,
            directive => directive.Definition.Name is "authorize" or "authorizeByRole");
        Assert.DoesNotContain(
            executor.Schema.QueryType.Fields,
            field => field.Name is "requestPrivacyWithdrawal" or "confirmPrivacyWithdrawal");
        // GraphQL GET requests execute queries only; keeping confirmation off Query prevents link prefetch.

        Assert.Equal(
            ["privacyWithdrawalRequestAcknowledgement"],
            AnonymousFields(Assert.IsAssignableFrom<IComplexTypeDefinition>(
                executor.Schema.Types.GetType<IComplexTypeDefinition>(
                    "RequestPrivacyWithdrawalPayload"))));
        Assert.Equal(
            ["privacyWithdrawalConfirmationResult"],
            AnonymousFields(Assert.IsAssignableFrom<IComplexTypeDefinition>(
                executor.Schema.Types.GetType<IComplexTypeDefinition>(
                    "ConfirmPrivacyWithdrawalPayload"))));
        Assert.Equal(
            ["acknowledged"],
            AnonymousFields(Assert.IsAssignableFrom<IComplexTypeDefinition>(
                executor.Schema.Types.GetType<IComplexTypeDefinition>(
                    "PrivacyWithdrawalRequestAcknowledgement"))));
        Assert.Equal(
            ["accepted"],
            AnonymousFields(Assert.IsAssignableFrom<IComplexTypeDefinition>(
                executor.Schema.Types.GetType<IComplexTypeDefinition>(
                    "PrivacyWithdrawalConfirmationResult"))));
    }

    [Fact]
    public async Task AnonymousFieldExposureMatchesTheParticipantContract()
    {
        await using var provider = BuildSchemaProvider();
        var executorProvider = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executorProvider.GetExecutorAsync(
            Assert.Single(executorProvider.SchemaNames),
            TestContext.Current.CancellationToken);

        var refTest = Assert.IsType<IComplexTypeDefinition>(
            executor.Schema.Types.GetType<IComplexTypeDefinition>("RefTest"), exactMatch: false);
        var question = Assert.IsType<IComplexTypeDefinition>(
            executor.Schema.Types.GetType<IComplexTypeDefinition>("Question"), exactMatch: false);
        var answer = Assert.IsType<IComplexTypeDefinition>(
            executor.Schema.Types.GetType<IComplexTypeDefinition>("Answer"), exactMatch: false);
        var participantRefTest = Assert.IsType<IComplexTypeDefinition>(
            executor.Schema.Types.GetType<IComplexTypeDefinition>("ParticipantRefTest"), exactMatch: false);
        var participantQuestion = Assert.IsType<IComplexTypeDefinition>(
            executor.Schema.Types.GetType<IComplexTypeDefinition>("ParticipantQuestion"), exactMatch: false);
        var participantAnswer = Assert.IsType<IComplexTypeDefinition>(
            executor.Schema.Types.GetType<IComplexTypeDefinition>("ParticipantAnswer"), exactMatch: false);

        Assert.Equal(["id"], AnonymousFields(refTest));

        Assert.Empty(AnonymousFields(question));
        Assert.Equal(["id"], AnonymousFields(answer));

        Assert.DoesNotContain("number", AnonymousFields(question));
        Assert.DoesNotContain("number", AnonymousFields(answer));
        Assert.DoesNotContain("isCorrect", AnonymousFields(answer));
        Assert.Equal(
            refTest.Fields.Single(field => field.Name == "id").Type.ToString(),
            participantRefTest.Fields.Single(field => field.Name == "id").Type.ToString());
        Assert.Equal(
            [
                "answerScore",
                "answerTotal",
                "availability",
                "currentQuestionIndex",
                "email",
                "id",
                "maxTimeInMinutes",
                "name",
                "noticeOfferRevision",
                "noticeReceiptId",
                "numberOfQuestions",
                "opensAtUtc",
                "passingPercentage",
                "percentage",
                "questionScore",
                "questionTotal",
                "questions",
                "resultsSent",
                "reviewAvailability",
                "scoreAvailability",
                "scoringOutcome",
                "selectedAnswerIds",
                "sendResultsAutomatically",
                "serverTimeUtc",
                "startBeforeUtc",
                "startedAt",
                "status",
                "timeZoneId"
            ],
            AnonymousFields(participantRefTest));
        Assert.Equal(["answers", "id", "number", "phrase"], AnonymousFields(participantQuestion));
        Assert.Equal(["id", "isCorrect", "number", "phrase"], AnonymousFields(participantAnswer));
        var participantQuestions = participantRefTest.Fields.Single(field => field.Name == "questions");
        Assert.Empty(participantQuestions.Arguments);
        Assert.DoesNotContain(participantQuestions.Arguments, argument => argument.Name == "includeIsCorrect");
        Assert.DoesNotContain(participantQuestions.Arguments, argument => argument.Name == "randomAnswerOrder");
        Assert.DoesNotContain(executor.Schema.QueryType.Fields, field => field.Name is "node" or "nodes");
    }

    [Fact]
    public async Task RefTestQuestionIdentifiersRequireQuestionPermissionButResultIdsRemainAvailable()
    {
        var questionsService =
            DispatchProxy.Create<IIhfRulesQuestionsService, QuestionAuthorizationQuestionsService>();
        await using var app = await BuildQuestionAuthorizationTestServer(questionsService);
        var client = app.GetTestClient();

        using var deniedQuestionsExecution = await ExecuteGraphQlAsync(
            client,
            "query { refTest { questions { id } } }",
            TestContext.Current.CancellationToken,
            Permissions.RefTests.ViewDetail);
        Assert.NotEmpty(GraphQlErrors(deniedQuestionsExecution));
        Assert.DoesNotContain(NestedQuestionId, deniedQuestionsExecution.RootElement.GetRawText());

        using var deniedQuestionIdExecution = await ExecuteGraphQlAsync(
            client,
            "query { question { id } }",
            TestContext.Current.CancellationToken,
            Permissions.RefTests.ViewDetail);
        Assert.NotEmpty(GraphQlErrors(deniedQuestionIdExecution));
        Assert.DoesNotContain(NestedQuestionId, deniedQuestionIdExecution.RootElement.GetRawText());

        using var resultIdsExecution = await ExecuteGraphQlAsync(
            client,
            "query { refTest { wrongQuestionIds wrongAnswerIds selectedAnswerIds } }",
            TestContext.Current.CancellationToken,
            Permissions.RefTests.ViewDetail);
        Assert.Empty(GraphQlErrors(resultIdsExecution));
        var result = resultIdsExecution.RootElement.GetProperty("data").GetProperty("refTest");
        Assert.Equal(ResultQuestionId, result.GetProperty("wrongQuestionIds")[0].GetString());
        Assert.Equal(ResultAnswerId, result.GetProperty("wrongAnswerIds")[0].GetString());
        Assert.Equal(SelectedAnswerId, result.GetProperty("selectedAnswerIds")[0].GetString());

        using var allowedQuestionsExecution = await ExecuteGraphQlAsync(
            client,
            "query { refTest { questions { id } } }",
            TestContext.Current.CancellationToken,
            Permissions.RefTests.ViewDetail,
            Permissions.RefTests.ViewDetailQuestions);
        Assert.Empty(GraphQlErrors(allowedQuestionsExecution));
        Assert.Equal(
            NestedQuestionId,
            allowedQuestionsExecution.RootElement.GetProperty("data")
                .GetProperty("refTest").GetProperty("questions")[0].GetProperty("id").GetString());

        using var questionQueryExecution = await ExecuteGraphQlAsync(
            client,
            "query { question { id } }",
            TestContext.Current.CancellationToken,
            Permissions.Questions.View);
        Assert.Empty(GraphQlErrors(questionQueryExecution));
        Assert.Equal(
            NestedQuestionId,
            questionQueryExecution.RootElement.GetProperty("data")
                .GetProperty("question").GetProperty("id").GetString());
    }

    private static async Task<WebApplication> StartTestServerAsync(Action<IServiceCollection> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTaskBasedAuthorization();
        builder.Services.AddSingleton(FeatureCreationTests.Access());
        configure(builder.Services);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.TryGetValue("X-Permissions", out var permissions))
            {
                var claims = permissions.Select(permission => new Claim("permissions", permission!));
                claims = context.Request.Headers.TryGetValue("X-Test-Subject", out var actor)
                    ? claims.Append(new Claim("sub", actor.ToString())).Append(new Claim("name", actor.ToString()))
                    : claims.Append(new Claim("sub", "synthetic-staff-subject"));
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            }
            await next();
        });
        app.MapGraphQL();
        await app.StartAsync();
        return app;
    }

    internal static Task<WebApplication> StartApiTestServerAsync(
        SqliteTestDatabase database, params IInterceptor[] interceptors) =>
        StartApiTestServerAsync(new TestDbContextFactory(database, interceptors));

    internal static Task<WebApplication> StartApiTestServerAsync(
        IDbContextFactory<RefTestManagementContext> factory, Action<IServiceCollection>? configure = null) =>
        StartTestServerAsync(services =>
        {
            services.AddSingleton(factory);
            configure?.Invoke(services);
            AddApiGraphQl(services);
        });

    private static ServiceProvider BuildSchemaProvider()
    {
        var services = new ServiceCollection();
        services
            .AddGraphQLServer()
            .AddQueryType<SchemaQuery>()
            .AddType<RefTestType>()
            .AddType<QuestionType>()
            .AddType<AnswerType>()
            .AddType<ParticipantRefTestType>()
            .AddType<ParticipantQuestionType>()
            .AddType<ParticipantAnswerType>()
            .AddDefaultNodeIdSerializer(useUrlSafeBase64: true)
            .AddGlobalObjectIdentification(false)
            .AddAuthorization();

        services.AddAuthorization();
        return services.BuildServiceProvider();
    }

    private static Task<WebApplication> BuildQuestionAuthorizationTestServer(
        IIhfRulesQuestionsService questionsService)
    {
        return StartTestServerAsync(services =>
        {
            services.AddSingleton(questionsService);
            services
                .AddGraphQLServer()
                .AddQueryType<QuestionAuthorizationSchemaQuery>()
                .AddType<RefTestType>()
                .AddType<QuestionType>()
                .AddType<AnswerType>()
                .AddDefaultNodeIdSerializer(useUrlSafeBase64: true)
                .AddGlobalObjectIdentification(false)
                .AddAuthorization();
        });
    }

    internal static ServiceProvider BuildApiSchemaProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        AddApiGraphQl(services);
        return services.BuildServiceProvider();
    }

    internal static void AddApiGraphQl(IServiceCollection services) =>
        services
            .AddGraphQLServer()
            .AddQueryType()
            .AddMutationType()
            .AddSubscriptionType()
            .AddApiTypes()
            .AddQueryConventions()
            .AddMutationConventions()
            .AddInMemorySubscriptions()
            .RegisterDbContextFactory<RefTestManagementContext>()
            .AddProjections()
            .AddFiltering()
            .AddSorting()
            .AddCacheControl()
            .AddDefaultNodeIdSerializer(useUrlSafeBase64: true)
            .AddGlobalObjectIdentification(false)
            .AddAuthorization();

    internal static Task<JsonDocument> ExecuteGraphQlAsync(
        HttpClient client,
        string query,
        CancellationToken cancellationToken,
        params string[] permissions) =>
        ExecuteGraphQlWithVariablesAsync(client, query, null, cancellationToken, permissions);

    internal static async Task<JsonDocument> ExecuteGraphQlWithVariablesAsync(
        HttpClient client,
        string query,
        object? variables,
        CancellationToken cancellationToken,
        params string[] permissions)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { query, variables }),
                Encoding.UTF8,
                "application/json")
        };
        if (permissions.Length > 0)
            request.Headers.Add("X-Permissions", permissions);

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
    }

    internal static JsonElement[] GraphQlErrors(JsonDocument result) =>
        result.RootElement.TryGetProperty("errors", out var errors)
            ? [.. errors.EnumerateArray()]
            : [];

    private static string[] AnonymousFields(IComplexTypeDefinition type) =>
        [.. type.Fields
            .Where(field => !field.IsIntrospectionField)
            .Where(field => !field.Directives.Any(directive =>
                directive.Definition.Name is "authorize" or "authorizeByRole"))
            .Select(field => field.Name)
            .OrderBy(name => name, StringComparer.Ordinal)];

    public sealed class SchemaQuery
    {
        public RefTestDto? RefTest => null;
        public Question? Question => null;
        public Answer? Answer => null;
    }

    public sealed class QuestionAuthorizationSchemaQuery
    {
        public RefTestDto RefTest => new()
        {
            Id = Guid.Empty,
            FirstName = "Test",
            LastName = "User",
            FullName = "Test User",
            Email = "test@example.org",
            QuestionIds = [NestedQuestionId],
            WrongQuestionIds = [ResultQuestionId],
            WrongAnswerIds = [ResultAnswerId],
            SelectedAnswerIds = [SelectedAnswerId]
        };

        public Question Question => new(
            NestedQuestionId,
            new Dictionary<string, string>(),
            []);
    }

    private sealed class TestDbContextFactory(SqliteTestDatabase database, IInterceptor[] interceptors)
        : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => database.CreateContext(interceptors);
    }

    public class QuestionAuthorizationQuestionsService : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync)
                ? Task.FromResult<List<Question>>(
                    [new Question(NestedQuestionId, new Dictionary<string, string>(), [])])
                : throw new NotSupportedException($"Unexpected {targetMethod?.Name} call.");
    }
}
