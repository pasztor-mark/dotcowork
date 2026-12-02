using System.Text.Json;

namespace Dwa.Client.Mcp;

internal enum ElicitAction { Accept, Decline, Cancel, Unsupported, Failed, TimedOut }

internal sealed record ElicitResult(ElicitAction Action, JsonElement Content);

internal delegate Task<ElicitResult> Elicit(string message, JsonElement requestedSchema, CancellationToken ct);
