using System.Text.Json;

namespace Ahlcg.Rules.Fixture.Tests;

public class FixtureStateProcessorTests
{
    private readonly FixtureStateProcessor _processor = new();

    [Fact]
    public void Execute_ThreeRepeatedChoices_AdvancesInJoiningOrder()
    {
        var state = Initialize("a", "b");
        var start = _processor.Advance(state);
        Assert.Equal(["turn:a"], start.Checkpoints);
        state = start.State;
        for (var i = 0; i < 3; i++)
            state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        Assert.Equal(3, state.Shared);
        Assert.Empty(_processor.GetMembersActions(state));
        var next = _processor.Advance(state);
        Assert.Equal(["turn:b"], next.Checkpoints);
        Assert.Equal(3, next.State.ActionsRemaining);
    }

    [Fact]
    public void Execute_DelegatedAction_ReservesActionAndCreditsGuestWithoutNesting()
    {
        var state = _processor.Advance(Initialize("a", "b")).State with { Revealed = -1 };
        state = _processor.Execute(state, "a", "delegate:b").State;
        Assert.Equal(2, state.ActionsRemaining);
        Assert.Equal(0, state.Scores["a"]);
        Assert.DoesNotContain("delegate:a", _processor.GetMembersActions(state)["b"]);
        state = _processor.Execute(state, "b", FixtureActions.SecretIncrement).State;
        Assert.Equal(1, state.Scores["b"]);
        Assert.Equal("a", Assert.Single(_processor.GetMembersActions(state)).Key);
    }

    [Fact]
    public void RemoveMember_PendingGuestAndOwner_RefundsAndAdvances()
    {
        var state = _processor.Advance(Initialize("a", "b", "c")).State;
        state = _processor.Execute(state, "a", "delegate:b").State;
        var removal = _processor.RemoveMember(state, "b");
        Assert.True(removal.IsBarrier);
        Assert.Equal(3, removal.State.ActionsRemaining);
        Assert.Null(removal.State.DelegatedPlayerId);
        state = _processor.RemoveMember(removal.State, "a").State;
        Assert.Equal("c", state.TurnOwnerId);
        Assert.Equal(["turn:c"], _processor.Advance(state).Checkpoints);
    }

    [Fact]
    public void AddMember_RejoiningDuringRound_WaitsForNextRound()
    {
        var state = _processor.Advance(Initialize("a", "b", "c")).State;
        state = _processor.RemoveMember(state, "b").State;
        state = _processor.AddMember(state, "b").State;
        for (var i = 0; i < 3; i++)
            state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        Assert.Equal("c", state.TurnOwnerId);
        Assert.DoesNotContain("b", state.RoundParticipants);
        Assert.Equal(["a", "c", "b"], state.JoiningOrder);
    }

    [Fact]
    public void Advance_RoundReveal_ScoresTiesAndStartsNewRoster()
    {
        var state = _processor.Advance(Initialize("a")).State;
        state = _processor.AddMember(state, "b").State;
        for (var i = 0; i < 3; i++)
            state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        var reveal = _processor.Advance(state);
        Assert.True(reveal.IsBarrier);
        Assert.Empty(reveal.Checkpoints);
        Assert.InRange(reveal.State.Revealed!.Value, -10, 10);
        Assert.Equal(1, reveal.State.Scores["a"]);
        Assert.Equal(1, reveal.State.Scores["b"]);
        Assert.Equal(["a", "b"], reveal.State.RoundParticipants);
        Assert.Equal(2, reveal.State.Round);
    }

    [Fact]
    public void Execute_DelegatedReveal_DefersDrawAndCreditsActualActor()
    {
        var state = _processor.Advance(Initialize("a", "b")).State;
        var (value, _) = state.Random.Next(-10, 11);
        state = state with { Secrets = state.Secrets.SetItem("b", -value) };
        state = _processor.Execute(state, "a", "delegate:b").State;
        var pending = _processor.Execute(state, "b", FixtureActions.Reveal).State;
        Assert.Equal(state.Random, pending.Random);
        Assert.Null(pending.Revealed);
        var revealed = _processor.Advance(pending);
        Assert.True(revealed.IsBarrier);
        Assert.Empty(revealed.Checkpoints);
        Assert.Equal(1, revealed.State.Scores["b"]);
    }

