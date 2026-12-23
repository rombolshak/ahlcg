using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Tablier.Engine.Execution.Envelopes;

internal sealed class GameEnvelopeRecovery
{
    private ImmutableHashSet<Guid> _invalidEnvelopes = ImmutableHashSet<Guid>.Empty;
    private readonly ConcurrentDictionary<Guid, Guid> _pendingRebuilds = new();

    public bool IsInvalid(Guid gameId) => Volatile.Read(ref _invalidEnvelopes).Contains(gameId);

    public void Invalidate(Guid gameId) =>
        ImmutableInterlocked.Update(ref _invalidEnvelopes, (set, id) => set.Add(id), gameId);

    public void SetPendingRebuild(Guid gameId, Guid generation) => _pendingRebuilds[gameId] = generation;

    public bool TryGetPendingRebuild(Guid gameId, out Guid generation) =>
        _pendingRebuilds.TryGetValue(gameId, out generation);

    public void Clear(Guid gameId)
    {
        ImmutableInterlocked.Update(ref _invalidEnvelopes, (set, id) => set.Remove(id), gameId);
        _pendingRebuilds.TryRemove(gameId, out _);
    }
}
