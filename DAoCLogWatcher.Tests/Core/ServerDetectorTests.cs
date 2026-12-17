using DAoCLogWatcher.Core;
using DAoCLogWatcher.Core.Models;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.Core;

public sealed class ServerDetectorTests
{
	[Fact]
	public void Fresh_ReturnsEdenWithoutEvidence()
	{
		var detector = new ServerDetector();

		detector.Server.Should().Be(GameServer.Eden);
		detector.HasEvidence.Should().BeFalse();
	}

	[Theory]
	// chat.log 8137015: Blackthorn writes XP grants as an inline comma-grouped breakdown.
	[InlineData("[19:27:54] You get 477,521,510 XP ( 434,110,464 base XP )")]
	// chat.log 8137015 / 8137192: breakdown with bonus terms.
	[InlineData("[19:30:54] You get 4,733,176 XP ( 1,400,680 base XP + 55% camp bonus + 40% group size bonus + 5% guild bonus + 40% zone/keep bonus + 28% realm standing bonus )")]
	// chat.log 8137017: rested bonus reward lines only exist on Blackthorn.
	[InlineData("[19:27:54] You receive an additional 57 realm points from your rested bonus!")]
	[InlineData("[19:27:54] You receive an additional 14 bounty points from your rested bonus!")]
	// chat.log 8137021: war efforts reward marker.
	[InlineData("[19:27:54] Your war efforts have been rewarded with experience and realm points!")]
	// chat.log 8137185: contribution points reward marker.
	[InlineData("[19:30:34] Your war efforts have been rewarded with 25 contribution points.")]
	public void Observe_BlackthornMarker_ScoresBlackthorn(string line)
	{
		var detector = new ServerDetector();

		detector.Observe(line);

		detector.HasEvidence.Should().BeTrue();
		detector.Server.Should().Be(GameServer.Blackthorn);
	}

	[Theory]
	// chat.log 8026992: Eden confirms kills with a grouped XP total line.
	[InlineData("[21:18:41] You gain a total of 10,464,332 experience points.")]
	// chat.log 8026953: Eden battle tick reason lines.
	[InlineData("[21:18:34] You get 200 realm points from a Minor Battle Tick for your efforts!")]
	// RealmPointParserTests-sourced Eden timed mission payout line.
	[InlineData("[08:44:48] Patrol Hunt completed. Earned 175 RP, 17 BP and 20 Buff XP.")]
	public void Observe_EdenMarker_ScoresEden(string line)
	{
		var detector = new ServerDetector();

		detector.Observe(line);
		// One Eden line is already Eden; the point is that evidence exists and stays Eden.
		detector.HasEvidence.Should().BeTrue();
		detector.Server.Should().Be(GameServer.Eden);
	}

	[Fact]
	public void Observe_MajorityOfMarkerType_Wins()
	{
		var detector = new ServerDetector();

		// Two Blackthorn lines (8137015, 8137017) against one Eden line (8026992).
		detector.Observe("[21:18:41] You gain a total of 10,464,332 experience points.");
		detector.Observe("[19:27:54] You get 477,521,510 XP ( 434,110,464 base XP )");
		detector.Observe("[19:27:54] You receive an additional 57 realm points from your rested bonus!");

		detector.Server.Should().Be(GameServer.Blackthorn);
	}

	[Theory]
	// Quoted chat may mention marker phrases and must never count as evidence.
	[InlineData("[19:28:00] [Party] Whitecrow: \"i got the rested bonus and war efforts today\"")]
	[InlineData("[20:44:28] @@[BattleGroup] Giosakis: \"contribution points are up\"")]
	public void Observe_QuotedText_IsIgnored(string line)
	{
		var detector = new ServerDetector();

		detector.Observe(line);

		detector.HasEvidence.Should().BeFalse();
		detector.Server.Should().Be(GameServer.Eden);
	}

	[Theory]
	// Neutral lines: identical shapes on both servers (combat, RP gain, session markers).
	[InlineData("[10:42:40] You attack the huldu outcast with your hammer and hit for 4 damage!")]
	[InlineData("[19:30:34] You get 75 realm points!")]
	[InlineData("[21:18:41] You get 5 bounty points!")]
	[InlineData("")]
	[InlineData("   ")]
	public void Observe_NeutralLine_AddsNoEvidence(string line)
	{
		var detector = new ServerDetector();

		detector.Observe(line);

		detector.HasEvidence.Should().BeFalse();
	}

	[Fact]
	public void Observe_ChatLogOpenedResetsEvidence()
	{
		var detector = new ServerDetector();

		detector.Observe("[19:27:54] You receive an additional 57 realm points from your rested bonus!");
		detector.Server.Should().Be(GameServer.Blackthorn);

		detector.Observe("*** Chat Log Opened: Thu Nov 26 21:17:17 2026");

		detector.HasEvidence.Should().BeFalse();
		detector.Server.Should().Be(GameServer.Eden);

		detector.Observe("[21:18:41] You gain a total of 10,464,332 experience points.");
		detector.Server.Should().Be(GameServer.Eden);
	}

	[Fact]
	public void Reset_ClearsEvidence()
	{
		var detector = new ServerDetector();
		detector.Observe("[19:27:54] You get 477,521,510 XP ( 434,110,464 base XP )");

		detector.Reset();

		detector.HasEvidence.Should().BeFalse();
		detector.Server.Should().Be(GameServer.Eden);
	}
}
