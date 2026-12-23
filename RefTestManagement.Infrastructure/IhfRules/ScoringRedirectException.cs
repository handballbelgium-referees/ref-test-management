namespace Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;

/// <summary>A configuration error. Never persist the bank URL or Location header.</summary>
public sealed class ScoringRedirectException()
    : Exception("The question bank redirected scoring. Verify its canonical endpoint before recovery.");
