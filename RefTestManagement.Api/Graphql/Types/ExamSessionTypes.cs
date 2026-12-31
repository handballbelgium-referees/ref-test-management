using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Security;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Types;

// No session type implements Node. Directory and detail have distinct roots and policies.
public sealed class ExamSessionListItemType : ObjectType<ExamSessionListItemDto>
{
    protected override void Configure(IObjectTypeDescriptor<ExamSessionListItemDto> descriptor)
    {
        descriptor.Name("ExamSessionListItem").BindFieldsExplicitly();
        descriptor.Field(x => x.Id);
        descriptor.Field(x => x.Name);
        descriptor.Field(x => x.Title);
        descriptor.Field(x => x.CreatedAtUtc);
        descriptor.Field(x => x.RosterLockedAtUtc);
    }
}

public sealed class ExamSessionDirectoryType : ObjectType<ExamSessionDirectoryDto>
{
    protected override void Configure(IObjectTypeDescriptor<ExamSessionDirectoryDto> descriptor)
    {
        descriptor.Name("ExamSessionsConnection").BindFieldsExplicitly();
        descriptor.Field(x => x.Nodes);
        descriptor.Field(x => x.Edges);
        descriptor.Field(x => x.PageInfo);
        descriptor.Field(x => x.TotalCount);
    }
}

public sealed class ExamSessionType : ObjectType<ExamSessionDto>
{
    protected override void Configure(IObjectTypeDescriptor<ExamSessionDto> descriptor)
    {
        descriptor.Name("ExamSession").BindFieldsExplicitly();
        descriptor.Field(x => x.Id);
        descriptor.Field(x => x.Name);
        descriptor.Field(x => x.TitleId);
        descriptor.Field(x => x.Title);
        descriptor.Field(x => x.CreatedAtUtc);
        descriptor.Field(x => x.RosterLockedAtUtc);
        descriptor.Field(x => x.Version);
        descriptor.Field(x => x.Settings);
        descriptor.Field("publication")
            .Description("Publication status for the complete sitting, independent of roster pagination.")
            .Authorize(TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.ViewDetail))
            .Authorize(TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.ViewExamSession))
            .Authorize(TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.ViewList))
            .Resolve(async (ctx, ct) =>
            {
                var session = ctx.Parent<ExamSessionDto>();
                var read = await ctx.DataLoader<StaffSessionPublicationByIdDataLoader>().LoadAsync(session.Id, ct);
                if (read == null || read.Session.Version != session.Version ||
                    read.Session.PublicationRevision != session.PublicationRevision)
                    throw new GraphQLException(ErrorBuilder.New().SetCode("EXAM_SESSION_CHANGED")
                        .SetMessage("The session changed while loading. Refresh the session.").Build());
                var expiration = ctx.Services.GetService<RefTestExpirationConfiguration>() ?? new();
                return StaffSessionPublicationDto.From(read.Session, read.Attempts, session.Settings.Schedule.StartBeforeUtc,
                    expiration.ExpirationIfNotStarted, ctx.Service<TimeProvider>().GetUtcNow().UtcDateTime);
            });
        descriptor.Field("canReschedule")
            .Description("Whether the session defaults are still editable before the first start.")
            .Authorize(Permissions.RefTests.RescheduleExamSession)
            .Resolve(ctx => ctx.Parent<ExamSessionDto>().RosterLockedAtUtc == null);
        descriptor.Field("roster")
            .Description("A page of current entries and totals across the entire session.")
            .Type<NonNullType<ExamSessionRosterType>>()
            .Argument("first", a => a.Type<IntType>())
            .Argument("after", a => a.Type<StringType>())
            .Argument("last", a => a.Type<IntType>())
            .Argument("before", a => a.Type<StringType>())
            .Authorize(Permissions.RefTests.ViewExamSession)
            .Authorize(Permissions.RefTests.ViewList)
            .Resolve(async (ctx, ct) =>
            {
                var session = ctx.Parent<ExamSessionDto>();
                var paging = ExamSessionReads.Paging(
                    ctx.ArgumentValue<int?>("first"), ctx.ArgumentValue<string?>("after"),
                    ctx.ArgumentValue<int?>("last"), ctx.ArgumentValue<string?>("before"));
                var expiration = ctx.Services.GetService<RefTestExpirationConfiguration>() ?? new();
                var roster = await ctx.DataLoader<ExamSessionRosterByKeyDataLoader>()
                    .LoadAsync(new RosterPageKey(session.Id, session.CanViewResults, paging,
                        session.Settings.Schedule, expiration.ExpirationIfNotStarted), ct);
                if (roster?.Summary.SessionVersion is { } version && version != session.Version)
                    throw new GraphQLException(ErrorBuilder.New()
                        .SetCode("EXAM_SESSION_CHANGED")
                        .SetMessage("The session changed while loading. Refresh the session.")
                        .Build());
                return roster;
            });
    }
}

