using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using Tablier.Engine.Execution.Contracts;

namespace Tablier.Games.Sessions;

#pragma warning disable MA0048
public readonly record struct SessionChange(GameSession? Session, bool MemberPresenceChanged);
#pragma warning restore MA0048

public sealed partial class GameSessions
{
    public const string MeterName = "Tablier.GameSessions";

    private const string InviteCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly ConcurrentDictionary<Guid, GameSession> _sessions = new();
    private readonly ConcurrentDictionary<GameConnection, Action> _admissions = new();
    private readonly Histogram<int> _playersHistogram;
    private readonly Histogram<double> _durationHistogram;
    private readonly Func<string> _generateInviteCode;
    private readonly Lock _inviteCodeLock = new();
    private readonly ILogger<GameSessions> _logger;

    public GameSessions(
        IMeterFactory meterFactory,
        ILogger<GameSessions> logger,
        Func<string>? generateInviteCode = null
    )
    {
        _logger = logger;
        var meter = meterFactory.Create(MeterName);
        _playersHistogram = meter.CreateHistogram<int>("ahlcg.game_sessions.players", unit: "{player}");
        _durationHistogram = meter.CreateHistogram<double>("ahlcg.game_sessions.duration", unit: "s");
        meter.CreateObservableGauge("ahlcg.game_sessions.active", () => _sessions.Count, unit: "{session}");
        _generateInviteCode = generateInviteCode ?? GenerateInviteCode;
    }

    private static string GenerateInviteCode() => RandomNumberGenerator.GetString(InviteCodeAlphabet, 6);

    public GameSession? Find(Guid gameId) => _sessions.GetValueOrDefault(gameId);

    internal IReadOnlyList<Guid> FindGamesForMember(string member) =>
        _sessions.Where(entry => entry.Value.Connections.ContainsKey(member)).Select(entry => entry.Key).ToList();

    public int Count => _sessions.Count;

    public SessionChange Join(Guid gameId, string userId, string connectionId, DateTimeOffset startedAt)
    {
        while (true)
        {
            if (_sessions.TryGetValue(gameId, out var observed))
            {
                var alreadyPresent = observed.Connections.TryGetValue(userId, out var existingConnections);
                var memberConnections = alreadyPresent
                    ? existingConnections!.Add(connectionId)
                    : ImmutableHashSet.Create(connectionId);
                var connections = observed.Connections.SetItem(userId, memberConnections);
                var next = observed with
                {
                    Connections = connections,
                    PeakMemberCount = Math.Max(observed.PeakMemberCount, connections.Count),
                };

                if (_sessions.TryUpdate(gameId, next, observed))
                    return new SessionChange(next, !alreadyPresent);
            }
            else
            {
                var connections = ImmutableDictionary<string, ImmutableHashSet<string>>.Empty.Add(
                    userId,
                    ImmutableHashSet.Create(connectionId)
                );
                var session = new GameSession(startedAt, connections, PeakMemberCount: 1);

                if (_sessions.TryAdd(gameId, session))
                {
                    LogSessionStarted(_logger, gameId);
                    return new SessionChange(session, MemberPresenceChanged: true);
                }
            }
        }
    }

    public SessionChange Leave(Guid gameId, string userId, string connectionId, DateTimeOffset now)
    {
        while (true)
        {
            if (TryLeave(gameId, userId, connectionId, now, out var change))
                return change;
        }
    }

    private bool TryLeave(Guid gameId, string userId, string connectionId, DateTimeOffset now, out SessionChange change)
    {
        change = default;

        if (!_sessions.TryGetValue(gameId, out var observed))
        {
            change = new SessionChange(Session: null, MemberPresenceChanged: false);
            return true;
        }

        if (!observed.Connections.TryGetValue(userId, out var memberConnections))
        {
            change = new SessionChange(observed, MemberPresenceChanged: false);
            return true;
        }

        var remaining = memberConnections.Remove(connectionId);
        var memberLeft = remaining.Count == 0;
        var connections = memberLeft
            ? observed.Connections.Remove(userId)
            : observed.Connections.SetItem(userId, remaining);

        if (connections.Count == 0)
            return TryEndSession(gameId, observed, now, memberLeft, out change);

        var next = observed with { Connections = connections };
        if (!_sessions.TryUpdate(gameId, next, observed))
            return false;

        change = new SessionChange(next, memberLeft);
        return true;
    }

