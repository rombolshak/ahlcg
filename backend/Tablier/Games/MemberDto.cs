namespace Tablier.Games;

public sealed record MemberDto(string UserId, string? UserName, bool IsAnonymous, bool IsOnline);
