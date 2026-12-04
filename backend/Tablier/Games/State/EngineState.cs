using Tablier.Engine.History.Live;

namespace Tablier.Games.State;

internal sealed record EngineState(
    int GameVersion,
    string? InviteCode,
    IReadOnlyList<MemberSlot> Slots,
    HistorySummary History
);
