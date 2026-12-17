using System;
using DAoCLogWatcher.Core.Models;

namespace DAoCLogWatcher.UI.Services;

/// <summary>
/// Per-server player profile (herald) links. <see cref="ActiveServer"/> tracks the server
/// resolved by <c>MainWindowViewModel</c>; UI elements without DI access (log-row name buttons)
/// read through it.
/// </summary>
public static class HeraldLinks
{
	public static GameServer ActiveServer { get; set; } = GameServer.Eden;

	/// <summary>Profile URL for a player on a server, null when the server has no known site.</summary>
	public static string? PlayerProfileUrl(GameServer server, string playerName)
		=> server switch
		{
				GameServer.Eden => $"https://eden-daoc.net/herald?n=player&k={Uri.EscapeDataString(playerName)}",
				GameServer.Blackthorn => $"https://herald.blackthorn-daoc.com/stats/player/{Uri.EscapeDataString(playerName)}",
				_ => null
		};

	public static string? PlayerProfileUrl(string playerName)
	{
		return PlayerProfileUrl(ActiveServer, playerName);
	}
}
