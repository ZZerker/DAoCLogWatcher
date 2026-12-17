using System.Text.RegularExpressions;
using DAoCLogWatcher.Core.Models;

namespace DAoCLogWatcher.Core;

/// <summary>
/// Decides which server produced a stream of chat.log lines from format evidence alone:
/// line shapes that exist on exactly one of the supported servers. Feed every line of the
/// watched session through <see cref="Observe"/>; the server with the most evidence wins.
/// While evidence is absent or tied the result stays <see cref="GameServer.Eden"/>, the
/// historical default, so a session that has not produced a marker line yet parses as Eden.
/// A new <c>*** Chat Log Opened:</c> marker clears all evidence.
/// </summary>
public sealed partial class ServerDetector
{
	private int edenScore;
	private int blackthornScore;

	public GameServer Server => this.blackthornScore > this.edenScore?GameServer.Blackthorn:GameServer.Eden;

	/// <summary>True once at least one server-specific marker line has been seen.</summary>
	public bool HasEvidence => this.edenScore+this.blackthornScore > 0;

	public void Reset()
	{
		this.edenScore = 0;
		this.blackthornScore = 0;
	}

	public void Observe(string line)
	{
		if(string.IsNullOrWhiteSpace(line))
		{
			return;
		}

		if(ChatLogOpenedRegex().IsMatch(line))
		{
			this.Reset();
			return;
		}

		// Player chat may quote any marker phrase ("war efforts", "rested bonus", ...),
		// so quoted text never counts as evidence.
		if(line.Contains('"'))
		{
			return;
		}

		if(IsBlackthornMarker(line))
		{
			this.blackthornScore++;
			return;
		}

		if(IsEdenMarker(line))
		{
			this.edenScore++;
		}
	}

	// Blackthorn writes XP grants as an inline breakdown ("You get 477,521,510 XP ( 434,110,464 base XP )"),
	// and has rested-bonus reward lines, war-effort/contribution reward lines, none of which Eden emits.
	private static bool IsBlackthornMarker(string line)
	{
		return XpBreakdownRegex().IsMatch(line)||line.Contains("from your rested bonus")||line.Contains("war efforts have been rewarded")||line.Contains("contribution points");
	}

	// Eden confirms kills with "You gain a total of N experience points.", names battle ticks
	// in the RP reason line, and pays timed missions as "X completed. Earned N RP ... Buff XP."
	private static bool IsEdenMarker(string line)
	{
		return (line.Contains("You gain a total of")&&line.Contains("experience points"))||line.Contains("Battle Tick for your efforts")||(line.Contains(". Earned")&&line.Contains("Buff XP"));
	}

	[GeneratedRegex(@"^\*\*\* Chat Log Opened: ", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex ChatLogOpenedRegex();

	[GeneratedRegex(@"^\[\d{2}:\d{2}:\d{2}\] You get [\d,]+ XP \(", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex XpBreakdownRegex();
}
