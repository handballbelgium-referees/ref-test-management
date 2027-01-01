using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Resolvers;
using Microsoft.AspNetCore.Authorization;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Types;

/// <summary>
/// GraphQL type extension for RefTest to add resolved fields
/// </summary>
public class RefTestType : ObjectType<RefTestDto>
{
    /// <summary>Individual and consolidated exam results require the same detail access.</summary>
    internal static readonly string ViewDetailsPolicy = TaskAuthorizationPolicyProvider.AnyOf(
        Permissions.RefTests.ViewDetail,
        Permissions.RefTests.ViewDetailQuestions);

    protected override void Configure(IObjectTypeDescriptor<RefTestDto> descriptor)
    {
        descriptor.Name(nameof(RefTest));
        descriptor.Description("RefTest");

        descriptor.BindFieldsExplicitly();
        
        descriptor.ImplementsNode()
            .IdField(x => x.Id)
            .ResolveNode((ctx, id) => ctx.DataLoader<RefTestByIdDataLoader>().LoadAsync(id, ctx.RequestAborted))
            .Description("The RefTest id");
        // The schedule resolver needs both keys even when a projected list requests only times.
        descriptor.Field(x => x.Id).IsProjected(true);
        descriptor.Field(x => x.Version).IsProjected(true).Authorize(Permissions.RefTests.ViewDetail);

        var viewRefTests = TaskAuthorizationPolicyProvider.AnyOf(
            Permissions.RefTests.ViewList,
            Permissions.RefTests.ViewDetail);
        var viewDetails = ViewDetailsPolicy;

        descriptor.Field(x => x.Title)
            .Description("Title of the RefTest")
            .Authorize(viewRefTests);

        descriptor.Field(x => x.FirstName)
            .Description("First name of the user who started the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.LastName)
            .Description("Last name of the user who started the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.FullName)
            .Name("name")
            .Description("Name of the user who started the RefTest (e.g., )")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.Email)
            .Description("Email of the user who started the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.CanEditParticipantDetails)
            .Description("Whether the identity can be edited on this individual RefTest.")
            .Authorize(Permissions.RefTests.ViewDetail)
            .Authorize(Permissions.RefTests.UpdateDetails);
        descriptor.Field(x => x.RecipientCorrectionOutcome)
            .Description("Outcome of this details update only. A queued invitation does not confirm delivery.")
            .Authorize(Permissions.RefTests.ViewDetail)
            .Authorize(Permissions.RefTests.UpdateDetails);
        descriptor.Field(x => x.InvitationSent)
            .Description("Indication of invitation was sent")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.SendInvitationsAutomatically)
            .Description("Indication of whether invitations are sent automatically")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.MaxTimeInMinutes)
            .Description("Maximum time in minutes for the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.NumberOfQuestions)
            .Description("Number of questions in the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.CreatedAt)
            .Description("Creation date and time of the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.StartedAt)
            .Description("Start date and time of the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.CompletedAt)
            .Description("Completion date and time of the RefTest")
            .Authorize(viewRefTests);
        descriptor.Field("scoringPolicy")
            .Authorize(viewDetails)
            .Resolve(async (ctx, ct) => (await ReadScoringAsync(ctx, ct))?.Policy);
        descriptor.Field("scoringOutcome")
            .Authorize(viewDetails)
            .Resolve(async (ctx, ct) => (await ReadScoringAsync(ctx, ct))?.Outcome);
        descriptor.Field("publication")
            .Description("Frozen settings and releases for this detail view. Grouped attempts require session access.")
            .Authorize(TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.ViewDetail))
            .Resolve(async (ctx, ct) => await ReadPublicationAsync(ctx, ct));
        descriptor.Field(x => x.Percentage)
            .Description("Percentage of available points earned")
            .Authorize(viewDetails);
        descriptor.Field(x => x.QuestionScore)
            .Description("Score based on fully correct questions")
            .Authorize(viewDetails);
        descriptor.Field(x => x.AnswerScore)
            .Description("Score based on individual answers")
            .Authorize(viewDetails);
        descriptor.Field(x => x.QuestionTotal)
            .Description("Total possible question score")
            .Authorize(viewDetails);
        descriptor.Field(x => x.AnswerTotal)
            .Description("Total possible answer score")
            .Authorize(viewDetails);
        descriptor.Field(x => x.WrongQuestionIds)
            .Description("List of question IDs that were answered incorrectly")
            .Authorize(viewDetails)
            .Use(RedactReviewIds);
        descriptor.Field(x => x.WrongAnswerIds)
            .Description("List of answer IDs that were answered incorrectly")
            .Authorize(viewDetails)
            .Use(RedactReviewIds);
        descriptor.Field(x => x.ResultsSent)
            .Description("Indication of results were sent")
            .Authorize(viewDetails);
        descriptor.Field(x => x.SendResultsAutomatically)
            .Description("Indication of whether results are sent automatically")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.Status)
            .Description(
                "Status of the RefTest (e.g., InProgress, Completed, Expired). Expired tests are automatically processed by a background service.")
            .Authorize(viewRefTests);
        descriptor.Field(x => x.CurrentQuestionIndex)
            .Description("Index of the current question")
            .Authorize(viewDetails);
        descriptor.Field(x => x.SelectedAnswerIds)
            .Description("List of selected answer IDs")
            .Authorize(viewDetails)
            .Use(RedactReviewIds);
        descriptor.Field("questions")
            .Description("Questions for this RefTest")
            .Authorize(Permissions.RefTests.ViewDetailQuestions)
            .Argument("includeNumber", x => x.Type<BooleanType>().DefaultValue(false))
            .Argument("includeIsCorrect", x => x.Type<BooleanType>().DefaultValue(false))
            .Argument("randomAnswerOrder", x => x.Type<BooleanType>().DefaultValue(true))
            .Resolve(async (ctx, ct) =>
            {
                var ids = ctx.Parent<RefTestDto>().QuestionIds;
                // Empty selections do not reach the protected batch loader.
                if (ids.Count == 0)
                    await MutationErrorHandling.RequireFeaturesAsync(ctx.Services.GetService<FeatureAccess>(), 1,
                        ct, SettingId.FeatureStaffQuestionReview);
                return await GetQuestions(ids, ctx.DataLoader<QuestionByKeyDataLoader>(),
                    ctx.ArgumentValue<bool>("includeNumber"), ctx.ArgumentValue<bool>("includeIsCorrect"),
                    ctx.ArgumentValue<bool>("randomAnswerOrder"), ct);
            });
        descriptor.Field(x => x.Language)
            .Description("Language where the RefTest was taken")
            .Authorize(viewDetails);
        descriptor.Field(x => x.RejectionReason)
            .Description("Reason why the RefTest was rejected during approval review")
            .Authorize(viewDetails);
        descriptor.Field(x => x.ScheduledAt)
            .Description("Legacy nullable opening field retained for existing filters and sorting.")
            .Authorize(viewRefTests);
        descriptor.Field("schedule")
            .Description("Effective invitation and start window for this attempt.")
            .Authorize(viewRefTests)
            .Resolve(async (ctx, ct) =>
            {
                var row = await ReadScheduleAsync(ctx, ct);
                var validity = ctx.Services.GetService<RefTestExpirationConfiguration>() ?? new();
                return row == null ? null : StaffScheduleDto.From(row.Schedule, validity.ExpirationIfNotStarted);
            });
        descriptor.Field("canReschedule")
            .Description("Whether this attempt can be rescheduled individually in its current state.")
            .Authorize(Permissions.RefTests.ViewDetail)
            .Authorize(Permissions.RefTests.Reschedule)
            .Resolve(async (ctx, ct) =>
            {
                var row = await ReadScheduleAsync(ctx, ct);
                return row is { IndividualScope: true } && RefTestSchedulePolicy.IsEligible(row.Status);
            });
        descriptor.Field(x => x.IsAnonymized)
            .Description("Indication of whether the RefTest has been anonymized (privacy erasure/consent withdrawal)")
            .Authorize(viewDetails);
        descriptor.Field(x => x.AnonymizedAt)
            .Description("Date/time when the RefTest was anonymized (privacy erasure/consent withdrawal)")
            .Authorize(viewDetails);
    }

    // Keep the existing non-null result list contract and avoid modifying a shared parent DTO.
    // This also covers node queries and mutation return values independently of their source.
    private static FieldDelegate RedactReviewIds(FieldDelegate next) => async context =>
    {
        await next(context);
        if (context.Result is null) return;
        var review = await context.DataLoader<StaffFeatureByIdDataLoader>()
            .LoadAsync(SettingId.FeatureStaffQuestionReview, context.RequestAborted);
        if (review is not { ErrorCode: null }) context.Result = Array.Empty<string>();
    };

    private static async Task<StaffRefTestPublicationDto?> ReadPublicationAsync(IResolverContext context, CancellationToken ct)
    {
        var parent = context.Parent<RefTestDto>();
        if (parent.PublicationInSession is not { } grouped)
            return null;
        if (grouped)
        {
            // Check both cached and current grants before dispatching the protected projection.
            var user = context.Services.GetService<IHttpContextAccessor>()?.HttpContext?.User;
            var authorization = context.Service<IAuthorizationService>();
            if (user is null || !(await authorization.AuthorizeAsync(user, null,
                    TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.ViewExamSession))).Succeeded ||
                !(await authorization.AuthorizeAsync(user, null,
                    TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.ViewList))).Succeeded)
                throw new GraphQLException(ErrorBuilder.New().SetCode("AUTH_NOT_AUTHORIZED").SetPath(context.Path)
                    .SetExtension("scope", "SESSION_PUBLICATION")
                    .SetMessage("You do not have permission to view this sitting.").Build());
        }

        var row = await context.DataLoader<StaffPublicationByIdDataLoader>().LoadAsync(parent.Id, ct);
        if (row is null)
            return null;
        if (row.Version != parent.Version || row.SessionId.HasValue != grouped)
            throw new GraphQLException(ErrorBuilder.New().SetCode("REFTEST_PUBLICATION_STALE")
                .SetMessage("The RefTest changed. Refresh its publication details.").Build());
        return StaffRefTestPublicationDto.From(row, context.Service<TimeProvider>().GetUtcNow().UtcDateTime);
    }