    [Fact]
    public void Advance_OwnerDepartsDuringPendingReveal_ResolvesRevealBeforeNextTurn()
    {
        var state = _processor.Advance(Initialize("a", "b")).State;
        state = _processor.Execute(state, "a", FixtureActions.Reveal).State;
        state = _processor.RemoveMember(state, "a").State;

        var reveal = _processor.Advance(state);

        Assert.True(reveal.IsBarrier);
        Assert.Empty(reveal.Checkpoints);
        Assert.Equal("b", reveal.State.TurnOwnerId);
        Assert.True(reveal.State.TurnStartPending);
        Assert.Equal(["turn:b"], _processor.Advance(reveal.State).Checkpoints);
    }

    [Fact]
    public void Execute_RepeatedQualifyingActions_AwardsRepeatedBonuses()
    {
        var state = _processor.Advance(Initialize("a")).State with { Revealed = -1 };
        state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        state = _processor.Execute(state, "a", FixtureActions.SharedDecrement).State;
        state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        Assert.Equal(2, state.Scores["a"]);
    }

    [Fact]
    public void Execute_ActionsBeforeFirstReveal_DoesNotScore()
    {
        var state = _processor.Advance(Initialize("a")).State;
        state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        state = _processor.Execute(state, "a", FixtureActions.SharedDecrement).State;
        Assert.Equal(0, state.Scores["a"]);
    }

    [Fact]
    public void Advance_RoundReveal_AwardsClosestAndPreservesCountersAndScores()
    {
        var state = _processor.Advance(Initialize("a", "b")).State;
        var (value, _) = state.Random.Next(-10, 11);
        state = state with
        {
            Secrets = state.Secrets.SetItem("a", value).SetItem("b", value + 2),
            Scores = state.Scores.SetItem("a", 3).SetItem("b", 4),
            TurnOwnerId = null,
            RoundRevealPending = true,
        };

        var next = _processor.Advance(state).State;

        Assert.Equal(4, next.Scores["a"]);
        Assert.Equal(4, next.Scores["b"]);
        Assert.Equal(value, next.Secrets["a"]);
        Assert.Equal(value + 2, next.Secrets["b"]);
        Assert.Equal(state.Shared, next.Shared);
    }

    [Fact]
    public void Advance_RoundReveal_DoesNotAwardActionBonus()
    {
        var state = Initialize("a");
        var (value, _) = state.Random.Next(-10, 11);
        state = state with
        {
            Secrets = state.Secrets.SetItem("a", -value),
            TurnOwnerId = null,
            TurnStartPending = false,
            RoundRevealPending = true,
        };
        Assert.Equal(1, _processor.Advance(state).State.Scores["a"]);
    }

    [Fact]
    public void Execute_DelegatedAction_PreservesGuestsNormalTurn()
    {
        var state = _processor.Advance(Initialize("a", "b")).State;
        state = _processor.Execute(state, "a", "delegate:b").State;
        state = _processor.Execute(state, "b", FixtureActions.SecretIncrement).State;
        state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        state = _processor.Execute(state, "a", FixtureActions.SharedIncrement).State;
        state = _processor.Advance(state).State;
        Assert.Equal("b", state.TurnOwnerId);
        Assert.Equal(3, state.ActionsRemaining);
        state = _processor.Execute(state, "b", FixtureActions.SecretIncrement).State;
        state = _processor.Execute(state, "b", FixtureActions.SecretIncrement).State;
        Assert.Equal(3, state.Secrets["b"]);
    }

    [Fact]
    public void GetMemberView_OtherSecrets_ShowsOnlySigns()
    {
        var state = Initialize("a", "b") with
        {
            Secrets = Initialize("a", "b").Secrets.SetItem("a", -3).SetItem("b", 7),
        };
        var view = new FixtureViewProjector().GetMemberView(state, "a");
        Assert.Equal(-3, view.OwnSecret);
        Assert.Equal(SecretSign.Positive, view.Others["b"]);
        Assert.Equal(state.Scores, view.Scores);
    }

    [Fact]
    public void Deserialize_OldState_ThrowsJsonException() =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FixtureState>("{\"Shared\":0,\"Journal\":[]}"));

    private static FixtureState Initialize(params string[] members) =>
        new FixtureConfigurator().InitializeGame(new FixtureConfiguration(), members, 42);
}
