using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

public sealed record RefTestDetailsUpdatedEvent(
    string OldFirstName,
    string NewFirstName,
    string OldLastName,
    string NewLastName,
    string OldEmail,
    string NewEmail) : DomainEventBase
{
    public override string ActionName => "RefTestDetailsUpdated";

    public override object? GetChanges()
    {
        var changes = new Dictionary<string, object?>();
        if (OldFirstName != NewFirstName)
            changes["firstName"] = new { old = OldFirstName, @new = NewFirstName };
        if (OldLastName != NewLastName)
            changes["lastName"] = new { old = OldLastName, @new = NewLastName };
        if (OldEmail != NewEmail)
            changes["email"] = new { old = OldEmail, @new = NewEmail };

        return changes.Count == 0 ? null : changes;
    }
}

public sealed record RefTestConfigurationUpdatedEvent(
    Guid OldTitleId,
    Guid NewTitleId,
    int OldNumberOfQuestions,
    int NewNumberOfQuestions,
    int OldMaxTimeInMinutes,
    int NewMaxTimeInMinutes,
    int OldQuestionPoolCount,
    int NewQuestionPoolCount) : DomainEventBase, IDomainEventWithResolution
{
    public override string ActionName => "RefTestConfigurationUpdated";

    public override object? GetChanges() => GetChanges(static (_, _) => null);

    public object? GetChanges(Func<string, Guid, string?> entityResolver) => new
    {
        title = OldTitleId != NewTitleId
            ? new { old = entityResolver("RefTestTitle", OldTitleId), @new = entityResolver("RefTestTitle", NewTitleId) }
            : (object?)null,
        numberOfQuestions = OldNumberOfQuestions != NewNumberOfQuestions
            ? new { old = OldNumberOfQuestions, @new = NewNumberOfQuestions }
            : (object?)null,
        maxTimeInMinutes = OldMaxTimeInMinutes != NewMaxTimeInMinutes
            ? new { old = OldMaxTimeInMinutes, @new = NewMaxTimeInMinutes }
            : (object?)null,
        questionPoolCount = OldQuestionPoolCount != NewQuestionPoolCount
            ? new { old = OldQuestionPoolCount, @new = NewQuestionPoolCount }
            : (object?)null
    };
}

public sealed record RefTestNotificationSettingsUpdatedEvent(
    bool? OldSendInvitationsAutomatically,
    bool? NewSendInvitationsAutomatically,
    bool? OldSendResultsAutomatically,
    bool? NewSendResultsAutomatically) : DomainEventBase
{
    public override string ActionName => "RefTestNotificationSettingsUpdated";

    public override object? GetChanges() => new
    {
        sendInvitationsAutomatically = OldSendInvitationsAutomatically != NewSendInvitationsAutomatically
            ? new { old = OldSendInvitationsAutomatically, @new = NewSendInvitationsAutomatically }
            : (object?)null,
        sendResultsAutomatically = OldSendResultsAutomatically != NewSendResultsAutomatically
            ? new { old = OldSendResultsAutomatically, @new = NewSendResultsAutomatically }
            : (object?)null
    };
}

/// <summary>Only timing and delivery settings belong in the change payload. The audit stream records the actor.</summary>
public sealed record RefTestScheduleChangedEvent(
    RefTestSchedule Previous, RefTestSchedule Current, long Revision, bool IsOverride = false,
    LegacySchedule? Legacy = null) : DomainEventBase
{
    public override string ActionName => "RefTestScheduleChanged";
    public override object GetChanges() => new { old = (object?)Legacy ?? Previous, @new = Current, Revision, IsOverride };
}

public sealed record RefTestTimeExtendedEvent(
    int AdditionalMinutes,
    int OldMaxTimeInMinutes,
    int NewMaxTimeInMinutes) : DomainEventBase
{
    public override string ActionName => "RefTestTimeExtended";

    public override object? GetChanges() => new
    {
        additionalMinutes = AdditionalMinutes,
        maxTimeInMinutes = new { old = OldMaxTimeInMinutes, @new = NewMaxTimeInMinutes }
    };
}

public sealed record RefTestSoftResetEvent(bool TokenRegenerated) : DomainEventBase
{
    public override string ActionName => "RefTestSoftReset";
    public override object? GetChanges() => new { tokenRegenerated = TokenRegenerated };
}

public sealed record ScoringPolicyAdoptedEvent(ScoringPolicy Policy) : DomainEventBase
{
    public override string ActionName => "ScoringPolicyAdopted";
    public override object GetChanges() => Policy;
}