    private static async Task<StaffScoringRead?> ReadScoringAsync(IResolverContext context, CancellationToken ct)
    {
        var parent = context.Parent<RefTestDto>();
        var row = await context.DataLoader<StaffScoringByIdDataLoader>().LoadAsync(parent.Id, ct);
        if (row != null && row.Version != parent.Version)
            throw new GraphQLException(ErrorBuilder.New().SetCode("REFTEST_SCORING_STALE")
                .SetMessage("The RefTest changed. Refresh its results.").Build());
        return row;
    }

    private static async Task<StaffScheduleRead?> ReadScheduleAsync(IResolverContext context, CancellationToken ct)
    {
        var parent = context.Parent<RefTestDto>();
        var row = await context.DataLoader<StaffScheduleByIdDataLoader>().LoadAsync(parent.Id, ct);
        if (row != null && row.Version != parent.Version)
            throw new GraphQLException(ErrorBuilder.New()
                .SetCode("REFTEST_SCHEDULE_CONFLICT")
                .SetMessage("The RefTest changed. Refresh before reviewing its schedule.")
                .Build());
        return row;
    }

    /// <summary>
    /// Get questions for this RefTest, in the RefTest's own question order. Questions the
    /// question bank no longer returns are skipped.
    /// </summary>
    internal static async Task<List<Question>> GetQuestions(
        IReadOnlyList<string> questionIds,
        QuestionByKeyDataLoader questions,
        bool includeNumber,
        bool includeIsCorrect,
        bool randomAnswerOrder,
        CancellationToken cancellationToken)
    {
        var loaded = await questions.LoadAsync(
            [.. questionIds.Select(id => new QuestionKey(id, includeNumber, includeIsCorrect, randomAnswerOrder))],
            cancellationToken);
        return [.. loaded.OfType<Question>()];
    }
}
