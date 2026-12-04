namespace Tablier.Engine.Execution.Contracts;

public sealed record MemberDto(string UserId, string? UserName, bool IsAnonymous, bool IsOnline);
