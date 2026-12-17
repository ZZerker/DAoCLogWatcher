namespace DAoCLogWatcher.Core.Models;

public sealed record KillEvent
{
	public required TimeOnly Timestamp { get; init; }

	public required string Victim { get; init; }

	public required string Killer { get; init; }

	/// <summary>
	/// Frontier zone from the broadcast's "in {zone}." suffix. Blackthorn omits the suffix on
	/// some kill broadcasts, so this can be null; zone-scoped consumers must handle that.
	/// </summary>
	public required string? Zone { get; init; }

	/// <summary>True when the victim is a known keep/frontier NPC rather than a player.</summary>
	public bool IsNpc { get; init; }
}
