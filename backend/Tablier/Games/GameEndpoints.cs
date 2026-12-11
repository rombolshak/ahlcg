using System.Security.Claims;
using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Tablier.Auth;
using Tablier.Data;
using Tablier.Engine;
using Tablier.Engine.Execution.Contracts;

namespace Tablier.Games;

public static class GameEndpoints
{
    [PublicAPI]
    public record CreateGameRequest(JsonElement Configuration);

    [PublicAPI]
    public record JoinGameRequest(string Code);

    [PublicAPI]
    public record GameDto(
        Guid Id,
        DateTimeOffset CreatedAt,
        DateTimeOffset LastPlayedAt,
        DateTimeOffset? CompletedAt,
        JsonElement Configuration
    );

    public static RouteGroupBuilder MapGameEndpoints(this RouteGroupBuilder group)
    {
        group.WithDescription("Game creation and lifecycle.");
        MapCreateGame(group);
        MapJoinGame(group);
        MapGetRecentGames(group);
        MapGetArchivedGames(group);
        MapGetLatestGame(group);
        return group;
    }

    private static void MapCreateGame(RouteGroupBuilder group)
    {
        group
            .MapPost("", CreateGame)
            .RequireAuthorization()
            .WithDescription(
                "Creates a new game owned by the calling user. "
                    + "The configuration payload is stored in a jsonb column and handed back unchanged. The engine never "
                    + "inspects it, but the game's rules module reads it: omitting it, or sending one the rules cannot "
                    + "read, yields a 400 with ConfigurationRequired or ConfigurationUnreadable in errors.Configuration and nothing is saved. Creation also begins the game's history at version 0. "
                    + "createdAt and lastPlayedAt are equal on creation. "
                    + "Requires an Idempotency-Key header; repeating the same key for the same user "
                    + "returns the game created the first time instead of creating a new one, while the same key from a "
                    + "different user creates a separate game. A unique index on (OwnerId, IdempotencyKey) enforces this, "
                    + "not a check-then-insert."
            )
            .Produces(StatusCodes.Status401Unauthorized);
    }