public sealed class ExamSessionSettingsType : ObjectType<ExamSessionSettingsDto>
{
    protected override void Configure(IObjectTypeDescriptor<ExamSessionSettingsDto> descriptor)
    {
        descriptor.Name("ExamSessionSettings").BindFieldsExplicitly();
        descriptor.Field(x => x.NumberOfQuestions);
        descriptor.Field(x => x.MaxTimeInMinutes);
        descriptor.Field(x => x.Selection);
        descriptor.Field(x => x.SendAutomatedInvitations);
        descriptor.Field(x => x.SendAutomatedResults);
        descriptor.Field(x => x.ScheduledAt);
        descriptor.Field(x => x.Schedule);
        descriptor.Field(x => x.ScoringPolicy)
            .Description("Rules for future entries. Historical attempts may have no recorded scoring policy.");
        descriptor.Field(x => x.SpecificQuestionNumbers).Authorize(Permissions.RefTests.ViewDetailQuestions);
        descriptor.Field(x => x.SharedQuestionIds).Authorize(Permissions.RefTests.ViewDetailQuestions);
    }
}

public sealed class ExamSessionRosterType : ObjectType<ExamSessionRosterDto>
{
    protected override void Configure(IObjectTypeDescriptor<ExamSessionRosterDto> descriptor)
    {
        descriptor.Name("ExamSessionRosterConnection").BindFieldsExplicitly();
        descriptor.Field(x => x.Nodes);
        descriptor.Field(x => x.Edges);
        descriptor.Field(x => x.PageInfo);
        descriptor.Field(x => x.TotalCount);
        descriptor.Field(x => x.Summary);
    }
}

public sealed class ExamSessionRosterEntryType : ObjectType<ExamSessionRosterEntry>
{
    protected override void Configure(IObjectTypeDescriptor<ExamSessionRosterEntry> descriptor)
    {
        descriptor.Name("ExamSessionRosterEntry").BindFieldsExplicitly();
        descriptor.Field(x => x.Id);
        descriptor.Field(x => x.Position);
        descriptor.Field(x => x.SubmittedAtUtc);
        descriptor.Field(x => x.Version);
        descriptor.Field(x => x.Excluded);
        descriptor.Field(x => x.Status);
        descriptor.Field(x => x.Failure);
        descriptor.Field(x => x.RetryExpiresAtUtc);
        descriptor.Field(x => x.RetryBlockedUntilUtc);
        descriptor.Field(x => x.RefTestId).ID("RefTest");
        descriptor.Field(x => x.InvitationSent);
        descriptor.Field(x => x.IsScheduleOverride);
        descriptor.Field("schedule").Resolve(ctx =>
        {
            var row = ctx.Parent<ExamSessionRosterEntry>();
            var expiration = ctx.Services.GetService<RefTestExpirationConfiguration>() ?? new();
            return row.Schedule == null ? null : StaffScheduleDto.From(row.Schedule, expiration.ExpirationIfNotStarted);
        });
        descriptor.Field(x => x.Name);
        descriptor.Field(x => x.Email);
        descriptor.Field(x => x.Percentage).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.ScoringOutcome).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.PassingPercentage).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.QuestionScore).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.AnswerScore).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.AnswerTotal).Authorize(RefTestType.ViewDetailsPolicy);
    }
}

public sealed class ExamSessionSummaryType : ObjectType<ExamSessionSummary>
{
    protected override void Configure(IObjectTypeDescriptor<ExamSessionSummary> descriptor)
    {
        descriptor.Name("ExamSessionSummary").BindFieldsExplicitly();
        descriptor.Field(x => x.ConfirmedCount);
        descriptor.Field(x => x.RosterCount);
        descriptor.Field(x => x.RemovedCount);
        descriptor.Field(x => x.ExcludedCount);
        descriptor.Field(x => x.UncreatedCount);
        descriptor.Field(x => x.DeliveredCount);
        descriptor.Field(x => x.PendingApproval);
        descriptor.Field(x => x.Rejected);
        descriptor.Field(x => x.Pending);
        descriptor.Field(x => x.InProgress);
        descriptor.Field(x => x.Completed);
        descriptor.Field(x => x.Expired);
        descriptor.Field(x => x.WithdrawnCount).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.AnonymizedCount).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.GradedCount).Authorize(RefTestType.ViewDetailsPolicy);
        descriptor.Field(x => x.MeanPercentage).Authorize(RefTestType.ViewDetailsPolicy);
    }
}