    private bool TryEndSession(
        Guid gameId,
        GameSession observed,
        DateTimeOffset now,
        bool memberLeft,
        out SessionChange change
    )
    {
        change = default;
        if (!_sessions.TryRemove(KeyValuePair.Create(gameId, observed)))
            return false;

        var duration = now - observed.StartedAt;
        _playersHistogram.Record(observed.PeakMemberCount);
        _durationHistogram.Record(duration.TotalSeconds);
        LogSessionEnded(_logger, gameId, observed.PeakMemberCount, duration);
        change = new SessionChange(Session: null, memberLeft);
        return true;
    }

    public bool Admit(GameConnection connection, Action abort) => _admissions.TryAdd(connection, abort);

    public bool IsAdmitted(GameConnection connection) => _admissions.ContainsKey(connection);

    public bool Revoke(GameConnection connection, out Action? abort) => _admissions.TryRemove(connection, out abort);

    public Guid? FindByInviteCode(string code)
    {
        foreach (var (gameId, session) in _sessions)
        {
            if (session.InviteCode == code)
                return gameId;
        }

        return null;
    }

    public GameSession? SyncInviteCode(Guid gameId, int memberCount, int intendedPlayersCount)
    {
        while (true)
        {
            if (TrySyncInviteCode(gameId, memberCount, intendedPlayersCount, out var result))
                return result;
        }
    }

    private bool TrySyncInviteCode(Guid gameId, int memberCount, int intendedPlayersCount, out GameSession? result)
    {
        result = null;

        if (!_sessions.TryGetValue(gameId, out var observed))
            return true;

        var wantsCode = memberCount < intendedPlayersCount;
        if (wantsCode == (observed.InviteCode is not null))
        {
            result = observed;
            return true;
        }

        return wantsCode
            ? TryAssignInviteCode(gameId, observed, out result)
            : TryClearInviteCode(gameId, observed, out result);
    }

    private bool TryAssignInviteCode(
        Guid gameId,
        GameSession observed,
        out GameSession? result,
        string? excludedCode = null
    )
    {
        lock (_inviteCodeLock)
        {
            string code;
            do
            {
                code = _generateInviteCode();
            } while (code == excludedCode || FindByInviteCode(code) is not null);

            var next = observed with { InviteCode = code };
            if (!_sessions.TryUpdate(gameId, next, observed))
            {
                result = null;
                return false;
            }

            LogInviteCodeOpened(_logger, gameId);
            result = next;
            return true;
        }
    }

    private bool TryClearInviteCode(Guid gameId, GameSession observed, out GameSession? result)
    {
        var next = observed with { InviteCode = null };
        if (!_sessions.TryUpdate(gameId, next, observed))
        {
            result = null;
            return false;
        }

        LogInviteCodeClosed(_logger, gameId);
        result = next;
        return true;
    }

    public GameSession? RotateInviteCode(Guid gameId, int memberCount, int intendedPlayersCount)
    {
        string? previousCode;
        while (true)
        {
            if (!_sessions.TryGetValue(gameId, out var observed))
                return null;
            previousCode = observed.InviteCode;
            if (TryClearInviteCode(gameId, observed, out _))
                break;
        }

        while (true)
        {
            if (!_sessions.TryGetValue(gameId, out var observed))
                return null;
            if (memberCount >= intendedPlayersCount)
                return observed;
            if (TryAssignInviteCode(gameId, observed, out var assigned, previousCode))
                return assigned;
        }
    }

    [LoggerMessage(LogLevel.Information, "Session for game {GameId} started")]
    private static partial void LogSessionStarted(ILogger logger, Guid gameId);

    [LoggerMessage(
        LogLevel.Information,
        "Session for game {GameId} ended after {Duration} with at most {PeakMemberCount} members online"
    )]
    private static partial void LogSessionEnded(ILogger logger, Guid gameId, int peakMemberCount, TimeSpan duration);

    [LoggerMessage(LogLevel.Debug, "Invite code opened for game {GameId}")]
    private static partial void LogInviteCodeOpened(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Debug, "Invite code closed for game {GameId}")]
    private static partial void LogInviteCodeClosed(ILogger logger, Guid gameId);
}
