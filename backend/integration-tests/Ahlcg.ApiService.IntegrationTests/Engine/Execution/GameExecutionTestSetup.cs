using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Ahlcg.Rules.Fixture;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using StackExchange.Redis;
using Tablier.Data;
using Tablier.Engine;
using Tablier.Engine.Execution;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.Execution.Envelopes;
using Tablier.Engine.History;
using Tablier.Games;
using Tablier.Games.Sessions;
using Tablier.Games.State;
using Tablier.Telemetry;

namespace Ahlcg.ApiService.IntegrationTests.Engine.Execution;

public abstract class GameExecutionTestSetup(AppFixture fixture)
{
    private protected AppFixture Fixture { get; } = fixture;

    private protected async Task<Run> StartGame()
    {
        var failure = new JoinFailure();
        var commands = new CommandRecorder();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Fixture.ConnectionString, postgres => postgres.EnableRetryOnFailure())
            .AddInterceptors(failure, commands)
            .Options;
        var db = new ApplicationDbContext(options);
        var owner = Guid.NewGuid().ToString();
        var joiner = Guid.NewGuid().ToString();
        db.Users.AddRange(new AppUser { Id = owner, UserName = owner }, new AppUser { Id = joiner, UserName = joiner });
        await db.SaveChangesAsync();
        var provider = CreateProvider();
        var sessions = new GameSessions(
            provider.GetRequiredService<IMeterFactory>(),
            NullLogger<GameSessions>.Instance
        );
        var hub = provider.GetRequiredService<IHubContext<GameHub, IGameClient>>();
        var groups = new RecordingGroups(hub.Groups);
        var clients = new RecordingClients(hub.Clients);
        var redis = await ConnectionMultiplexer.ConnectAsync(Fixture.CacheConnectionString);
        var cache = new FailingCache(
            new GameStateCache<FixtureState>(redis, Options.Create(new GameStateCacheOptions())),
            db,
            clients
        );
        var engine = CreateEngine(
            db,
            cache,
            new RecordingHub(clients, groups),
            sessions,
            provider.GetRequiredService<IMeterFactory>()
        );
        var result = await engine.Create(owner, Guid.NewGuid().ToString(), JsonElement.Parse("{}"));
        var created = Assert.IsType<CreateGameResult.Created>(result.Value);
        created.Game.IntendedPlayersCount = 2;
        await db.SaveChangesAsync();
        sessions.Join(created.Game.Id, owner, "connection", DateTimeOffset.UtcNow);
        var connection = new GameConnection(created.Game.Id, owner, "connection");
        sessions.Admit(connection, () => { });
        var code = sessions.SyncInviteCode(created.Game.Id, memberCount: 1, intendedPlayersCount: 2)!.InviteCode!;
        return new Run(
            db,
            provider,
            engine,
            sessions,
            created.Game.Id,
            connection,
            joiner,
            code,
            failure,
            groups,
            clients,
            redis,
            cache,
            commands
        );
    }

    private protected static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging().AddMetrics();
        services.AddSignalR();
        return services.BuildServiceProvider();
    }

    private protected static IGameEngine CreateEngine(
        ApplicationDbContext db,
        IGameStateCache<FixtureState> cache,
        IHubContext<GameHub, IGameClient> hub,
        GameSessions sessions,
        IMeterFactory meterFactory
    )
    {
        var rules = CreateRules();
        var history = new GameHistory<FixtureState>(db, NullLogger<GameHistory<FixtureState>>.Instance);
        var gate = new GameMutationGate(sessions, NullLogger<GameMutationGate>.Instance);
        var projection = new MemberViewProjection<FixtureState, FixtureView>(
            rules.Processor,
            rules.Projector,
            Options.Create(new JsonHubProtocolOptions())
        );
        var envelopes = new GameEnvelopeCoordinator<FixtureConfiguration, FixtureState, FixtureView>(
            rules,
            history,
            cache,
            db,
            hub,
            projection,
            sessions,
            new GameEnvelopeRecovery(),
            new RewindProposalObserver(
                new TablierMetrics(meterFactory),
                TimeProvider.System,
                NullLogger<RewindProposalObserver>.Instance
            ),
            NullLogger<GameEnvelopeCoordinator<FixtureConfiguration, FixtureState, FixtureView>>.Instance
        );
        var gameplay = new GameGameplay<FixtureConfiguration, FixtureState, FixtureView>(
            rules,
            history,
            gate,
            envelopes,
            projection,
            new RewindExecution<FixtureState>(
                rules.Processor,
                history,
                db,
                TimeProvider.System,
                new TablierMetrics(meterFactory)
            ),
            NullLogger<GameGameplay<FixtureConfiguration, FixtureState, FixtureView>>.Instance
        );
        var membership = new GameMembership<FixtureConfiguration, FixtureState, FixtureView>(
            rules,
            history,
            gate,
            db,
            hub,
            sessions,
            new GameMemberRevocation(sessions, hub, TimeProvider.System, NullLogger<GameMemberRevocation>.Instance),
            TimeProvider.System,
            gameplay,
            envelopes,
            NullLogger<GameMembership<FixtureConfiguration, FixtureState, FixtureView>>.Instance
        );
        return new MeteredGameEngine<FixtureConfiguration, FixtureState, FixtureView>(
            membership,
            gameplay,
            new TablierMetrics(meterFactory),
            TimeProvider.System
        );
    }

    private protected static GameRules<FixtureConfiguration, FixtureState, FixtureView> CreateRules() =>
        new(new FixtureConfigurator(), new FixtureStateProcessor(), new FixtureViewProjector());

    private protected sealed record Run(
        ApplicationDbContext Db,
        ServiceProvider Provider,
        IGameEngine Engine,
        GameSessions Sessions,
        Guid GameId,
        GameConnection Connection,
        string Joiner,
        string Code,
        JoinFailure Failure,
        RecordingGroups Groups,
        RecordingClients Clients,
        IConnectionMultiplexer Redis,
        FailingCache Cache,
        CommandRecorder Commands
    ) : IAsyncDisposable
    {
        public Task<MemberSnapshot?> GetSnapshot(GameConnection connection) =>
            Engine.GetSnapshot(connection, knownState: null);

        private async Task<KnownState> GetKnownState()
        {
            var snapshot = await GetSnapshot(Connection);
            Assert.NotNull(snapshot);
            var envelope = snapshot.Envelope;
            return new KnownState(envelope.SyncId, envelope.Version, envelope.Engine.GameVersion);
        }

        public async Task<MemberCommandRefusal?> RemoveMember(GameConnection connection, string member) =>
            await Engine.RemoveMember(connection, member, await GetKnownState());

        public async Task<MemberCommandRefusal?> SetMemberCount(GameConnection connection, int count) =>
            await Engine.SetMemberCount(connection, count, await GetKnownState());

        public async Task<int> Execute(GameConnection connection, string action) =>
            await Engine.Execute(connection, action, await GetKnownState());

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Provider.DisposeAsync();
            await Redis.DisposeAsync();
        }
    }

    private protected sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public bool RejectReads { get; set; }
        public bool RejectReconstruction { get; set; }
        public bool VerificationSnapshotRead { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(command.CommandText);
            if (RejectReads)
                throw new InvalidOperationException("Injected verification failure.");
            if (RejectReconstruction && command.CommandText.Contains("\"GameSnapshots\"", StringComparison.Ordinal))
            {
                if (VerificationSnapshotRead)
                    throw new InvalidOperationException("Unexpected reconstruction after verification.");
                VerificationSnapshotRead = true;
            }
            return ValueTask.FromResult(result);
        }
    }

    private protected sealed class FailingCache(
        IGameStateCache<FixtureState> inner,
        ApplicationDbContext db,
        RecordingClients clients
    ) : IGameStateCache<FixtureState>
    {
        public bool FailWrites { get; set; }
        public bool FailRemovals { get; set; }
        public int Removals { get; private set; }
        public bool WroteInsideTransaction { get; private set; }

        public Task<GameEnvelope<FixtureState>?> Read(Guid gameId, CancellationToken ct = default) =>
            inner.Read(gameId, ct);

        public Task Write(Guid gameId, GameEnvelope<FixtureState> state, CancellationToken ct = default)
        {
            WroteInsideTransaction |= db.Database.CurrentTransaction is not null;
            clients.Events.Add("write");
            return FailWrites
                ? throw new InvalidOperationException("Injected cache failure.")
                : inner.Write(gameId, state, ct);
        }

        public Task Remove(Guid gameId, CancellationToken ct = default)
        {
            Removals++;
            return FailRemovals
                ? throw new InvalidOperationException("Injected cache eviction failure.")
                : inner.Remove(gameId, ct);
        }
    }

    private protected sealed class RecordingHub(RecordingClients clients, RecordingGroups groups)
        : IHubContext<GameHub, IGameClient>
    {
        public IHubClients<IGameClient> Clients => clients;
        public IGroupManager Groups => groups;
    }

    private protected sealed class RecordingClients(IHubClients<IGameClient> inner) : IHubClients<IGameClient>
    {
        public int StateChanges { get; set; }
        public int Exits { get; set; }
        public int Resets { get; set; }
        public List<string> Events { get; } = [];
        public Func<Task>? BeforeExit { get; set; }
        public Func<EnvelopeDelta, Task>? OnStateChanged { get; set; }
        public IGameClient All => inner.All;

        public IGameClient AllExcept(IReadOnlyList<string> excludedConnectionIds) =>
            inner.AllExcept(excludedConnectionIds);

        public IGameClient Client(string connectionId) => inner.Client(connectionId);

        public IGameClient Clients(IReadOnlyList<string> connectionIds) => inner.Clients(connectionIds);

        public IGameClient Group(string groupName) => new RecordingClient(inner.Group(groupName), this);

        public IGameClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) =>
            inner.GroupExcept(groupName, excludedConnectionIds);

        public IGameClient Groups(IReadOnlyList<string> groupNames) => inner.Groups(groupNames);

        public IGameClient User(string userId) => inner.User(userId);

        public IGameClient Users(IReadOnlyList<string> userIds) => inner.Users(userIds);
    }

    private protected sealed class RecordingClient(IGameClient inner, RecordingClients recording) : IGameClient
    {
        public async Task EnvelopeChanged(EnvelopeDelta delta)
        {
            recording.StateChanges++;
            recording.Events.Add("state");
            if (recording.OnStateChanged is not null)
                await recording.OnStateChanged(delta);
            await inner.EnvelopeChanged(delta);
        }

        public Task ResetRequired()
        {
            recording.Resets++;
            return inner.ResetRequired();
        }

        public async Task Exit(ExitReason reason)
        {
            recording.Exits++;
            if (recording.BeforeExit is not null)
                await recording.BeforeExit();
            await inner.Exit(reason);
        }
    }

    private protected sealed class RecordingGroups(IGroupManager inner) : IGroupManager
    {
        public List<(string Connection, string Group)> Removals { get; } = [];

        public Task AddToGroupAsync(
            string connectionId,
            string groupName,
            CancellationToken cancellationToken = default
        ) => inner.AddToGroupAsync(connectionId, groupName, cancellationToken);

        public Task RemoveFromGroupAsync(
            string connectionId,
            string groupName,
            CancellationToken cancellationToken = default
        )
        {
            Removals.Add((connectionId, groupName));
            return inner.RemoveFromGroupAsync(connectionId, groupName, cancellationToken);
        }
    }

    private protected sealed class JoinFailure : DbTransactionInterceptor, ISaveChangesInterceptor
    {
        public bool FailAppend { get; set; }
        public bool FailCommit { get; set; }
        public bool FailAfterCommit { get; set; }
        public Func<Task>? AfterCommit { get; set; }
        public int CommitAttempts { get; private set; }
        public Func<Task>? BeforeRollback { get; set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (FailAfterCommit)
            {
                FailAfterCommit = false;
                if (AfterCommit is not null)
                    await AfterCommit();
                throw new PostgresException(
                    "Injected lost acknowledgement.",
                    "ERROR",
                    "ERROR",
                    PostgresErrorCodes.SerializationFailure
                );
            }
        }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                FailAppend
                && eventData.Context!.ChangeTracker.Entries<GameStep>().Any(entry => entry.State == EntityState.Added)
            )
                throw new InvalidOperationException("Injected history append failure.");
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            CommitAttempts++;
            if (FailCommit)
            {
                FailCommit = false;
                if (BeforeRollback is not null)
                    await BeforeRollback();
                throw new PostgresException(
                    "Injected rollback.",
                    "ERROR",
                    "ERROR",
                    PostgresErrorCodes.SerializationFailure
                );
            }
            return result;
        }
    }
}
