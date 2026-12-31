using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using static Handball.Belgium.RefTestManagement.Domain.RefTests.PublicationContent;
using static Handball.Belgium.RefTestManagement.Domain.RefTests.PublicationMode;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PublicationPolicyTests
{
    private static readonly DateTime Frozen = DateTime.UnixEpoch;
    private static readonly DateTime Completed = Frozen.AddHours(1);
    private static readonly DateTime Closed = Completed.AddHours(1);
    private static readonly Guid Key = Guid.NewGuid();
    private static readonly PublicationState Pending = new(Key);

    [Theory]
    [InlineData(false, Immediate, Immediate, FullReview, None)]
    [InlineData(false, Immediate, Manual, Score, None)]
    [InlineData(false, Manual, Manual, None, None)]
    [InlineData(true, Immediate, Manual, Score, None)]
    [InlineData(true, Immediate, SessionClose, Score, FullReview)]
    [InlineData(true, Manual, Manual, None, None)]
    [InlineData(true, Manual, SessionClose, None, None)]
    [InlineData(true, SessionClose, Manual, None, Score)]
    [InlineData(true, SessionClose, SessionClose, None, FullReview)]
    public void AutomaticPublicationOnlyNotifiesForNewContent(bool session, PublicationMode score,
        PublicationMode review, PublicationContent atCompletion, PublicationContent atClose)
    {
        var policy = Override(session, score, review);
        long? cycle = session ? 1 : null;
        var completed = PublicationDecision.Evaluate(policy, Pending, Key, true, cycle, false,
            PublicationAction.Automatic, Completed);
        Assert.Equal(atCompletion, completed.Notification);
        Assert.Equal(atCompletion != None, completed.Changed);
        Assert.NotNull(completed.State);
        Assert.Equal(atCompletion, completed.State.Content);

        var closed = PublicationDecision.Evaluate(policy, completed.State, Key, true, cycle, session,
            PublicationAction.Automatic, Closed);
        Assert.Equal(atClose, closed.Notification);
        Assert.Equal(atClose != None, closed.Changed);
        Assert.NotNull(closed.State);
        Assert.Equal(atClose == None ? atCompletion : atClose, closed.State.Content);
        Assert.True(closed.State.IsValidFor(Key, policy));
        if (completed.State.Score is not null)
            Assert.Equal(completed.State.Score, closed.State.Score);

        var replay = PublicationDecision.Evaluate(policy, closed.State, Key, true, cycle, session,
            PublicationAction.Automatic, Closed.AddTicks(1));
        AssertUnchanged(closed.State, replay);
    }

    [Theory]
    [InlineData(false, Immediate, SessionClose)]
    [InlineData(false, Manual, Immediate)]
    [InlineData(false, Manual, SessionClose)]
    [InlineData(false, SessionClose, Immediate)]
    [InlineData(false, SessionClose, Manual)]
    [InlineData(false, SessionClose, SessionClose)]
    [InlineData(true, Immediate, Immediate)]
    [InlineData(true, Manual, Immediate)]
    [InlineData(true, SessionClose, Immediate)]
    [InlineData(true, (PublicationMode)0, Manual)]
    [InlineData(false, Immediate, (PublicationMode)99)]
    public void InvalidPairsCannotBeFrozen(bool session, PublicationMode score, PublicationMode review)
    {
        Assert.False(new PublicationRules(score, review).IsValid(session));
        Assert.Throws<ArgumentException>(() => Override(session, score, review));
    }

    [Fact]
    public void CreationValuesCannotSupplyReleaseFactsOrUnknownMetadata()
    {
        var rules = RefTestPublicationDefaults.Rules(false);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PublicationRules>(
            """{"Score":1,"Review":2,"Released":true}"""));
        Assert.Throws<ArgumentException>(() => new PublicationPolicy(rules, false, 0, Frozen, 1));
        Assert.Throws<ArgumentException>(() => new PublicationPolicy(rules, false, PublicationOrigin.Default, Frozen, 2));
        Assert.Throws<ArgumentException>(() => new PublicationPolicy(rules, false, PublicationOrigin.Default, default, 1));
        Assert.Throws<ArgumentException>(() => new PublicationPolicy(rules, false, PublicationOrigin.Default,
            DateTime.SpecifyKind(Frozen, DateTimeKind.Unspecified), 1));
    }

    [Theory]
    [InlineData(false, Manual)]
    [InlineData(true, SessionClose)]
    public void UpgradeUsesCreationDefaultsOnlyForUnfinishedAttempts(bool session, PublicationMode review)
    {
        var created = RefTestPublicationDefaults.Freeze(session, Frozen);
        Assert.Equal(new PublicationRules(Immediate, review), created.Rules);
        Assert.Equal(PublicationOrigin.Default, created.Origin);
        Assert.Equal(Frozen, created.FrozenAtUtc);
        Assert.Equal(1, created.Revision);
        Assert.Equal(created, JsonSerializer.Deserialize<PublicationPolicy>(JsonSerializer.Serialize(created)));

        var unfinished = RefTestPublicationDefaults.Adopt(session, false, Frozen);
        Assert.Equal(created.Rules, unfinished.Rules);
        Assert.Equal(PublicationOrigin.Upgrade, unfinished.Origin);
        var adopted = RefTestPublicationDefaults.Adopt(session, true, Frozen);
        Assert.Equal(new PublicationRules(Immediate, Manual), adopted.Rules);
        Assert.Equal(PublicationOrigin.Upgrade, adopted.Origin);
        long? cycle = session ? 1 : null;
        var stamp = new PublicationStamp(Frozen, PublicationTrigger.Adoption, cycle);
        foreach (var existing in new[] { new PublicationState(Key, stamp), new PublicationState(Key, stamp, stamp) })
        {
            Assert.True(existing.IsValidFor(Key, adopted));
            Assert.Equal(existing.Content, PublicationDecision.ReadContent(adopted, existing, Key, true, cycle, false, Closed));
            Assert.False(new PublicationState(Key, stamp, stamp with { AtUtc = Closed }).IsValidFor(Key, adopted));
            Assert.False(new PublicationState(Key, stamp with { Trigger = PublicationTrigger.Completion }, stamp)
                .IsValidFor(Key, unfinished));
            Assert.False(existing.IsValidFor(Key, created));
            AssertUnchanged(existing, PublicationDecision.Evaluate(adopted, existing, Key, true, cycle,
                session, PublicationAction.Automatic, Closed));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualReviewRequiresScoreOrJointPublication(bool session)
    {
        var policy = Override(session, Manual, Manual);
        long? cycle = session ? 1 : null;
        var early = PublicationDecision.Evaluate(policy, Pending, Key, true, cycle, session, PublicationAction.Review, Closed);
        AssertUnchanged(Pending, early);
        Assert.Equal(PublicationBlock.AwaitingScore, early.Block);

        var joint = PublicationDecision.Evaluate(policy, Pending, Key, true, cycle, session, PublicationAction.Both, Closed);
        var stamp = new PublicationStamp(Closed, PublicationTrigger.Manual, cycle);
        var released = new PublicationState(Key, stamp, stamp);
        Assert.Equal(released, joint.State);
        Assert.True(joint.ScoreReleased);
        Assert.True(joint.ReviewReleased);
        Assert.Equal(PublicationBlock.None, joint.Block);
        Assert.Equal(FullReview, joint.Notification);
        var replay = PublicationDecision.Evaluate(policy, released, Key, true, cycle, session,
            PublicationAction.Both, Closed.AddTicks(1));
        AssertUnchanged(released, replay);
        Assert.Equal(PublicationBlock.AlreadyReleased, replay.Block);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutomaticReviewWaitsForBothManualScoreAndClosure(bool scoreFirst)
    {
        var policy = Override(true, Manual, SessionClose);
        var first = PublicationDecision.Evaluate(policy, Pending, Key, true, 1, !scoreFirst,
            scoreFirst ? PublicationAction.Score : PublicationAction.Automatic, Completed);
        Assert.Equal(scoreFirst ? Score : None, first.Notification);
        Assert.Equal(scoreFirst ? PublicationBlock.None : PublicationBlock.AwaitingScore, first.Block);
        Assert.Equal(scoreFirst ? Score : None, PublicationDecision.ReadContent(policy, first.State, Key, true, 1, !scoreFirst, Completed));

        var second = PublicationDecision.Evaluate(policy, first.State, Key, true, 1, true,
            scoreFirst ? PublicationAction.Automatic : PublicationAction.Score, Closed);
        Assert.Equal(FullReview, second.Notification);
        Assert.Equal(!scoreFirst, second.ScoreReleased);
        Assert.True(second.ReviewReleased);
        var score = new PublicationStamp(scoreFirst ? Completed : Closed, PublicationTrigger.Manual, 1);
        var review = new PublicationStamp(Closed, PublicationTrigger.SessionClose, 1);
        Assert.Equal(new PublicationState(Key, score, review), second.State);
        Assert.Equal(FullReview, PublicationDecision.ReadContent(policy, second.State, Key, true, 1, true, Closed));
    }

    [Fact]
    public void ManualRequestsCannotForceCloseOrPartiallyApply()
    {
        var manual = Override(true, Manual, Manual);
        var joint = PublicationDecision.Evaluate(manual, Pending, Key, true, 1, false, PublicationAction.Both, Closed);
        Assert.Equal(PublicationBlock.AwaitingClose, joint.Block);
        AssertUnchanged(Pending, joint);

        var automatic = Override(true, SessionClose, SessionClose);
        var forced = PublicationDecision.Evaluate(automatic, Pending, Key, true, 1, false, PublicationAction.Score, Closed);
        Assert.Equal(PublicationBlock.NotManual, forced.Block);
        AssertUnchanged(Pending, forced);
    }

    [Fact]
    public void ReopenedSittingPreservesPublishedHistoryAndRequiresAnotherCloseForPendingReview()
    {
        var policy = Override(true, SessionClose, Manual);
        var score = new PublicationStamp(Completed, PublicationTrigger.SessionClose, 1);
        var scored = new PublicationState(Key, score);
        var early = PublicationDecision.Evaluate(policy, scored, Key, true, 2, false, PublicationAction.Review, Closed);
        Assert.Equal(PublicationBlock.AwaitingClose, early.Block);
        AssertUnchanged(scored, early);
        var ready = PublicationDecision.Evaluate(policy, scored, Key, true, 2, true, PublicationAction.Review, Closed);
        var released = new PublicationState(Key, score, new(Closed, PublicationTrigger.Manual, 2));
        Assert.Equal(released, ready.State);
        Assert.Equal(FullReview, ready.Notification);
        Assert.Equal(None, PublicationDecision.ReadContent(policy, released, Key, true, 2, false, Closed));
        Assert.Equal(FullReview, PublicationDecision.ReadContent(policy, released, Key, true, 3, false, Closed));
        AssertUnchanged(released, PublicationDecision.Evaluate(policy, released, Key, true, 3, false,
            PublicationAction.Automatic, Closed.AddTicks(1)));
    }

    [Fact]
    public void WithdrawalAndReplacementCompletionBlockReadsAndNewDisclosures()
    {
        var policy = RefTestPublicationDefaults.Freeze(false, Frozen);
        var scored = new PublicationState(Key, new(Completed, PublicationTrigger.Completion, null));
        var replacement = Guid.NewGuid();
        Assert.Equal(None, PublicationDecision.ReadContent(policy, scored, Key, false, null, false, Closed));
        Assert.Equal(None, PublicationDecision.ReadContent(policy, scored, replacement, true, null, false, Closed));
        Assert.Equal(None, PublicationDecision.ReadContent(null, scored, Key, true, null, false, Closed));

        var inactive = PublicationDecision.Evaluate(policy, scored, Key, false, null, false, PublicationAction.Review, Closed);
        Assert.Equal(PublicationBlock.Inactive, inactive.Block);
        AssertUnchanged(scored, inactive);
        var stale = PublicationDecision.Evaluate(policy, scored, replacement, true, null, false, PublicationAction.Review, Closed);
        Assert.Equal(PublicationBlock.InvalidState, stale.Block);
        AssertUnchanged(scored, stale);
    }

    [Fact]
    public void ContradictoryReleaseFactsNeverGrantAccess()
    {
        var policy = Override(true, Manual, Manual);
        var stamp = new PublicationStamp(Completed, PublicationTrigger.Manual, 2);
        PublicationState[] invalid =
        [
            new(Key, null, stamp),
            new(Key, stamp, stamp with { AtUtc = Completed.AddTicks(-1) }),
            new(Key, stamp, stamp with { Cycle = 1 }),
            new(Key, stamp with { AtUtc = Frozen.AddTicks(-1) }),
            new(Key, stamp with { AtUtc = DateTime.SpecifyKind(Completed, DateTimeKind.Unspecified) }),
            new(Key, stamp with { Cycle = null }),
            new(Key, stamp with { Cycle = 0 }),
            new(Key, stamp with { Trigger = PublicationTrigger.Completion }),
            new(Key, stamp with { Trigger = PublicationTrigger.Adoption }),
            new(Key, stamp, stamp with { Trigger = PublicationTrigger.SessionClose }),
            new(Key, stamp, stamp with { Trigger = 0 })
        ];

        foreach (var state in invalid)
        {
            Assert.False(state.IsValidFor(Key, policy));
            Assert.Equal(None, PublicationDecision.ReadContent(policy, state, Key, true, 2, true, Closed));
            var decision = PublicationDecision.Evaluate(policy, state, Key, true, 2, true, PublicationAction.Both, Closed);
            Assert.Equal(PublicationBlock.InvalidState, decision.Block);
            AssertUnchanged(state, decision);
        }
    }

    [Fact]
    public void InvalidContextCannotReleaseAnything()
    {
        var policy = Override(true, Manual, Manual);
        var scored = new PublicationState(Key, new(Closed, PublicationTrigger.Manual, 2));
        var standalone = Override(false, Manual, Manual);
        AssertInvalid(null, Pending, Key, 1, true, Closed);
        AssertInvalid(policy, null, Key, 1, true, Closed);
        AssertInvalid(policy, new(Guid.Empty), Guid.Empty, 1, true, Closed);
        AssertInvalid(policy, Pending, Key, null, true, Closed);
        AssertInvalid(policy, Pending, Key, 0, true, Closed);
        AssertInvalid(policy, Pending, Key, 1, true, Frozen.AddTicks(-1));
        AssertInvalid(policy, Pending, Key, 1, true, DateTime.SpecifyKind(Closed, DateTimeKind.Local));
        AssertInvalid(policy, scored, Key, 1, true, Closed);
        AssertInvalid(policy, scored with { Review = scored.Score }, Key, 2, false, Closed);
        AssertInvalid(Override(true, SessionClose, Manual),
            new(Key, new(Closed, PublicationTrigger.SessionClose, 2)), Key, 2, false, Closed);
        AssertInvalid(policy, scored, Key, 2, true, Closed.AddTicks(-1));
        AssertInvalid(standalone, Pending, Key, null, true, Closed);
        AssertInvalid(standalone, Pending, Key, 1, false, Closed);

        static void AssertInvalid(PublicationPolicy? policy, PublicationState? state, Guid key,
            long? cycle, bool closed, DateTime now)
        {
            Assert.Equal(None, PublicationDecision.ReadContent(policy, state, key, true, cycle, closed, now));
            var decision = PublicationDecision.Evaluate(policy, state, key, true, cycle, closed, PublicationAction.Both, now);
            Assert.Equal(PublicationBlock.InvalidState, decision.Block);
            AssertUnchanged(state, decision);
        }
    }

    private static PublicationPolicy Override(bool session, PublicationMode score, PublicationMode review) =>
        new(new(score, review), session, PublicationOrigin.Override, Frozen, RefTestPublicationDefaults.Revision);

    private static void AssertUnchanged(PublicationState? current, PublicationDecision decision)
    {
        Assert.False(decision.Changed);
        Assert.Equal(None, decision.Notification);
        Assert.Equal(current, decision.State);
    }
}
