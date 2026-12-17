using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;

namespace DAoCLogWatcher.UI.Services;

/// <summary>
/// Parses the herald site's static <c>/keeps</c> HTML page into the seed state the live WebSocket
/// does not carry. The socket only pushes keep/siege/death deltas, never relic placement and never a
/// snapshot, so the ownership table plus the relic-on-pad titles are read from the server-rendered
/// page once at startup.
/// <para>
/// The markup is stable, id-keyed server output (see <c>extract-blackthorn-map.ps1</c> and the saved
/// capture); each keep row carries its own owning realm class, guild anchor and capture timestamp.
/// Parsing degrades gracefully: a row we cannot read is skipped rather than throwing.
/// </para>
/// </summary>
public static class BlackthornKeepsHtml
{
	private static readonly Regex RowRegex = new(
			"<tr id=\"keep-row-(?<id>\\d+)\" class=\"row-background (?<realm>\\w+)\">(?<body>.*?)</tr>",
			RegexOptions.Singleline | RegexOptions.Compiled);

	private static readonly Regex GuildRegex = new(
			"id=\"keep-guild-\\d+\">\\s*(?:<a[^>]*>(?<guild>[^<]+)</a>)?",
			RegexOptions.Singleline | RegexOptions.Compiled);

	private static readonly Regex TimeRegex = new(
			"id=\"keep-time-\\d+\"[^>]*data-timestamp=\"(?<ts>\\d+)\"",
			RegexOptions.Compiled);

	private static readonly Regex RelicRegex = new(
			"<title>(?<realm>\\w+) (?<type>Strength|Power) relic</title>",
			RegexOptions.Compiled);

	private static readonly Regex NameRegex = new(
			"id=\"keep-name-\\d+\">\\s*(?<name>[^<]+)",
			RegexOptions.Compiled);

	private static readonly Regex DarknessFallsRegex = new(
			"id=\"df-owner-row\"[^>]*class=\"[^\"]*row-background[^\"]*?(?<realm>Albion|Midgard|Hibernia)",
			RegexOptions.Compiled);

	/// <summary>
	/// Extracts current keep ownership, the relic-on-pad placement, and the Darkness Falls owner from
	/// a saved or freshly fetched <c>/keeps</c> page. Realm classes other than the three realms map to
	/// 0 (unclaimed).
	/// </summary>
	public static BlackthornSeedResult Parse(string html)
	{
		var keeps = new List<BlackthornKeepState>();
		var relics = new List<BlackthornRelicPlacement>();

		foreach(Match row in RowRegex.Matches(html))
		{
			if(!int.TryParse(row.Groups["id"].Value, out var keepId))
			{
				continue;
			}

			var realm = Realms.IdOf(row.Groups["realm"].Value);
			var body = row.Groups["body"].Value;

			var name = NameRegex.Match(body) is { Success: true } nameMatch?Clean(nameMatch.Groups["name"].Value):"";
			var guild = GuildRegex.Match(body) is { Success: true } guildMatch&&guildMatch.Groups["guild"].Success
					?Clean(guildMatch.Groups["guild"].Value)
					:null;
			var captured = 0L;
			var timeMatch = TimeRegex.Match(body);
			if(timeMatch.Success)
			{
				long.TryParse(timeMatch.Groups["ts"].Value, out captured);
			}

			keeps.Add(new BlackthornKeepState(keepId, name, realm, guild, captured, UnderSiege: false));

			// The relic icon cell sits inside the same row: a relic is "placed" when its title appears here.
			var relicMatch = RelicRegex.Match(body);
			if(relicMatch.Success)
			{
				var relicRealm = Realms.IdOf(relicMatch.Groups["realm"].Value);
				var type = string.Equals(relicMatch.Groups["type"].Value, "Power", StringComparison.Ordinal)?1:0;
				relics.Add(new BlackthornRelicPlacement(relicRealm, type, keepId));
			}
		}

		string? darknessFalls = null;
		var dfMatch = DarknessFallsRegex.Match(html);
		if(dfMatch.Success)
		{
			darknessFalls = dfMatch.Groups["realm"].Value;
		}

		return new BlackthornSeedResult(keeps, relics, darknessFalls);
	}

	private static string Clean(string s)
	{
		return WebUtility.HtmlDecode(s).Trim();
	}
}
