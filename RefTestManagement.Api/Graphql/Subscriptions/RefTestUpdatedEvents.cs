using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;

/// <summary>
/// Base interface for all RefTest events (enables union type in GraphQL)
/// </summary>
[UnionType("RefTestEvent")]
public interface IRefTestEvent
{
    Guid Id { get; }
}

/// <summary>Refresh the attempt through its authorized read model.</summary>
[ObjectType]
public record RefTestRescheduled([property: ID<RefTestDto>] Guid Id) : IRefTestEvent;

/// <summary>Session IDs are ordinary UUIDs, distinct from encoded RefTest node IDs.</summary>
[ObjectType]
public record ExamSessionRescheduled(
    [property: Authorize(Policy = Permissions.RefTests.ViewExamSession)] Guid SessionId) : IRefTestEvent
{
    Guid IRefTestEvent.Id => SessionId;
}

/// <summary>Reload the authorized attempt after a publication change.</summary>
[ObjectType]
public sealed record RefTestPublicationChanged(
    [property: ID<RefTestDto>, Authorize(Policy = Permissions.RefTests.ViewDetail)] Guid Id) : IRefTestEvent;

/// <summary>Keep the membership of a published sitting off the list topic.</summary>
[ObjectType]
public sealed record ExamSessionPublicationChanged(
    [property: Authorize(Policy = Permissions.RefTests.ViewDetail)]
    [property: Authorize(Policy = Permissions.RefTests.ViewExamSession)] Guid SessionId) : IRefTestEvent
{
    Guid IRefTestEvent.Id => SessionId;
}

internal sealed record SessionAttemptPublicationChanged(Guid Id);
internal sealed record RefTestCompletionSummary(Guid Id, RefTestStatus Status, DateTime CompletedAt);

internal static class ResultSubscriptionPolicies
{
    // Attribute equivalent of RefTestType.ViewDetailsPolicy.
    internal const string ViewDetails = "anyof:" + Permissions.RefTests.ViewDetail + "|" +
        Permissions.RefTests.ViewDetailQuestions;
}

[ObjectType]
public record RefTestInvitationSent([property: ID<RefTestDto>] Guid Id, DateTime SentAt) : IRefTestEvent;

[ObjectType]
public record RefTestResultSent(
    [property: ID<RefTestDto>] Guid Id,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] DateTime SentAt) : IRefTestEvent;

[ObjectType]
public record RefTestStarted([property: ID<RefTestDto>] Guid Id, RefTestStatus Status, DateTime StartedAt) : IRefTestEvent;

[ObjectType]
public record RefTestCompleted(
    [property: ID<RefTestDto>] Guid Id,
    RefTestStatus Status,
    DateTime CompletedAt,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] int? QuestionScore,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] int? QuestionTotal,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] int? AnswerScore,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] int? AnswerTotal,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] double? Percentage,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] string? Language,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] IReadOnlyList<string>? SelectedAnswerIds) : IRefTestEvent;

[ObjectType]
public record RefTestExpired([property: ID<RefTestDto>] Guid Id, RefTestStatus Status, DateTime ExpiredAt) : IRefTestEvent;

[ObjectType]
public record RefTestDeleted([property: ID<RefTestDto>] Guid Id, RefTestStatus Status) : IRefTestEvent;

[ObjectType]
public record RefTestAnonymized(
    [property: ID<RefTestDto>] Guid Id,
    RefTestStatus Status,
    string Name,
    string Email) : IRefTestEvent;

[ObjectType]
public record RefTestReset(
    [property: ID<RefTestDto>] Guid Id,
    RefTestStatus OldStatus,
    RefTestStatus Status,
    RefTestResetType ResetType,
    DateTime CreatedAt,
    bool InvitationSent) : IRefTestEvent;

[ObjectType]
public record RefTestRevived(
    [property: ID<RefTestDto>] Guid Id,
    RefTestStatus Status,
    DateTime CreatedAt,
    bool InvitationSent) : IRefTestEvent;

[ObjectType]
public record RefTestCreated(
    [property: ID<RefTestDto>] Guid Id,
    string Name,
    string Email,
    [property: ID<RefTestTitleDto>] Guid? TitleId,
    string? TitleValue,
    bool InvitationSent,
    [property: Authorize(Policy = ResultSubscriptionPolicies.ViewDetails)] bool ResultsSent,
    bool SendInvitationsAutomatically,
    bool SendResultsAutomatically,
    RefTestStatus Status,
    int NumberOfQuestions,
    int MaxTimeInMinutes,
    string FirstName,
    string LastName,
    DateTime CreatedAt,
    DateTime? ScheduledAt) : IRefTestEvent;

[ObjectType]
public record RefTestApproved(
    [property: ID<RefTestDto>] Guid Id,
    RefTestStatus OldStatus,
    RefTestStatus Status,
    DateTime ApprovedAt,
    DateTime CreatedAt) : IRefTestEvent;

[ObjectType]
public record RefTestRejected([property: ID<RefTestDto>] Guid Id, RefTestStatus Status, string Reason, DateTime RejectedAt) : IRefTestEvent;
