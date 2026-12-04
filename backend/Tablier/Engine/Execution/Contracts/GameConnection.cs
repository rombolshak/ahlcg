namespace Tablier.Engine.Execution.Contracts;

#pragma warning disable MA0048
public readonly record struct GameConnection(Guid GameId, string UserId, string ConnectionId);
#pragma warning restore MA0048
