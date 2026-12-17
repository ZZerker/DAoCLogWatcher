using DAoCLogWatcher.Core.Models;
using DAoCLogWatcher.Core.Parsing;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.Core.Parsing;

/// <summary>
/// Blackthorn siege installments: the announcement line opens a budget of flat hourly payments;
/// bare RP gains matching an open installment exactly classify as Siege, while kill adjacency and
/// confirmed markers always win.
/// </summary>
public sealed class SiegeInstallmentParserTests
{
	private const string Announcement = "[20:14:37] Siege of Caer Sursbrooke: you earned 600 realm points (base 600), paid in 10 hourly installments.";
	private const string AnnouncementDunCrauchon = "[20:20:00] Siege of Dun Crauchon: you earned 400 realm points (base 400), paid in 10 hourly installments.";

	// Feeds unrelated chatter until the pending bare RP entry flushes.
	private static RealmPointEntry? FlushWithChatter(RealmPointParser parser, string timestamp)
	{
		for(var i = 0; i < 8; i++)
		{
			if(parser.TryParse($"[{timestamp}] Unrelated chatter {i}", out var e))
			{
				return e;
			}
		}

		return null;
	}

	[Fact]
	public void Announcement_EmitsNothing_AndNextMatchingBareGainIsSiege()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out var announced).Should().BeFalse();
		announced.Should().BeNull();

		parser.TryParse("[21:15:02] You get 60 realm points!", out _).Should().BeFalse();
		var entry = FlushWithChatter(parser, "21:15:03");

		entry.Should().NotBeNull();
		entry!.Source.Should().Be(RealmPointSource.Siege);
		entry.SubSource.Should().Be("Caer Sursbrooke");
		entry.Points.Should().Be(60);
	}

	[Fact]
	public void WithoutAnnouncement_BareGainStaysMisc()
	{
		var parser = new RealmPointParser();
		parser.TryParse("[21:15:02] You get 60 realm points!", out _);
		var entry = FlushWithChatter(parser, "21:15:03");

		entry!.Source.Should().Be(RealmPointSource.Misc);
	}

	[Fact]
	public void AmountMismatch_StaysMisc_AndLeavesBudgetIntact()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);

		// 55 is not an installment of 60: stays Misc (could be an uncorrelated kill).
		parser.TryParse("[21:15:02] You get 55 realm points!", out _);
		FlushWithChatter(parser, "21:15:03")!.Source.Should().Be(RealmPointSource.Misc);

		// The 60-unit budget is untouched: the next 60 is still Siege.
		parser.TryParse("[22:15:02] You get 60 realm points!", out _);
		FlushWithChatter(parser, "22:15:03")!.Source.Should().Be(RealmPointSource.Siege);
	}

	[Fact]
	public void KillAdjacency_WinsOverOpenBudget_AndBudgetSurvives()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);

		var kill = new KillEvent { Timestamp = new TimeOnly(21, 15, 1), Victim = "Wizz", Killer = "Dwalin", Zone = null };
		parser.TryParse("[21:15:02] You get 60 realm points!", kill, "Dwalin", out _);
		var entry = FlushWithChatter(parser, "21:15:03");

		entry!.Source.Should().Be(RealmPointSource.PlayerKill, "a real kill at the same amount must not be stolen by the siege budget");
		entry.Victim.Should().Be("Wizz");

		parser.TryParse("[22:15:02] You get 60 realm points!", out _);
		FlushWithChatter(parser, "22:15:03")!.Source.Should().Be(RealmPointSource.Siege, "the untouched budget still pays installments");
	}

	[Fact]
	public void Budget_ExhaustsAfterTenInstallments()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);

		for(var hour = 0; hour < 10; hour++)
		{
			parser.TryParse($"[2{hour % 4}:15:02] You get 60 realm points!", out _);
			FlushWithChatter(parser, "21:15:03")!.Source.Should().Be(RealmPointSource.Siege, $"installment {hour + 1} of 10");
		}

		// Eleventh matching bare gain, still inside the 11 h expiry: the schedule is spent, it falls back to the old behavior.
		parser.TryParse("[22:15:02] You get 60 realm points!", out _);
		FlushWithChatter(parser, "22:15:03")!.Source.Should().Be(RealmPointSource.Misc);
	}

	[Fact]
	public void NewSession_ClearsOpenBudget()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);
		parser.TryParse("*** Chat Log Opened: Thu Dec 17 09:00:00 2026", out _).Should().BeFalse();

		parser.TryParse("[21:15:02] You get 60 realm points!", out _);
		FlushWithChatter(parser, "21:15:03")!.Source.Should().Be(RealmPointSource.Misc, "a schedule announced in an earlier session must not claim a gain in this one");
	}

	[Fact]
	public void Budget_OlderThanCountPlusOneHours_DoesNotMatch()
	{
		// Announced 20:14:37, 10 installments: expires 11 h later, at 07:14:37 the next day.
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);

		parser.TryParse("[07:15:02] You get 60 realm points!", out _);
		FlushWithChatter(parser, "07:15:03")!.Source.Should().Be(RealmPointSource.Misc);
	}

	[Fact]
	public void Budget_JustInsideCountPlusOneHours_StillMatches()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);

		parser.TryParse("[07:14:00] You get 60 realm points!", out _);
		FlushWithChatter(parser, "07:14:01")!.Source.Should().Be(RealmPointSource.Siege, "10 h 59 min after the announcement, across midnight");
	}

	[Fact]
	public void NewSession_ClearsRememberedCaptureBroadcast()
	{
		var parser = new RealmPointParser();
		parser.TryParse("[11:58:57] The forces of Midgard have captured Caer Benowyc!", out _);
		parser.TryParse("*** Chat Log Opened: Thu Dec 17 11:58:57 2026", out _);

		parser.TryParse("[11:58:57] You get 1473 realm points!", out _);
		FlushWithChatter(parser, "11:58:58")!.Source.Should().Be(RealmPointSource.Misc, "a capture seen before the session marker is not evidence for this session");
	}

	[Fact]
	public void NewSession_ClearsRememberedKillAddsLine()
	{
		var parser = new RealmPointParser();
		parser.TryParse("[11:59:08] Your kill adds 13 RP to the siege of Caer Benowyc!", out _);
		parser.TryParse("*** Chat Log Opened: Thu Dec 17 11:59:08 2026", out _);

		parser.TryParse("[11:59:08] You get 131 realm points!", out _);
		FlushWithChatter(parser, "11:59:09")!.Source.Should().Be(RealmPointSource.Misc, "a kill-adds line seen before the session marker is not evidence for this session");
	}

	[Fact]
	public void TwoSieges_Stack_AndMatchTheirOwnAmounts()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);
		parser.TryParse(AnnouncementDunCrauchon, out _);

		parser.TryParse("[21:15:02] You get 40 realm points!", out _);
		var hib = FlushWithChatter(parser, "21:15:03");
		hib!.Source.Should().Be(RealmPointSource.Siege);
		hib.SubSource.Should().Be("Dun Crauchon");

		parser.TryParse("[22:15:02] You get 60 realm points!", out _);
		var alb = FlushWithChatter(parser, "22:15:03");
		alb!.Source.Should().Be(RealmPointSource.Siege);
		alb.SubSource.Should().Be("Caer Sursbrooke");
	}

	[Fact]
	public void Reset_ClearsOpenBudgets()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);
		parser.Reset();

		parser.TryParse("[21:15:02] You get 60 realm points!", out _);
		FlushWithChatter(parser, "21:15:03")!.Source.Should().Be(RealmPointSource.Misc);
	}

	[Fact]
	public void HoldingRealmBonusVariant_OpensBudget_SplitPaymentsBothCountAsSiege()
	{
		// Real line, chat.log 8177138: 144 total over 10 installments -> hourly payouts alternate 14/15.
		var parser = new RealmPointParser();
		parser.TryParse("[22:32:09] Siege of Nottmoor Faste: you earned 144 realm points (base 96, +50% holding realm), paid in 10 hourly installments.", out var announced).Should().BeFalse();
		announced.Should().BeNull();

		parser.TryParse("[23:32:15] You get 14 realm points!", out _);
		var first = FlushWithChatter(parser, "23:32:16");
		first!.Source.Should().Be(RealmPointSource.Siege);
		first.SubSource.Should().Be("Nottmoor Faste");

		parser.TryParse("[00:32:15] You get 15 realm points!", out _);
		FlushWithChatter(parser, "00:32:16")!.Source.Should().Be(RealmPointSource.Siege, "144/10 pays 14 or 15 per hour");
	}

	[Fact]
	public void WarEffortMarker_WinsOverBudget()
	{
		var parser = new RealmPointParser();
		parser.TryParse(Announcement, out _);

		// A tick reward at the same amount flushes via the marker line: Tick, not Siege, budget untouched.
		parser.TryParse("[21:15:02] You get 60 realm points!", out _);
		parser.TryParse("[21:15:03] Your war efforts have been rewarded with experience and realm points!", out var entry);

		entry!.Source.Should().Be(RealmPointSource.Tick);

		parser.TryParse("[22:15:02] You get 60 realm points!", out _);
		FlushWithChatter(parser, "22:15:03")!.Source.Should().Be(RealmPointSource.Siege);
	}
}
