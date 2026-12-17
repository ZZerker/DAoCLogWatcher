using System;

namespace DAoCLogWatcher.UI.Services;

/// <summary>
/// Live state of one Blackthorn frontier keep, as published by the herald site.
/// <paramref name="OwnerRealm"/> uses the herald realm ids: 1 = Albion, 2 = Midgard,
/// 3 = Hibernia, 0 = unclaimed/none. <paramref name="CapturedUnix"/> is the capture epoch in
/// seconds (0 when the keep has never been captured since the realm held it).
/// </summary>
public sealed record BlackthornKeepState(
		int KeepId,
		string Name,
		int OwnerRealm,
		string? Guild,
		long CapturedUnix,
		bool UnderSiege)
{
	/// <summary>Herald realm id to display name (0 means no realm claims the keep).</summary>
	public static string RealmName(int realm)
	{
		return Realms.NameOf(realm) ?? "Unclaimed";
	}
}

/// <summary>
/// A server-wide player death from the herald's <c>player_death</c> socket message. Game coordinates
/// are absolute DAoC coordinates; convert them onto the site collage with
/// <see cref="BlackthornHeraldService.TryGameToSvg"/>. <paramref name="VictimRealmPoints"/> is the
/// victim's total realm points, which the site uses to scale its death dots.
/// </summary>
public sealed record BlackthornDeath(
		string Victim,
		string Killer,
		int ZoneId,
		int GameX,
		int GameY,
		int VictimRealmPoints,
		DateTime ReceivedAtUtc);

/// <summary>
/// One of the six relics resting on a frontier keep pad, seeded from the static /keeps page.
/// <paramref name="OriginRealm"/> is the relic's own realm (herald ids 1-3), <paramref name="Type"/>
/// is 0 = Strength, 1 = Power, and <paramref name="KeepId"/> the keep whose row displays it.
/// A relic held at its own realm's home keep and an unlisted (in-transit) relic both appear here
/// only via their seed rows; the socket never pushes relic moves, so positions are last-known.
/// </summary>
public sealed record BlackthornRelicPlacement(int OriginRealm, int Type, int KeepId);

/// <summary>Everything the static /keeps HTML page seeds: current ownership, relic pads, DF owner.</summary>
public sealed record BlackthornSeedResult(
		System.Collections.Generic.List<BlackthornKeepState> Keeps,
		System.Collections.Generic.List<BlackthornRelicPlacement> Relics,
		string? DarknessFallsOwner);
