using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

public sealed class ResultWithheldException() : Exception("Publish the result before requesting delivery.");

/// <summary>Delivery observes the committed release and can never advance it.</summary>
public static class ResultDeliveryPolicy
{
    /// <summary>A partial draw cannot safely be turned into a permanent answer-key attachment.</summary>
    public static bool CompleteReview(RefTest attempt, List<Question> bank)
    {
        if (bank.Count != attempt.NumberOfQuestions || bank.Count != attempt.QuestionIds.Count)
            return false;
        var draw = attempt.QuestionIds.ToHashSet(StringComparer.Ordinal);
        var answers = new HashSet<string>(StringComparer.Ordinal);
        static bool Missing(IDictionary<string, string>? phrases) =>
            phrases == null || phrases.Values.All(string.IsNullOrWhiteSpace);
        foreach (var question in bank)
        {
            if (question == null || string.IsNullOrWhiteSpace(question.Id) || !draw.Remove(question.Id) ||
                Missing(question.Phrase) || question.Answers is not { Count: > 0 } ||
                question.Answers.Any(a => a == null || string.IsNullOrWhiteSpace(a.Id) ||
                    Missing(a.Phrase) || !answers.Add(a.Id)) || !question.Answers.Any(a => a.IsCorrect))
                return false;
        }
        return draw.Count == 0 && attempt.SelectedAnswerIds.All(answers.Contains) &&
            bank.Sum(q => q.Answers.Count(a => a.IsCorrect)) == attempt.AnswerTotal;
    }

    public static PublicationContent Visible(RefTest attempt, long? cycle, bool closed, DateTime nowUtc) =>
        PublicationDecision.ReadContent(attempt.PublicationPolicy, attempt.PublicationState,
            attempt.PublicationKey.GetValueOrDefault(),
            attempt.Status == RefTestStatus.Completed && !attempt.IsAnonymized &&
            attempt.PrivacyNoticeAcceptedAt.HasValue && attempt.ExamSessionEntryId.HasValue == cycle.HasValue,
            cycle, closed, nowUtc);

    public static async Task StageAsync(RefTest attempt, IRefTestUnitOfWork work, DateTime now,
        Guid? requestId, CancellationToken ct, int? delayMinutes = null)
    {
        var session = await work.GetPublicationSessionAsync(attempt, ct);
        var content = Visible(attempt, session?.PublicationCycle, session?.PublicationClosedAtUtc <= now, now);
        var automatic = requestId == null;
        if (content == PublicationContent.None || attempt.PublicationKey is not { } key)
        {
            if (automatic)
                return;
            throw new ResultWithheldException();
        }

        if (automatic && (!attempt.SendResultsAutomatically || attempt.PublicationNeedsReview ||
            attempt.ReviewPublicationTrigger == PublicationTrigger.Adoption))
            return;

        var deliveries = await work.GetResultDeliveriesAsync(key, ct);
        if (!automatic)
        {
            // A transport retry of an explicit send must never grow into a wider disclosure.
            if (deliveries.Any(d => d.RequestId == requestId))
                return;
            await work.StageResultDeliveryAsync(new(attempt.Id, key, content, now, now, requestId), ct);
            return;
        }

        if (deliveries.Any(d => d.Content >= content &&
            d.Status is ResultDeliveryStatus.Accepted or ResultDeliveryStatus.InFlight or ResultDeliveryStatus.Reconciliation))
            return;

        var current = deliveries.SingleOrDefault(d => d.IsAutomatic && d.Content == content);
        if (current != null)
        {
            if (current.Status == ResultDeliveryStatus.Queued && work is IResultDeliveryTiming queue &&
                !await queue.IsScheduledAsync(current, ct))
                current.Cancel(now);
            if (current.Status == ResultDeliveryStatus.Canceled)
            {
                current.Reactivate(now);
                await work.StageResultDeliveryAsync(current, ct);
            }
            return;
        }

        var released = content == PublicationContent.Score ? attempt.ScorePublishedAtUtc : attempt.ReviewPublishedAtUtc;
        var delay = delayMinutes ?? (work is IResultDeliveryTiming timing ? await timing.GetDelayMinutesAsync(ct) : 0);
        var due = released!.Value.AddMinutes(delay);
        if (content == PublicationContent.FullReview)
            due = Combine(deliveries, due, released.Value, now);
        await work.StageResultDeliveryAsync(new(attempt.Id, key, content, now, due), ct);
    }

    /// <summary>A full message absorbs a queued score without restarting its delay.</summary>
    internal static DateTime Combine(IReadOnlyList<ResultDeliveryIntent> deliveries, DateTime due,
        DateTime released, DateTime now)
    {
        var score = deliveries.SingleOrDefault(d => d.IsAutomatic && d.Content == PublicationContent.Score);
        if (score is not { Status: ResultDeliveryStatus.Queued })
            return due;

        score.Supersede(now);
        return score.DueAtUtc > released ? score.DueAtUtc : released;
    }
}
