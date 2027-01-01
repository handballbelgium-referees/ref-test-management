using System.ComponentModel.DataAnnotations;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Creation;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using static Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ExamSessions.ExamSessionInputValidation;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ExamSessions;

/// <summary>A reviewed place identified by an opaque client row key, never by its mailbox.</summary>
public sealed record ExamSessionRowInput(Guid RowKey, string FirstName, string LastName, string Email);

/// <summary>Re-entered details can only verify an existing failed entry.</summary>
public sealed record ExamSessionRetryRowInput(
    Guid EntryId, long ExpectedVersion, string FirstName, string LastName, string Email);

public sealed record CreateExamSessionInput(
    Guid RequestId, string Name, Title Title, int NumberOfQuestions, int MaxTimeInMinutes,
    ExamQuestionSelection Selection, List<ExamSessionRowInput> Rows,
    List<string>? SpecificQuestionNumbers = null,
    bool SendAutomatedInvitations = false, bool SendAutomatedResults = false, DateTime? ScheduledAt = null,
    RefTestScheduleInput? Schedule = null,
    ExpectedScoringDefaultsInput? ExpectedScoringDefaults = null,
    RefTestScoringInput? ScoringOverride = null,
    ExpectedPublicationDefaultsInput? ExpectedPublicationDefaults = null,
    RefTestPublicationInput? PublicationOverride = null,
    string? ExpectedCreationMarker = null,
    GroupRosterInput? GroupRoster = null)
{
    internal CreateExamSessionCommand ToCommand()
    {
        var numbers = SpecificQuestionNumbers ?? [];
        if (!ValidText(Name) || Title.Id == Guid.Empty ||
            (Title.Id.HasValue ? Title.Name != null : !ValidText(Title.Name)) ||
            NumberOfQuestions is < 1 or > RefTestCreationMutations.MaxBatchSize || MaxTimeInMinutes <= 0 ||
            numbers.Count != (Selection == ExamQuestionSelection.Fixed ? NumberOfQuestions : 0) ||
            numbers.Any(number => !ValidText(number)))
            throw Invalid();

        var normalized = numbers.Select(number => number.Trim()).ToArray();
        if (normalized.Distinct(StringComparer.Ordinal).Count() != normalized.Length)
            throw Invalid();

        var setup = new ExamSessionSetup(Name.Trim(), Title.Id, Title.Name?.Trim(), NumberOfQuestions,
            MaxTimeInMinutes, Selection, normalized, SendAutomatedInvitations, SendAutomatedResults, ScheduledAt,
            Schedule?.ToRequest(), new ScoringReview(ExpectedScoringDefaults?.ToRules(), ScoringOverride?.ToRules()),
            RefTestPublicationInput.ToReview(ExpectedPublicationDefaults, PublicationOverride), ExpectedCreationMarker);
        return new CreateExamSessionCommand(RequestId, setup, ReviewedRows(RequestId, Rows), GroupRoster?.ToSelection());
    }
}

public sealed record AddExamSessionEntriesInput(
    Guid SessionId, long ExpectedVersion, Guid RequestId, List<ExamSessionRowInput> Rows)
{
    internal AddExamSessionEntriesCommand ToCommand()
    {
        if (SessionId == Guid.Empty || ExpectedVersion < 1)
            throw Invalid();
        return new AddExamSessionEntriesCommand(SessionId, RequestId, ExpectedVersion, ReviewedRows(RequestId, Rows));
    }
}

public sealed record RetryExamSessionEntriesInput(
    Guid SessionId, Guid RequestId, List<ExamSessionRetryRowInput> Rows)
{
    internal RetryExamSessionEntriesCommand ToCommand()
    {
        if (SessionId == Guid.Empty)
            throw Invalid();
        ValidateKeys(RequestId, Rows, row => row.EntryId);
        if (Rows.Any(row => row.ExpectedVersion < 1))
            throw Invalid();
        return new RetryExamSessionEntriesCommand(SessionId, RequestId,
            [.. Rows.Select(row => new ExamSessionRetryRow(row.EntryId, row.ExpectedVersion,
                Participant(row.FirstName, row.LastName, row.Email)))]);
    }
}

internal static class ExamSessionInputValidation
{
    internal static ExamSessionSubmissionException Invalid() => new(ExamSessionSubmissionError.Invalid);

    internal static bool ValidText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 256 && !value.Any(char.IsControl);

    internal static RefTestParticipant Participant(string firstName, string lastName, string email)
    {
        if (!ValidText(firstName) || !ValidText(lastName) || !ValidText(email) ||
            !new EmailAddressAttribute().IsValid(email.Trim()))
            throw Invalid();
        return new RefTestParticipant(firstName.Trim(), lastName.Trim(), email.Trim());
    }

    internal static ExamSessionRow[] ReviewedRows(Guid requestId, List<ExamSessionRowInput> rows)
    {
        ValidateKeys(requestId, rows, row => row.RowKey);
        return [.. rows.Select(row => new ExamSessionRow(row.RowKey,
            Participant(row.FirstName, row.LastName, row.Email)))];
    }

    internal static void ValidateKeys<T>(Guid requestId, List<T> rows, Func<T, Guid> key)
    {
        if (requestId == Guid.Empty || rows.Count is < 1 or > RefTestCreationMutations.MaxBatchSize)
            throw Invalid();
        var keys = rows.Select(key).ToHashSet();
        if (keys.Contains(Guid.Empty) || keys.Count != rows.Count)
            throw Invalid();
    }
}
