using System.Text.Json.Nodes;
using Json.Patch;

namespace Tablier.Engine.Execution.Contracts;

public sealed record MemberState(int Version, JsonNode View, IReadOnlyDictionary<string, JsonPatch> Actions);