    private static void MapJoinGame(RouteGroupBuilder group)
    {
        group
            .MapPost("join", JoinGame)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimits.JoinPolicy)
            .WithDescription(
                "Redeems an invite code (#527) into a membership of the game whose session holds it. The code is "
                    + "uppercased before lookup and matched against live sessions only — one with no live session behind "
                    + "it, whether because it never existed, is malformed, or the session it belonged to has ended, reads "
                    + "as unknown. Idempotent: a caller who is already a member gets that game back unchanged rather than "
                    + "a duplicate row or an error, which is what lets the same code double as a resume link. Unknown, "
                    + "malformed and expired codes return 404 with code UnusableInvite. A live invite for a full game "
                    + "returns 409 with code GameFull. A join that fills the last seat clears the session's "
                    + "invite code in the same request — no reconnect or disconnect needed to notice. Throttled per "
                    + "account; exceeding it returns 429. A join that adds a membership also commits a step adding the member to "
                    + "the game's state; connected members receive an EnvelopeChanged containing the roster, game and "
                    + "invite changes together. Never reads or writes "
                    + "Configuration."
            )
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status429TooManyRequests);
    }

    private static void MapGetRecentGames(RouteGroupBuilder group)
    {
        group
            .MapGet("recent", GetRecentGames)
            .RequireAuthorization()
            .WithDescription(
                "Lists the games the calling user is a member of: every game still in progress, most recently "
                    + "played first, followed by the 2 most recently completed. "
                    + "Membership is a GameMember row, never Game.OwnerId: a game the caller created but is not a member "
                    + "of is absent, and a game the caller joined but did not create is present. "
                    + "lastPlayedAt is the caller's own last play, not the game's, so two members of one game can see "
                    + "different values for it; the active games are ordered by that lastPlayedAt, while the completed "
                    + "games are ordered by Game.CompletedAt instead and always sort after every active game. "
                    + "Each configuration payload is opaque and returned exactly as stored."
            )
            .Produces(StatusCodes.Status401Unauthorized);
    }

    private static void MapGetArchivedGames(RouteGroupBuilder group)
    {
        group
            .MapGet("archive", GetArchivedGames)
            .RequireAuthorization()
            .WithDescription(
                "Lists every completed game the calling user is a member of, ordered by Game.CompletedAt "
                    + "descending — most recently completed first. "
                    + "Membership is a GameMember row, never Game.OwnerId: a game the caller created but is not a member "
                    + "of is absent, and a game the caller joined but did not create is present. "
                    + "Each configuration payload is opaque and returned exactly as stored."
            )
            .Produces(StatusCodes.Status401Unauthorized);
    }

    private static void MapGetLatestGame(RouteGroupBuilder group)
    {
        group
            .MapGet("latest", GetLatestGame)
            .RequireAuthorization()
            .WithDescription(
                "Returns the most recently played game that is not completed, for callers that need one game and "
                    + "nothing else. Membership is a GameMember row, never Game.OwnerId, and lastPlayedAt is the "
                    + "caller's own last play, not the game's. completedAt is null for a game that is not completed. "
                    + "A caller who is a member of no active game gets 204, not 404: having nothing to resume is a "
                    + "normal state, not a missing resource."
            )
            .Produces(StatusCodes.Status401Unauthorized);
    }

    internal static async Task<Results<Ok<GameDto>, ValidationProblem, UnauthorizedHttpResult>> CreateGame(
        ClaimsPrincipal principal,
        UserManager<AppUser> userManager,
        [FromHeader(Name = "Idempotency-Key")] string idempotencyKey,
        CreateGameRequest request,
        IGameEngine engine,
        CancellationToken ct = default
    )
    {
        var user = await userManager.GetUserAsync(principal);
        if (user is null)
            return TypedResults.Unauthorized();

        var result = await engine.Create(user.Id, idempotencyKey, request.Configuration, ct);
        return result switch
        {
            CreateGameResult.Created created => TypedResults.Ok(
                new GameDto(
                    created.Game.Id,
                    created.Game.CreatedAt,
                    created.Game.LastPlayedAt,
                    created.Game.CompletedAt,
                    created.Game.Configuration.RootElement.Clone()
                )
            ),
            CreateGameResult.InvalidConfiguration invalid => TypedResults.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    [nameof(CreateGameRequest.Configuration)] =
                    [
                        invalid.IsMissing ? "ConfigurationRequired" : "ConfigurationUnreadable",
                    ],
                }
            ),
        };
    }

    internal static async Task<Results<Ok<GameDto>, ProblemHttpResult, UnauthorizedHttpResult>> JoinGame(
        ClaimsPrincipal principal,
        UserManager<AppUser> userManager,
        JoinGameRequest request,
        IGameEngine engine,
        CancellationToken ct = default
    )
    {
        var user = await userManager.GetUserAsync(principal);
        if (user is null)
            return TypedResults.Unauthorized();

        var result = await engine.Join(user.Id, request.Code, ct);
        return result switch
        {
            JoinGameResult.Joined joined => TypedResults.Ok(ToDto(joined.Membership)),
            JoinGameResult.UnusableInvite => TypedResults.Problem(
                extensions: new Dictionary<string, object?> { ["code"] = "UnusableInvite" },
                statusCode: StatusCodes.Status404NotFound
            ),
            JoinGameResult.GameFull => TypedResults.Problem(
                extensions: new Dictionary<string, object?> { ["code"] = "GameFull" },
                statusCode: StatusCodes.Status409Conflict
            ),
        };
    }

    public static async Task<Results<Ok<IReadOnlyList<GameDto>>, UnauthorizedHttpResult>> GetRecentGames(
        ClaimsPrincipal principal,
        UserManager<AppUser> userManager,
        ApplicationDbContext db
    )
    {
        var user = await userManager.GetUserAsync(principal);
        if (user is null)
            return TypedResults.Unauthorized();

        var active = await db
            .GameMembers.AsNoTracking()
            .Where(m => m.UserId == user.Id && m.Game!.CompletedAt == null)
            .Include(m => m.Game)
            .OrderByDescending(m => m.LastPlayedAt)
            .ToListAsync();

        var completed = await db
            .GameMembers.AsNoTracking()
            .Where(m => m.UserId == user.Id && m.Game!.CompletedAt != null)
            .Include(m => m.Game)
            .OrderByDescending(m => m.Game!.CompletedAt)
            .Take(2)
            .ToListAsync();

        IReadOnlyList<GameDto> games = active.Concat(completed).Select(ToDto).ToList();

        return TypedResults.Ok(games);
    }

    public static async Task<Results<Ok<IReadOnlyList<GameDto>>, UnauthorizedHttpResult>> GetArchivedGames(
        ClaimsPrincipal principal,
        UserManager<AppUser> userManager,
        ApplicationDbContext db
    )
    {
        var user = await userManager.GetUserAsync(principal);
        if (user is null)
            return TypedResults.Unauthorized();

        var memberships = await db
            .GameMembers.AsNoTracking()
            .Where(m => m.UserId == user.Id && m.Game!.CompletedAt != null)
            .Include(m => m.Game)
            .OrderByDescending(m => m.Game!.CompletedAt)
            .ToListAsync();

        IReadOnlyList<GameDto> games = memberships.Select(ToDto).ToList();

        return TypedResults.Ok(games);
    }

    public static async Task<Results<Ok<GameDto>, NoContent, UnauthorizedHttpResult>> GetLatestGame(
        ClaimsPrincipal principal,
        UserManager<AppUser> userManager,
        ApplicationDbContext db
    )
    {
        var user = await userManager.GetUserAsync(principal);
        if (user is null)
            return TypedResults.Unauthorized();

        var membership = await db
            .GameMembers.AsNoTracking()
            .Where(m => m.UserId == user.Id && m.Game!.CompletedAt == null)
            .Include(m => m.Game)
            .OrderByDescending(m => m.LastPlayedAt)
            .FirstOrDefaultAsync();

        if (membership is null)
            return TypedResults.NoContent();

        return TypedResults.Ok(ToDto(membership));
    }

    private static GameDto ToDto(GameMember membership) =>
        new(
            membership.Game!.Id,
            membership.Game.CreatedAt,
            membership.LastPlayedAt,
            membership.Game.CompletedAt,
            membership.Game.Configuration.RootElement.Clone()
        );
}
