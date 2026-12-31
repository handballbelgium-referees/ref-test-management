namespace Handball.Belgium.RefTestManagement.Application.Models;

public record ScoreCalculation(
    int QuestionScore,
    int AnswerScore,
    int QuestionTotal,
    int AnswerTotal,
    double Percentage,
    List<string> WrongQuestionIds,
    List<string> WrongAnswerIds);

/// <summary>Safe to surface as a retryable failure without exposing an upstream response.</summary>
public sealed class ScoringUnavailableException() : InvalidOperationException("REFTEST_SCORING_UNAVAILABLE");
