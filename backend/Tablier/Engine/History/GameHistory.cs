using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Patch;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine.History.Live;

namespace Tablier.Engine.History;

#pragma warning disable MA0048
internal sealed record StoredState<TState>(int Version, TState State);

internal readonly record struct PlayerChoice(string Member, string Action);

internal sealed class GameHistoryConflictException(Guid gameId, int version)
    : InvalidOperationException("Begin requires game history at version zero.")
{
    public Guid GameId { get; } = gameId;
    public int Version { get; } = version;
}

internal sealed class GameHistoryRewindConflictException(Guid gameId, int expectedVersion)
    : InvalidOperationException(
        "Rewind refused because the expected head is stale or a concurrent writer committed. Reload current history before retrying."
    )
{
    public Guid GameId { get; } = gameId;
    public int ExpectedVersion { get; } = expectedVersion;
}
#pragma warning restore MA0048

internal sealed partial class GameHistory<TState>(ApplicationDbContext db, ILogger<GameHistory<TState>> logger)
    : IGameHistory<TState>
    where TState : ISchemaVersioned
{
    public async Task<StoredState<TState>> Begin(Guid gameId, TState initial, CancellationToken ct = default)
    {
        var outcome = await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                var existing = await ReadBeginning(gameId, ct);
                if (existing.Head is not null)
                    return (existing.Stored, existing.Head, Created: false);

                var previouslyTracked = GetTrackedEntities();
                db.GameSnapshots.Add(CreateSnapshot(gameId, 0, initial));
                if (await TrySave(previouslyTracked, ct))
                    return (
                        Stored: (StoredState<TState>?)new StoredState<TState>(0, initial),
                        Head: (int?)0,
                        Created: true
                    );

                var winner = await ReadBeginning(gameId, ct);
                if (winner.Head is null)
                    throw new InvalidOperationException("History is missing after a concurrent Begin.");
                return (winner.Stored, winner.Head, Created: false);
            });
        if (outcome.Head != 0)
        {
            LogBeginRefusedAdvanced(logger, gameId, outcome.Head!.Value);
            throw new GameHistoryConflictException(gameId, outcome.Head.Value);
        }

        if (outcome.Created)
            LogHistoryBegun(logger, gameId);
        else
            LogBeginReplayed(logger, gameId);
        return outcome.Stored!;
    }

    public async Task<StoredState<TState>?> Append(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        CancellationToken ct = default
    )
    {
        if (previousVersion < 0 || previousVersion == int.MaxValue)
        {
            LogAppendRefusedInvalidVersion(logger, gameId, previousVersion);
            throw new ArgumentOutOfRangeException(
                nameof(previousVersion),
                previousVersion,
                "The previous version must be nonnegative and permit a positive increment."
            );
        }
        if (result.Checkpoints.Contains("undo", StringComparer.Ordinal))
        {
            LogAppendRefusedReservedCheckpoint(logger, gameId, previousVersion);
            throw new InvalidOperationException("Rules cannot append the reserved undo checkpoint.");
        }

        var writesSnapshot = result.Checkpoints.Count > 0 || result.IsBarrier;
        var appended = db.Database.CurrentTransaction is not null
            ? await TryAppend(gameId, previousVersion, previousState, result, choice, writesSnapshot, onWrite: null, ct)
            : await AppendStandalone(gameId, previousVersion, previousState, result, choice, writesSnapshot, ct);
        if (!appended)
            return null;

        return new StoredState<TState>(previousVersion + 1, result.State);
    }

    public async Task<int?> GetHead(Guid gameId, CancellationToken ct = default)
    {
        var head = (await FindHistoryVersions(gameId, ct)).Head;
        LogHeadRead(logger, gameId, head);
        return head;
    }

    public async Task<bool> IsAppendCommitted(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        CancellationToken ct = default
    )
    {
        var committed = await MatchesAppend(gameId, previousVersion, previousState, result, choice, ct);
        LogAppendVerified(logger, gameId, previousVersion + 1, committed);
        return committed;
    }

    public async Task<StoredState<TState>?> LoadCurrent(Guid gameId, CancellationToken ct = default)
    {
        var history = await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await BeginTransactionIfNeeded(ct);
                var snapshot = await db
                    .GameSnapshots.AsNoTracking()
                    .Where(s => s.GameId == gameId)
                    .OrderByDescending(s => s.Version)
                    .FirstOrDefaultAsync(ct);
                if (snapshot is null)
                {
                    var hasSteps = await db.GameSteps.AnyAsync(s => s.GameId == gameId, ct);
                    return (History: (LoadedHistory?)null, HasOrphanSteps: hasSteps);
                }

                var steps = await db
                    .GameSteps.AsNoTracking()
                    .Where(s => s.GameId == gameId && s.Version > snapshot.Version)
                    .OrderBy(s => s.Version)
                    .ToListAsync(ct);
                return (History: (LoadedHistory?)new LoadedHistory(snapshot, steps), HasOrphanSteps: false);
            });

        if (history.HasOrphanSteps)
        {
            LogLoadRefusedNoSnapshot(logger, gameId);
            throw new InvalidOperationException("Persisted game steps have no required snapshot.");
        }

        if (history.History is null)
        {
            LogLoadRefusedNotBegun(logger, gameId);
            return null;
        }

        return Reconstruct(gameId, history.History);
    }

    public async Task<StoredState<TState>> LoadAt(Guid gameId, int version, CancellationToken ct = default)
    {
        if (version < 0)
        {
            LogLoadAtRefusedInvalidVersion(logger, gameId, version);
            throw new ArgumentOutOfRangeException(nameof(version), version, "The version cannot be negative.");
        }
        var history = await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await BeginTransactionIfNeeded(ct);
                return await ReadHistoryAt(gameId, version, knownHead: null, ct);
            });
        var storedState = Reconstruct(gameId, history);
        LogStateLoadedAt(logger, gameId, version);
        return storedState;
    }

    public async Task<StoredState<TState>> Rewind(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        CancellationToken ct = default
    )
    {
        if (expectedVersion < 0 || expectedVersion == int.MaxValue)
        {
            LogRewindRefused(logger, gameId, expectedVersion, targetVersion, "invalid_head");
            throw new ArgumentOutOfRangeException(
                nameof(expectedVersion),
                expectedVersion,
                "The requested head must permit a positive increment."
            );
        }
        if (targetVersion <= 0 || targetVersion >= expectedVersion)
        {
            LogRewindRefused(logger, gameId, expectedVersion, targetVersion, "invalid_target");
            throw new ArgumentOutOfRangeException(
                nameof(targetVersion),
                targetVersion,
                "The rewind target must be positive and earlier than the requested head."
            );
        }
        var ownsTransaction = db.Database.CurrentTransaction is null;
        var restored = !ownsTransaction
            ? await RewindWithinTransaction(gameId, expectedVersion, targetVersion, ct)
            : await db
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(async () =>
                {
                    await using var transaction = await BeginTransactionIfNeeded(ct);
                    var storedState = await RewindWithinTransaction(gameId, expectedVersion, targetVersion, ct);
                    if (transaction is not null)
                        await transaction.CommitAsync(ct);
                    return storedState;
                });
        if (ownsTransaction)
            LogHistoryRewound(logger, gameId, restored.Version, targetVersion);
        return restored;
    }

    public async Task<bool> IsRewindCommitted(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        TState source,
        TState destination,
        CancellationToken ct = default
    )
    {
        var committed = await MatchesRewind(gameId, expectedVersion, targetVersion, source, destination, ct);
        LogRewindVerified(logger, gameId, expectedVersion + 1, committed);
        return committed;
    }

    public async Task<RewindSummary> GetRewindSummary(Guid gameId, int version, CancellationToken ct = default)
    {
        try
        {
            var liveHistory = await ReadLiveHistory(gameId, version, versionParameterName: nameof(version), ct);
            var summary = liveHistory.GetSummary(version);
            LogSummaryRead(logger, gameId, version, "loaded");
            return summary;
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException)
        {
            LogSummaryRead(
                logger,
                gameId,
                version,
                e is ArgumentOutOfRangeException ? "invalid_version" : "invalid_history"
            );
            throw;
        }
    }

    public async Task<IReadOnlySet<string>> GetActorsForRange(
        Guid gameId,
        int lowerExclusiveVersion,
        int upperInclusiveVersion,
        CancellationToken ct = default
    )
    {
        if (upperInclusiveVersion < 0)
        {
            LogActorsRead(logger, gameId, lowerExclusiveVersion, upperInclusiveVersion, "invalid_upper");
            throw new ArgumentOutOfRangeException(
                nameof(upperInclusiveVersion),
                upperInclusiveVersion,
                "The upper version cannot be negative."
            );
        }
        if (lowerExclusiveVersion < 0 || lowerExclusiveVersion > upperInclusiveVersion)
        {
            LogActorsRead(logger, gameId, lowerExclusiveVersion, upperInclusiveVersion, "invalid_range");
            throw new ArgumentOutOfRangeException(
                nameof(lowerExclusiveVersion),
                lowerExclusiveVersion,
                "The lower cutoff must be nonnegative and cannot exceed the upper version."
            );
        }
        try
        {
            var liveHistory = await ReadLiveHistory(
                gameId,
                version: upperInclusiveVersion,
                versionParameterName: nameof(upperInclusiveVersion),
                ct
            );
            var actors = liveHistory
                .Steps.Where(step => step.Version > lowerExclusiveVersion && step.Actor is not null)
                .Select(step => step.Actor!)
                .ToHashSet(StringComparer.Ordinal);
            LogActorsRead(logger, gameId, lowerExclusiveVersion, upperInclusiveVersion, "loaded");
            return actors;
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or InvalidOperationException)
        {
            LogActorsRead(
                logger,
                gameId,
                lowerExclusiveVersion,
                upperInclusiveVersion,
                e is ArgumentOutOfRangeException ? "invalid_version" : "invalid_history"
            );
            throw;
        }
    }

    private async Task<bool> MatchesRewind(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        TState source,
        TState destination,
        CancellationToken ct
    )
    {
        var target = await db
            .GameSteps.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GameId == gameId && s.Version == targetVersion, ct);
        var committed = await db
            .GameSteps.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GameId == gameId && s.Version == expectedVersion + 1, ct);
        if (target is null || committed is null || !MatchesRestoredStep(target, committed))
            return false;
        var patch = JsonSerializer.SerializeToNode(SerializeToJson(source).CreatePatch(SerializeToJson(destination)));
        if (!JsonNode.DeepEquals(committed.Patch.Deserialize<JsonNode>(), patch))
            return false;
        return !target.NeedsSnapshot || await HasRewindSnapshot(gameId, expectedVersion + 1, destination, ct);
    }

    private static bool MatchesRestoredStep(GameStep target, GameStep committed) =>
        committed.RestoredVersion == (target.RestoredVersion ?? target.Version)
        && committed.Actor == target.Actor
        && committed.Action == target.Action
        && committed.IsBaseline == target.IsBaseline
        && committed.IsIrreversible == target.IsIrreversible
        && committed.Checkpoints.SequenceEqual(target.Checkpoints);

    private async Task<bool> HasRewindSnapshot(Guid gameId, int version, TState destination, CancellationToken ct)
    {
        var snapshot = await db
            .GameSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GameId == gameId && s.Version == version, ct);
        return snapshot is not null
            && snapshot.SchemaVersion == destination.SchemaVersion
            && JsonNode.DeepEquals(snapshot.State.Deserialize<JsonNode>(), SerializeToJson(destination));
    }

    private async Task<StoredState<TState>> RewindWithinTransaction(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        CancellationToken ct
    )
    {
        await CheckRewind(gameId, expectedVersion, targetVersion, ct);
        var previouslyTracked = GetTrackedEntities();
        var stored = await WriteRewind(gameId, expectedVersion, targetVersion, ct);
        if (!await TrySave(previouslyTracked, ct))
        {
            LogRewindRefused(logger, gameId, expectedVersion, targetVersion, "concurrent_write");
            throw new GameHistoryRewindConflictException(gameId, expectedVersion);
        }
        return stored;
    }

    private async Task<IDbContextTransaction?> BeginTransactionIfNeeded(CancellationToken ct = default) =>
        db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            : null;

    private async Task<LiveHistory> ReadLiveHistory(
        Guid gameId,
        int version,
        string versionParameterName,
        CancellationToken ct = default
    )
    {
        if (version < 0)
        {
            throw new ArgumentOutOfRangeException(
                versionParameterName,
                version,
                "The requested fact version cannot be negative."
            );
        }
        return await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await BeginTransactionIfNeeded(ct);
                var liveHistory = await LiveHistory.Read(db.Database, gameId, head: version, ct);
                if (liveHistory.IsValid)
                    return liveHistory;
                var head = (await FindHistoryVersions(gameId, ct)).Head;
                if (head is not null && version > head)
                    throw new ArgumentOutOfRangeException(
                        versionParameterName,
                        version,
                        "The requested fact version is beyond the stored head."
                    );
                throw new InvalidOperationException(
                    "Live facts require initialized history, a required snapshot, and complete physical and live chains at the requested version."
                );
            });
    }

    private async Task<bool> AppendStandalone(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        bool writesSnapshot,
        CancellationToken ct
    )
    {
        var attempted = false;
        try
        {
            return await db
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(
                    state: true,
                    (_, _, _) =>
                    {
                        attempted = false;
                        return TryAppend(
                            gameId,
                            previousVersion,
                            previousState,
                            result,
                            choice,
                            writesSnapshot,
                            () => attempted = true,
                            ct
                        );
                    },
                    async (_, _, _) =>
                        new ExecutionResult<bool>(
                            attempted
                                && await IsAppendCommitted(
                                    gameId,
                                    previousVersion,
                                    previousState,
                                    result,
                                    choice,
                                    CancellationToken.None
                                ),
                            result: true
                        ),
                    CancellationToken.None
                );
        }
        catch
        {
            if (
                !attempted
                || !await IsAppendCommitted(
                    gameId,
                    previousVersion,
                    previousState,
                    result,
                    choice,
                    CancellationToken.None
                )
            )
                throw;
            return true;
        }
    }

    private async Task<bool> MatchesAppend(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        CancellationToken ct
    )
    {
        var version = previousVersion + 1;
        var step = await db
            .GameSteps.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GameId == gameId && s.Version == version, ct);
        if (step is null || !MatchesStep(step, previousState, result, choice))
            return false;
        if (result.Checkpoints.Count == 0 && !result.IsBarrier)
            return true;
        var snapshot = await db
            .GameSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GameId == gameId && s.Version == version, ct);
        return snapshot is not null
            && snapshot.SchemaVersion == result.State.SchemaVersion
            && JsonNode.DeepEquals(snapshot.State.Deserialize<JsonNode>(), SerializeToJson(result.State));
    }

    private static bool MatchesStep(
        GameStep step,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice
    )
    {
        if (
            step.RestoredVersion is not null
            || step.Actor != choice?.Member
            || step.Action != choice?.Action
            || step.IsIrreversible != result.IsIrreversible
            || step.IsBaseline != result.IsBaseline
            || !step.Checkpoints.SequenceEqual(result.Checkpoints)
        )
            return false;

        var expectedPatch = JsonSerializer.SerializeToNode(
            SerializeToJson(previousState).CreatePatch(SerializeToJson(result.State))
        );
        return JsonNode.DeepEquals(step.Patch.Deserialize<JsonNode>(), expectedPatch);
    }

    private async Task CheckRewind(Guid gameId, int expectedVersion, int targetVersion, CancellationToken ct = default)
    {
        var head = (await FindHistoryVersions(gameId, ct)).Head;
        if (head is null)
        {
            LogRewindRefused(logger, gameId, expectedVersion, targetVersion, "not_begun");
            throw new InvalidOperationException(
                "Rewind requires complete live history and a reachable target at or after its barrier (not_begun)."
            );
        }
        if (head != expectedVersion)
        {
            LogRewindRefused(logger, gameId, expectedVersion, targetVersion, "stale_head");
            throw new GameHistoryRewindConflictException(gameId, expectedVersion);
        }
        var liveHistory = await LiveHistory.Read(db.Database, gameId, head: expectedVersion, ct);
        if (!liveHistory.IsValid)
        {
            LogRewindRefused(logger, gameId, expectedVersion, targetVersion, "invalid_history");
            throw new InvalidOperationException(
                "Rewind requires complete live history and a reachable target at or after its barrier (invalid_history)."
            );
        }
        if (!liveHistory.Steps.Any(step => step.Version == targetVersion))
        {
            LogRewindRefused(logger, gameId, expectedVersion, targetVersion, "target_not_live");
            throw new InvalidOperationException(
                "Rewind requires complete live history and a reachable target at or after its barrier (target_not_live)."
            );
        }
    }

    private async Task<StoredState<TState>> WriteRewind(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        CancellationToken ct = default
    )
    {
        var headRead = await ReadHistoryAt(gameId, expectedVersion, knownHead: expectedVersion, ct);
        var destinationRead = await ReadHistoryAt(gameId, version: targetVersion, knownHead: expectedVersion, ct);
        var head = Reconstruct(gameId, headRead);
        var destination = Reconstruct(gameId, destinationRead);
        var step = await db
            .GameSteps.AsNoTracking()
            .SingleAsync(s => s.GameId == gameId && s.Version == targetVersion, ct);
        var version = expectedVersion + 1;
        db.GameSteps.Add(
            new GameStep
            {
                GameId = gameId,
                Version = version,
                RestoredVersion = step.RestoredVersion ?? step.Version,
                Actor = step.Actor,
                Action = step.Action,
                Checkpoints = step.Checkpoints,
                IsBaseline = step.IsBaseline,
                IsIrreversible = step.IsIrreversible,
                Patch = JsonSerializer.SerializeToDocument(
                    SerializeToJson(head.State).CreatePatch(SerializeToJson(destination.State))
                ),
            }
        );
        if (step.NeedsSnapshot)
            db.GameSnapshots.Add(CreateSnapshot(gameId, version, destination.State));

        return new StoredState<TState>(version, destination.State);
    }

    private async Task<bool> TryAppend(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        bool writesSnapshot,
        Action? onWrite,
        CancellationToken ct = default
    )
    {
        var version = previousVersion + 1;
        var versions = await FindHistoryVersions(gameId, ct);
        var head = versions.Head;
        if (head is null || versions.Snapshot is null)
        {
            LogAppendRefusedNotBegun(logger, gameId, previousVersion);
            throw new InvalidOperationException("Appending requires initialized game history.");
        }

        if (head != previousVersion)
        {
            LogAppendRefusedStale(logger, gameId, previousVersion, head.Value);
            return false;
        }

        var previouslyTracked = GetTrackedEntities();
        var patch = SerializeToJson(previousState).CreatePatch(SerializeToJson(result.State));
        db.GameSteps.Add(
            new GameStep
            {
                GameId = gameId,
                Version = version,
                Actor = choice?.Member,
                Action = choice?.Action,
                Patch = JsonSerializer.SerializeToDocument(patch),
                Checkpoints = result.Checkpoints.ToArray(),
                IsIrreversible = result.IsIrreversible,
                IsBaseline = result.IsBaseline,
            }
        );
        if (writesSnapshot)
            db.GameSnapshots.Add(CreateSnapshot(gameId, version, result.State));

        onWrite?.Invoke();
        if (!await TrySave(previouslyTracked, ct))
        {
            LogAppendRefusedConcurrent(logger, gameId, previousVersion);
            return false;
        }

        LogStepAppended(logger, gameId, version);
        if (writesSnapshot)
            LogSnapshotWritten(logger, gameId, version);
        return true;
    }

    private async Task<(StoredState<TState>? Stored, int? Head)> ReadBeginning(
        Guid gameId,
        CancellationToken ct = default
    )
    {
        await using var transaction = await BeginTransactionIfNeeded(ct);
        var head = (await FindHistoryVersions(gameId, ct)).Head;
        if (head != 0)
            return (Stored: null, head);

        var snapshot = await db
            .GameSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(s => s.GameId == gameId && s.Version == 0, ct)
            ?? throw new InvalidOperationException("Version zero has no required snapshot.");
        return (new StoredState<TState>(0, Deserialize(gameId, snapshot.Version, snapshot.State)), head);
    }

    private async Task<LoadedHistory> ReadHistoryAt(
        Guid gameId,
        int version,
        int? knownHead,
        CancellationToken ct = default
    )
    {
        var head = knownHead ?? (await FindHistoryVersions(gameId, ct)).Head;
        if (head is null)
        {
            LogLoadRefusedNotBegun(logger, gameId);
            throw new InvalidOperationException("Historical reads require initialized game history.");
        }
        if (version > head)
        {
            LogLoadAtRefusedInvalidVersion(logger, gameId, version);
            throw new ArgumentOutOfRangeException(nameof(version), version, "The version is beyond the stored head.");
        }

        var barrier = await db
            .GameSteps.Where(s => s.GameId == gameId && (s.IsIrreversible || s.IsBaseline))
            .MaxAsync(s => (int?)s.Version, ct);
        if (barrier > version)
        {
            LogLoadAtRefusedBehindBarrier(logger, gameId, version, barrier.Value);
            throw new InvalidOperationException(
                "The requested version is behind the irreversible or baseline barrier."
            );
        }

        var snapshot = await db
            .GameSnapshots.AsNoTracking()
            .Where(s => s.GameId == gameId && s.Version <= version)
            .OrderByDescending(s => s.Version)
            .FirstOrDefaultAsync(ct);
        if (snapshot is null)
        {
            LogLoadAtRefusedNoSnapshot(logger, gameId, version);
            throw new InvalidOperationException("The requested version has no required snapshot.");
        }
        if (snapshot.Version == version)
            return new LoadedHistory(snapshot, []);

        var steps = await db
            .GameSteps.AsNoTracking()
            .Where(s => s.GameId == gameId && s.Version > snapshot.Version && s.Version <= version)
            .OrderBy(s => s.Version)
            .ToListAsync(ct);
        if (steps.Count != version - snapshot.Version)
        {
            LogLoadAtRefusedGap(logger, gameId, version);
            throw new InvalidOperationException("The patch chain to the requested version has a gap.");
        }
        return new LoadedHistory(snapshot, steps);
    }

    private StoredState<TState> Reconstruct(Guid gameId, LoadedHistory history)
    {
        if (history.Steps.Count == 0)
        {
            return new StoredState<TState>(
                history.Snapshot.Version,
                Deserialize(gameId, history.Snapshot.Version, history.Snapshot.State)
            );
        }

        var node = history.Snapshot.State.Deserialize<JsonNode>();
        var expectedVersion = history.Snapshot.Version + 1;
        foreach (var step in history.Steps)
        {
            if (step.Version != expectedVersion++)
            {
                LogLoadAtRefusedGap(logger, gameId, step.Version);
                throw new InvalidOperationException("The stored patch chain has a gap.");
            }
            var patch = DeserializePatch(gameId, step);
            if (patch is null)
            {
                LogLoadRefusedInvalidPatch(logger, gameId, step.Version);
                throw new InvalidOperationException("A stored step patch cannot be null.");
            }

            var result = patch.Apply(node);
            if (!result.IsSuccess)
            {
                LogLoadRefusedInvalidPatch(logger, gameId, step.Version);
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Step {step.Version} of game {gameId} does not apply to the state before it: {result.Error}"
                    )
                );
            }

            node = result.Result;
        }

        return new StoredState<TState>(history.Steps[^1].Version, Deserialize(gameId, history.Steps[^1].Version, node));
    }

    private JsonPatch? DeserializePatch(Guid gameId, GameStep step)
    {
        try
        {
            return step.Patch.Deserialize<JsonPatch>();
        }
        catch (JsonException e)
        {
            LogLoadRefusedInvalidPatch(logger, gameId, step.Version);
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Patch at version {step.Version} of game {gameId} is malformed."
                ),
                e
            );
        }
    }

    private HashSet<object> GetTrackedEntities() =>
        db.ChangeTracker.Entries().Select(entry => entry.Entity).ToHashSet(ReferenceEqualityComparer.Instance);

    private async Task<bool> TrySave(HashSet<object> previouslyTracked, CancellationToken ct = default)
    {
        var writes = db
            .ChangeTracker.Entries()
            .Where(e =>
                !previouslyTracked.Contains(e.Entity)
                && e.State == EntityState.Added
                && e.Entity is GameStep or GameSnapshot
            )
            .ToList();
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (IsUniqueViolation(e))
        {
            return false;
        }
        finally
        {
            foreach (var entry in writes)
                entry.State = EntityState.Detached;
        }
    }

    private static bool IsUniqueViolation(DbUpdateException e) =>
        e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private async Task<(int? Head, int? Snapshot)> FindHistoryVersions(Guid gameId, CancellationToken ct = default)
    {
        var stepVersion = await db.GameSteps.Where(s => s.GameId == gameId).MaxAsync(s => (int?)s.Version, ct);
        var snapshotVersion = await db.GameSnapshots.Where(s => s.GameId == gameId).MaxAsync(s => (int?)s.Version, ct);
        if (stepVersion is null)
            return (snapshotVersion, snapshotVersion);
        if (snapshotVersion is null)
            return (stepVersion, snapshotVersion);
        return (Math.Max(stepVersion.Value, snapshotVersion.Value), snapshotVersion);
    }

    private static GameSnapshot CreateSnapshot(Guid gameId, int version, TState state) =>
        new()
        {
            GameId = gameId,
            Version = version,
            State = JsonSerializer.SerializeToDocument(state),
            SchemaVersion = state.SchemaVersion,
        };

    private static JsonNode SerializeToJson(TState state) =>
        JsonSerializer.SerializeToNode(state) ?? throw new InvalidOperationException("A state cannot be null.");

    private static TState Deserialize(Guid gameId, int version, JsonDocument document)
    {
        try
        {
            return document.Deserialize<TState>()
                ?? throw new InvalidOperationException("A stored state cannot be null.");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Snapshot state at version {version} of game {gameId} is malformed."
                ),
                e
            );
        }
    }

    private static TState Deserialize(Guid gameId, int version, JsonNode? node)
    {
        try
        {
            return node.Deserialize<TState>() ?? throw new InvalidOperationException("A stored state cannot be null.");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Reconstructed state at version {version} of game {gameId} is malformed."
                ),
                e
            );
        }
    }

    private sealed record LoadedHistory(GameSnapshot Snapshot, List<GameStep> Steps);

    [LoggerMessage(LogLevel.Debug, "History head for game {GameId}: {Version}")]
    private static partial void LogHeadRead(ILogger logger, Guid gameId, int? version);

    [LoggerMessage(LogLevel.Information, "Append verification for game {GameId} version {Version}: {Committed}")]
    private static partial void LogAppendVerified(ILogger logger, Guid gameId, int version, bool committed);

    [LoggerMessage(LogLevel.Information, "Append refused for game {GameId}: version {Version} cannot be incremented")]
    private static partial void LogAppendRefusedInvalidVersion(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Warning, "Load refused for game {GameId}: persisted steps have no snapshot")]
    private static partial void LogLoadRefusedNoSnapshot(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Warning, "Load refused for game {GameId}: patch at version {Version} does not apply")]
    private static partial void LogLoadRefusedInvalidPatch(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Warning, "Append refused for game {GameId}: it has not begun (previous version {Version})")]
    private static partial void LogAppendRefusedNotBegun(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Information, "Append refused for game {GameId} at version {Version}: reserved checkpoint")]
    private static partial void LogAppendRefusedReservedCheckpoint(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Information, "Load refused for game {GameId}: version {Version} is outside history")]
    private static partial void LogLoadAtRefusedInvalidVersion(ILogger logger, Guid gameId, int version);

    [LoggerMessage(
        LogLevel.Warning,
        "Load refused for game {GameId}: version {Version} is behind the irreversible or baseline step {Barrier}"
    )]
    private static partial void LogLoadAtRefusedBehindBarrier(ILogger logger, Guid gameId, int version, int barrier);

    [LoggerMessage(LogLevel.Warning, "Load refused for game {GameId}: no snapshot at or before version {Version}")]
    private static partial void LogLoadAtRefusedNoSnapshot(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Warning, "Load refused for game {GameId}: patch chain to version {Version} has a gap")]
    private static partial void LogLoadAtRefusedGap(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Warning, "Begin refused for game {GameId}: history advanced to version {Version}")]
    private static partial void LogBeginRefusedAdvanced(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Information, "History of game {GameId} begun")]
    private static partial void LogHistoryBegun(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Debug, "Begin replayed for game {GameId} at version zero")]
    private static partial void LogBeginReplayed(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Debug, "Step {Version} appended to game {GameId}")]
    private static partial void LogStepAppended(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Debug, "Snapshot written at version {Version} of game {GameId}")]
    private static partial void LogSnapshotWritten(ILogger logger, Guid gameId, int version);

    [LoggerMessage(
        LogLevel.Warning,
        "Append refused for game {GameId}: previous version {Version} is not the head {Head}"
    )]
    private static partial void LogAppendRefusedStale(ILogger logger, Guid gameId, int version, int head);

    [LoggerMessage(
        LogLevel.Warning,
        "Append refused for game {GameId}: a concurrent append took the step after previous version {Version}"
    )]
    private static partial void LogAppendRefusedConcurrent(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Warning, "Load refused for game {GameId}: it has not begun")]
    private static partial void LogLoadRefusedNotBegun(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Debug, "State loaded at version {Version} of game {GameId}")]
    private static partial void LogStateLoadedAt(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Information, "Game {GameId} rewound at version {Version} to version {TargetVersion}")]
    private static partial void LogHistoryRewound(ILogger logger, Guid gameId, int version, int targetVersion);

    [LoggerMessage(LogLevel.Information, "Rewind verification for game {GameId} version {Version}: {Committed}")]
    private static partial void LogRewindVerified(ILogger logger, Guid gameId, int version, bool committed);

    [LoggerMessage(
        LogLevel.Information,
        "Rewind refused for game {GameId} at version {Version} to {TargetVersion}: {Reason}"
    )]
    private static partial void LogRewindRefused(
        ILogger logger,
        Guid gameId,
        int version,
        int targetVersion,
        string reason
    );

    [LoggerMessage(LogLevel.Debug, "Summary for game {GameId} at version {Version}: {Reason}")]
    private static partial void LogSummaryRead(ILogger logger, Guid gameId, int version, string reason);

    [LoggerMessage(LogLevel.Debug, "Actors for game {GameId} after {LowerVersion} through {UpperVersion}: {Reason}")]
    private static partial void LogActorsRead(
        ILogger logger,
        Guid gameId,
        int lowerVersion,
        int upperVersion,
        string reason
    );
}
