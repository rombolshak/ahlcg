using System.Text.Json;
using System.Text.Json.Serialization;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine.History;
using Tablier.Games.Sessions;

namespace Tablier.Games.State;

internal sealed record GameEnvelope<TState>(Guid SyncId, int Version, EngineState Engine, TState Game)
    : IJsonOnDeserialized
{
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (
            SyncId == Guid.Empty
            || Version < 0
            || Game is null
            || Engine is null
            || Engine.GameVersion < 0
            || Engine.Members is null
            || Engine.Rewind is null
            || Engine.Rewind.Checkpoints is null
            || Engine.Rewind.GameVersion != Engine.GameVersion
            || Engine.Members.Any(slot => slot is null || (slot.UserId is null && slot.IsOnline))
        )
            throw new JsonException("The cached game state is incomplete or inconsistent.");
    }

    public GameEnvelope<TState> ApplyRoster(Game game, GameSession? session) =>
        ApplyRoster(
            game.IntendedPlayersCount,
            game.Members.OrderBy(member => member.JoinedAt)
                .ThenBy(member => member.UserId)
                .Select(member => member.UserId),
            session
        );

    public GameEnvelope<TState> ApplyRoster(int capacity, IEnumerable<string> members, GameSession? session)
    {
        var roster = members.ToList();
        if (capacity < roster.Count)
            throw new InvalidOperationException("The game capacity is inconsistent with its members.");
        var slots = roster
            .Select(member => new MemberSlot(member, session?.Connections.ContainsKey(member) ?? false))
            .Concat(Enumerable.Repeat(new MemberSlot(UserId: null, IsOnline: false), capacity - roster.Count))
            .ToList();
        return this with { Engine = Engine with { InviteCode = session?.InviteCode, Members = slots } };
    }

    public GameEnvelope<TState> ApplySession(GameSession? session) =>
        this with
        {
            Engine = Engine with
            {
                InviteCode = session?.InviteCode,
                Members = Engine
                    .Members.Select(slot =>
                        slot with
                        {
                            IsOnline =
                                slot.UserId is not null && (session?.Connections.ContainsKey(slot.UserId) ?? false),
                        }
                    )
                    .ToList(),
            },
        };

    public GameEnvelope<TState> ApplyStep(StepResult<TState> step, PlayerChoice? choice, int gameVersion) =>
        this with
        {
            Game = step.State,
            Engine = Engine with
            {
                GameVersion = gameVersion,
                Rewind = Engine.Rewind.ApplyStep(step, choice),
                Proposal = Engine.Proposal?.Invalidate().Proposal,
            },
        };
}
