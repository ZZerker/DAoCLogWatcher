using System.Text.RegularExpressions;
using DAoCLogWatcher.Core.Models;

namespace DAoCLogWatcher.Core;

public static class CharacterDiscoveryService
{
	// Profile ini names carry one or more trailing numeric groups: Eden uses "Name-41" (server id),
	// Blackthorn uses "Azgrim-5-1" (server + profile number). Strip every trailing group.
	private static readonly Regex ServerSuffixRegex = new(@"(-\d+)+$", RegexOptions.CultureInvariant|RegexOptions.Compiled);

	public static IReadOnlyList<string> GetCharacterNames()
	{
		return GetCharacterNames(GameServer.Eden);
	}

	public static IReadOnlyList<string> GetCharacterNames(GameServer server)
	{
		return GetCharacterNames(GetProfilePath(server));
	}

	public static IReadOnlyList<string> GetCharacterNames(string profilePath)
	{
		if(!Directory.Exists(profilePath))
		{
			return [];
		}

		return Directory.EnumerateFiles(profilePath, "*.ini").Select(f => ServerSuffixRegex.Replace(Path.GetFileNameWithoutExtension(f), string.Empty)).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).
		                 Order(StringComparer.OrdinalIgnoreCase).ToList();
	}

	/// <summary>The game's per-server profile folder under %AppData% (contains the character .ini files).</summary>
	public static string GetProfilePath(GameServer server)
	{
		var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
		var folder = server == GameServer.Blackthorn?"Blackthorn":"eden";
		return Path.Combine(appData, "Electronic Arts", "Dark Age of Camelot", folder);
	}
}
