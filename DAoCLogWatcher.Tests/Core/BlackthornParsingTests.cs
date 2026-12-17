using DAoCLogWatcher.Core;
using DAoCLogWatcher.Core.Models;
using DAoCLogWatcher.Core.Parsing;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.Core;

/// <summary>
/// Blackthorn line-format tests. Every line is copied from the real chat.log (line numbers in
/// comments refer to absolute chat.log positions from the 2026-12-13 analysis); no player chat.
/// </summary>
public sealed class BlackthornParsingTests: IDisposable
{
	private readonly string testLogFilePath = Path.Combine(Path.GetTempPath(), $"blackthorn_test_{Guid.NewGuid()}.log");

	public void Dispose()
	{
		if(File.Exists(this.testLogFilePath))
		{
			File.Delete(this.testLogFilePath);
		}
	}

	private async Task<List<LogLine>> WatchAllAsync(string content, string stopMarker)
	{
		await File.WriteAllTextAsync(this.testLogFilePath, content, TestContext.Current.CancellationToken);
		var watcher = new LogWatcher(this.testLogFilePath, enableTimeFiltering: false);
		var lines = new List<LogLine>();
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		await foreach(var line in watcher.WatchAsync(cts.Token))
		{
			lines.Add(line);
			if(line.Text.Contains(stopMarker))
			{
				cts.Cancel();
			}
		}

		return lines;
	}

	[Fact]
	public async Task StatsHeader_BlackthornLowercaseSession_DetectsCharacter()
	{
		// chat.log 8154916: Blackthorn /stats header uses lowercase "session".
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "Statistics for Dwalin this session:\n";
		await File.WriteAllTextAsync(this.testLogFilePath, content, TestContext.Current.CancellationToken);

		var watcher = new LogWatcher(this.testLogFilePath, enableTimeFiltering: false);
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		await foreach(var line in watcher.WatchAsync(cts.Token))
		{
			if(watcher.CurrentCharacterName != null)
			{
				cts.Cancel();
			}
		}

		watcher.CurrentCharacterName.Should().Be("Dwalin");
	}

	[Fact]
	public async Task KillRpCluster_ClassifiesPlayerKill_AndRestedBonus()
	{
		// chat.log 8137184-8137196: kill broadcast, contribution reward, bare RP, rested ride-along,
		// cluster tail, then the NEXT kill broadcast which flushes the buffered rested entry.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:30:33] Wizz was just killed by Djena in Pennine Mountains.\n" + "[19:30:34] Your war efforts have been rewarded with 25 contribution points.\n" + "You now have a total of 100 contribution points.\n" + "[19:30:34] You get 75 realm points!\n" + "[19:30:34] You receive an additional 37 realm points from your rested bonus!\n" + "[19:30:34] You claim 13 additional bounty points from Scrimanist!\n" + "[19:30:34] You get 19 bounty points!\n" + "[19:30:34] You receive an additional 9 bounty points from your rested bonus!\n" + "[19:30:34] You get 13,296,011 XP ( 12,087,283 base XP )\n" + "[19:30:34] First Kill! You gain an extra 24,174,566 XP.\n" + "[19:30:34] You receive 19 silver, 5 copper\n" + "[19:30:34] RvR Task: 1/10 kills (Tier 1)\n" + "[19:30:35] Zaradon was just killed by Soso in Pennine Mountains.\n";

		var lines = await this.WatchAllAsync(content, "Zaradon");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(2);
		rpLines[0].Entry.Points.Should().Be(75);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		// The claim line names the real victim; it overrides the adjacent Wizz broadcast.
		rpLines[0].Entry.Victim.Should().Be("Scrimanist");
		rpLines[1].Entry.Points.Should().Be(37);
		rpLines[1].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		rpLines[1].Entry.SubSource.Should().Be("Rested Bonus");
		rpLines[1].Entry.Victim.Should().Be("Scrimanist");

		// Both kill broadcasts survive (the second shares its line with the buffered rested entry).
		var kills = lines.OfType<KillLogLine>().Select(k => k.Event.Victim).ToList();
		kills.Should().Equal("Wizz", "Zaradon");
	}

	[Fact]
	public async Task BackToBackKills_WithRestedBonus_KeepEveryRpEntryInOrder()
	{
		// Zerg: the next kill's bare RP line flushes the previous kill while its rested bonus is still
		// deferred. The flush, the rested entry and the new RP line must all survive, in log order.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:30:33] Wizz was just killed by Djena in Pennine Mountains.\n" + "[19:30:34] You get 75 realm points!\n" + "[19:30:34] You receive an additional 37 realm points from your rested bonus!\n" + "[19:30:36] Zaradon was just killed by Soso in Pennine Mountains.\n" + "[19:30:37] You get 60 realm points!\n" + "[19:30:37] You receive an additional 30 realm points from your rested bonus!\n" + string.Concat(Enumerable.Range(1, 10).Select(i => $"[19:30:4{i % 10}] filler {i}\n")) + "[19:30:50] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rp = lines.OfType<RealmPointLogLine>().Select(l => l.Entry).ToList();
		rp.Select(e => e.Points).Should().Equal(75, 37, 60, 30);
		rp.Should().OnlyContain(e => e.Source == RealmPointSource.PlayerKill);
		rp.Select(e => e.Victim).Should().Equal("Wizz", "Wizz", "Zaradon", "Zaradon");
		rp.Select(e => e.SubSource).Should().Equal(null, "Rested Bonus", null, "Rested Bonus");
	}

	[Fact]
	public async Task ZoneLine_ThenRegionLine_EmitsZoneAndSubArea()
	{
		var content = "*** Chat Log Opened: Wed Dec 16 10:58:00 2026\n" + "[11:29:39] You have entered Uppland.\n" + "[11:29:39] (Region) You have entered Svasud Faste.\n" + "[11:29:56] (Region) You have entered Svasud Faste Bind Stone.\n" + "[12:08:31] You have entered Pennine Mountains.\n" + "[12:09:48] (Region) You have entered Glipin Camp.\n" + "[12:10:30] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		lines.OfType<RegionLogLine>().Select(l => (l.Event.Location, l.Event.IsZone)).Should().Equal(("Uppland", true), ("Svasud Faste", false), ("Svasud Faste Bind Stone", false), ("Pennine Mountains", true), ("Glipin Camp", false));
	}

	[Fact]
	public async Task AreaOfControlHouseAndLeftLines_EmitNoRegionEvent()
	{
		var content = "*** Chat Log Opened: Wed Dec 16 10:58:00 2026\n" + "[11:35:29] You have entered Caer Benowyc Supply Camp's area of control.\n" + "[11:35:45] You have entered Caer Benowyc's area of control.\n" + "[23:09:52] You have entered house number 3365.\n" + "[23:10:24] (Region) You have left Fanach Mala.\n" + "[23:10:30] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		lines.OfType<RegionLogLine>().Should().BeEmpty();
	}

	[Fact]
	public async Task EdenZoneThenRegionInSameSecond_EmitsBothInOrder()
	{
		var content = "*** Chat Log Opened: Wed Dec 16 10:58:00 2026\n" + "[23:09:49] You have entered Meath.\n" + "[23:09:49] (Region) You have entered Fanach Mala.\n" + "[23:10:30] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		lines.OfType<RegionLogLine>().Select(l => (l.Event.Location, l.Event.IsZone)).Should().Equal(("Meath", true), ("Fanach Mala", false));
	}

	[Fact]
	public async Task QueuedRpEntryDrainingOnASendLine_DoesNotShadowTheSend()
	{
		// The flush on "You get 60" queues 75 and its rested 37; the 37 drains on the next line,
		// which carries a send event that must still be yielded.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:30:34] You get 75 realm points!\n" + "[19:30:34] You receive an additional 37 realm points from your rested bonus!\n" + "[19:30:37] You get 60 realm points!\n" + "[19:30:38] @@Bob sends, \"inc mid\"\n" + "[19:30:50] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		lines.OfType<RealmPointLogLine>().Select(l => l.Entry.Points).Should().StartWith([75, 37]);
		lines.OfType<SendLogLine>().Should().ContainSingle().Which.Event.Sender.Should().Be("Bob");
	}

	[Fact]
	public void TwoRestedLinesBeforeFlush_EmitAfterTheirGainInLogOrder()
	{
		var parser = new RealmPointParser();
		var lines = new[]
		            {
				            "[19:30:34] You get 75 realm points!",
				            "[19:30:34] You receive an additional 37 realm points from your rested bonus!",
				            "[19:30:35] You receive an additional 20 realm points from your rested bonus!",
				            "[19:30:40] You get 60 realm points!",
				            "[19:30:41] filler 1",
				            "[19:30:42] filler 2",
				            "[19:30:43] filler 3",
				            "[19:30:44] filler 4",
				            "[19:30:45] filler 5",
				            "[19:30:46] filler 6",
				            "[19:30:47] filler 7",
				            "[19:30:48] filler 8"
		            };

		var entries = new List<RealmPointEntry>();
		foreach(var line in lines)
		{
			if(parser.TryParse(line, out var entry)&&entry != null)
			{
				entries.Add(entry);
			}
		}

		entries.Select(e => e.Points).Should().Equal(75, 37, 20, 60);
		entries.Select(e => e.SubSource).Should().Equal(null, "Rested Bonus", "Rested Bonus", null);
		entries[1].Source.Should().Be(entries[0].Source);
		entries[2].Source.Should().Be(entries[0].Source);
	}

	[Fact]
	public async Task WarEffortTick_ClassifiesTick_AndRestedBonus()
	{
		// chat.log 8137015-8137022: the ~3 minute war-effort reward cluster.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:27:54] You get 477,521,510 XP ( 434,110,464 base XP )\n" + "[19:27:54] You get 115 realm points!\n" + "[19:27:54] You receive an additional 57 realm points from your rested bonus!\n" + "[19:27:54] You get 29 bounty points!\n" + "[19:27:54] You receive an additional 14 bounty points from your rested bonus!\n" + "[19:27:54] Keep ownership bonus: +15% (+5% foothold in the home frontier (8 keeps); +5% foothold in the Hibernia frontier (1 keep); +5% foothold in the Albion frontier (3 keeps)).\n" + "[19:27:54] Your war efforts have been rewarded with experience and realm points!\n" + "You now have a total of 75 contribution points.\n";

		var lines = await this.WatchAllAsync(content, "You now have a total of 75 contribution points.");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(2);
		rpLines[0].Entry.Points.Should().Be(115);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Tick);
		rpLines[1].Entry.Points.Should().Be(57);
		rpLines[1].Entry.Source.Should().Be(RealmPointSource.Tick);
		rpLines[1].Entry.SubSource.Should().Be("Rested Bonus");
	}

	[Fact]
	public async Task RestedBonusWithoutPrecedingGain_FallsBackToMisc()
	{
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:27:54] You receive an additional 57 realm points from your rested bonus!\n";

		var lines = await this.WatchAllAsync(content, "rested bonus");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Misc);
		rpLines[0].Entry.SubSource.Should().Be("Rested Bonus");
	}

	[Fact]
	public async Task RestedBonus_InheritsLastConfirmedSource()
	{
		// Reasoned RP line (Eden vocabulary, also present on Blackthorn) followed by a rested line.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:20:10] You get 400 realm points for helping with the Assault Order!\n" + "[19:20:11] You receive an additional 25 realm points from your rested bonus!\n";

		var lines = await this.WatchAllAsync(content, "rested bonus");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(2);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.AssaultOrder);
		rpLines[1].Entry.Source.Should().Be(RealmPointSource.AssaultOrder);
		rpLines[1].Entry.SubSource.Should().Be("Rested Bonus");
	}

	[Fact]
	public async Task ExplorationXpLine_DoesNotConfirmPlayerKill()
	{
		// chat.log 316: "You gain ... experience points for exploring ..." must not act as a kill
		// confirmation for a pending bare RP line. The bare RP then flushes as Misc once the
		// participation skip budget runs out on neutral PvE lines ("You get 1 bounty points!").
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:26:23] You get 10 realm points!\n" + "[19:29:44] You gain 209,715,200 experience points for exploring Hadrian-Pennine Border.\n" + "[19:29:45] You get 1 bounty points!\n" + "[19:29:46] You get 1 bounty points!\n" + "[19:29:47] You get 1 bounty points!\n" + "[19:29:48] You get 1 bounty points!\n" + "[19:29:49] You get 1 bounty points!\n" + "[19:29:50] You get 1 bounty points!\n" + "[19:29:51] You get 1 bounty points!\n" + "[19:29:52] You get 1 bounty points!\n";

		var lines = await this.WatchAllAsync(content, "[19:29:52] You get 1 bounty points!");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Misc);
	}

	[Fact]
	public async Task KeepCaptureBareRp_ClassifiesSiege()
	{
		// chat.log 8128796/8128797 shape (capture broadcast; identical vocabulary on both servers).
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[21:55:23] You get 600 realm points!\n" + "[21:55:24] The forces of Midgard led by Giosakis have captured Caer Benowyc Spire!\n";

		var lines = await this.WatchAllAsync(content, "have captured");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Siege);
	}

	private const string CAPTURE_CLUSTER = "[11:58:57] Your war efforts have been rewarded with 56 contribution points.\n" + "You now have a total of 100 contribution points.\n" + "[11:58:57] You get 4,194,304,000 XP ( 4,194,304,000 base XP )\n" + "[11:58:57] The forces of Midgard have captured Caer Benowyc!\n" + "[11:58:57] The forces of Midgard have captured Caer Benowyc!\n" + "[11:58:57] The forces of Midgard have captured Caer Benowyc!\n" + "[11:58:57] The forces of Midgard have captured Caer Benowyc!\n" + "[11:58:57] The forces of Midgard have captured Caer Benowyc!\n" + "[11:58:57] VERY POWERFUL has lost control of Caer Benowyc!\n" + "[11:58:57] You get 1473 realm points!\n" + "[11:58:57] You receive an additional 135 realm points from your rested bonus!\n" + "[11:58:57] Your rested realm point bonus has been depleted.\n" + "[11:58:57] You have gained a realm level!\n" + "[11:58:57] Your guild is awarded 9 merit points!\n" + "[11:58:57] You get 355 bounty points!\n";

	[Fact]
	public async Task KeepCaptureBroadcastBeforeRp_WithRealmStandingMarker_ClassifiesSiegeWithKeep()
	{
		// chat.log 8198369-8198385 (2026-12-16): the capture broadcast precedes the RP line and the
		// realm standing marker is the fifth skipped line after it (the rested line is not counted).
		var content = "*** Chat Log Opened: Wed Dec 16 10:58:01 2026\n" + CAPTURE_CLUSTER + "[11:58:57] You gain realm standing point(s) in Midgard for capturing a keep for the realm.\n" + "[11:59:01] Warlix was just killed by Chimosh in Caer Benowyc.\n";

		var lines = await this.WatchAllAsync(content, "Warlix");

		var rp = lines.OfType<RealmPointLogLine>().Select(l => l.Entry).ToList();
		rp.Should().HaveCount(2);
		rp[0].Points.Should().Be(1473);
		rp[0].Source.Should().Be(RealmPointSource.Siege);
		rp[0].SubSource.Should().Be("Keep Capture: Caer Benowyc");
		rp[1].Points.Should().Be(135);
		rp[1].Source.Should().Be(RealmPointSource.Siege);
		rp[1].SubSource.Should().Be("Rested Bonus");
		rp[1].Victim.Should().BeNull();
	}

	[Fact]
	public async Task KeepCaptureBroadcastBeforeRp_WithoutMarker_BeatsKillAdjacency()
	{
		// Same cluster without the realm standing line (realm-wide payout to absent players), with a
		// kill broadcast 3 s earlier. Capture adjacency wins over kill adjacency. The filler lines
		// use up the skip budget so the stop line forces the flush.
		var content = "*** Chat Log Opened: Wed Dec 16 10:58:01 2026\n" + "[11:58:54] Johnlock was just killed by Lleafy in Caer Benowyc.\n" + CAPTURE_CLUSTER + "[11:58:58] You receive 19 silver, 5 copper\n" + "[11:58:58] RvR Task: 1/10 kills (Tier 1)\n" + "[11:59:01] Warlix was just killed by Chimosh in Caer Benowyc.\n" + "[11:59:02] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rp = lines.OfType<RealmPointLogLine>().Select(l => l.Entry).ToList();
		rp.Should().HaveCount(2);
		rp[0].Points.Should().Be(1473);
		rp[0].Source.Should().Be(RealmPointSource.Siege);
		rp[0].SubSource.Should().Be("Keep Capture: Caer Benowyc");
		rp[0].Victim.Should().BeNull();
		rp[1].Source.Should().Be(RealmPointSource.Siege);
		rp[1].SubSource.Should().Be("Rested Bonus");
	}

	[Fact]
	public async Task LedByCaptureBroadcastBeforeRp_ClassifiesSiege_AndDoesNotLeakIntoLaterGain()
	{
		// "led by" capture variant (chat.log 8128797 wording) before the bare RP line; a later bare
		// gain more than 1 s after the capture must not inherit the capture.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[21:55:22] The forces of Midgard led by Giosakis have captured Caer Benowyc Spire!\n" + "[21:55:22] You get 600 realm points!\n" + "[21:55:41] You get 75 realm points!\n" + "[21:56:30] You get 50 realm points!\n" + "[21:56:31] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rp = lines.OfType<RealmPointLogLine>().Select(l => l.Entry).ToList();
		rp.Should().HaveCount(2);
		rp[0].Points.Should().Be(600);
		rp[0].Source.Should().Be(RealmPointSource.Siege);
		rp[0].SubSource.Should().Be("Keep Capture: Caer Benowyc Spire");
		rp[1].Points.Should().Be(75);
		rp[1].Source.Should().Be(RealmPointSource.Misc);
		rp[1].SubSource.Should().BeNull();
	}

	[Fact]
	public async Task KeepDefenseLine_ClassifiesSiege()
	{
		// chat.log 8199154-8199155 (2026-12-16).
		var content = "*** Chat Log Opened: Wed Dec 16 10:58:01 2026\n" + "[12:04:01] You get 14 realm points!\n" + "[12:04:01] Keep defense: 14 RP (Pool: 12393, Kills: 7, Activity: 0.36x, RR: 1.00x)\n" + "[12:04:07] Caer Berkstead Scouting Outpost has been captured by Albion!\n" + "[12:04:12] Whistler was just killed by Gwyllith in Cruachan Gorge.\n";

		var lines = await this.WatchAllAsync(content, "Whistler");

		var rp = lines.OfType<RealmPointLogLine>().Select(l => l.Entry).ToList();
		rp.Should().ContainSingle();
		rp[0].Points.Should().Be(14);
		rp[0].Source.Should().Be(RealmPointSource.Siege);
		rp[0].SubSource.Should().Be("Keep Defense");
	}

	[Fact]
	public async Task KeepLevelLine_BeatsKillAdjacency_AndClassifiesSiege()
	{
		// chat.log 8180937 (2026-12-14): a kill broadcast 3 s before the RP line would make it a
		// PlayerKill, the "Siege reward" line must win.
		var content = "*** Chat Log Opened: Mon Dec 14 22:40:00 2026\n" + "[22:50:08] Brucetheshark was just killed by Phobie in Odin's Gate.\n" + "[22:50:11] You get 25 realm points!\n" + "[22:50:11] Siege reward: 25 realm points (Nottmoor Faste reached level 2).\n" + "[22:50:15] Whistler was just killed by Gwyllith in Cruachan Gorge.\n";

		var lines = await this.WatchAllAsync(content, "Whistler");

		var rp = lines.OfType<RealmPointLogLine>().Select(l => l.Entry).ToList();
		rp.Should().ContainSingle();
		rp[0].Points.Should().Be(25);
		rp[0].Source.Should().Be(RealmPointSource.Siege);
		rp[0].SubSource.Should().Be("Keep Level: Nottmoor Faste");
		rp[0].Victim.Should().BeNull();
	}

	[Fact]
	public async Task OldEnemyCaptureBroadcast_DoesNotTurnKillIntoSiege()
	{
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:30:00] The forces of Albion have captured Bledmeer Faste!\n" + "[19:30:33] Wizz was just killed by Djena in Pennine Mountains.\n" + "[19:30:34] Your war efforts have been rewarded with 25 contribution points.\n" + "You now have a total of 100 contribution points.\n" + "[19:30:34] You get 75 realm points!\n" + "[19:30:34] You receive an additional 37 realm points from your rested bonus!\n" + "[19:30:34] You claim 13 additional bounty points from Scrimanist!\n" + "[19:30:34] You get 19 bounty points!\n" + "[19:30:34] You receive an additional 9 bounty points from your rested bonus!\n" + "[19:30:34] You get 13,296,011 XP ( 12,087,283 base XP )\n" + "[19:30:34] First Kill! You gain an extra 24,174,566 XP.\n" + "[19:30:34] You receive 19 silver, 5 copper\n" + "[19:30:34] RvR Task: 1/10 kills (Tier 1)\n" + "[19:30:35] Zaradon was just killed by Soso in Pennine Mountains.\n";

		var lines = await this.WatchAllAsync(content, "Zaradon");

		var rp = lines.OfType<RealmPointLogLine>().Select(l => l.Entry).ToList();
		rp.Should().HaveCount(2);
		rp[0].Points.Should().Be(75);
		rp[0].Source.Should().Be(RealmPointSource.PlayerKill);
		rp[0].Victim.Should().Be("Scrimanist");
	}

	[Fact]
	public async Task ZergFlush_VictimIsTheAdjacentKill_NotALaterBroadcast()
	{
		// chat.log 8142748-8142772: many OTHER kill broadcasts stream in while the bare RP stays
		// pending. The victim must be the kill preceding the RP line, never the freshest broadcast
		// at flush time (the old bug showed a same-realm ally as "Player Kill" victim).
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "Statistics for Dwalin this session:\n" + "[19:46:34] Lander was just killed by Oce in Caer Sursbrooke.\n" + "[19:46:35] You get 35 realm points!\n" + "[19:46:35] Whack was just killed by Soso in Caer Sursbrooke.\n" + "[19:46:36] Kurvik was just killed by Dtwoz in Caer Sursbrooke.\n" + "[19:46:36] Ozr was just killed by Soiche in Caer Sursbrooke.\n" + "[19:46:36] Snapyou was just killed by Ringworm in Caer Sursbrooke.\n" + "[19:46:37] Sheldoncooper was just killed by Alixana in Caer Sursbrooke.\n" + "[19:46:37] Lhya was just killed by Phantom in Caer Sursbrooke.\n" + "[19:46:38] Nalarene was just killed by Cantbe in Caer Sursbrooke.\n";

		var lines = await this.WatchAllAsync(content, "Nalarene");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		rpLines[0].Entry.Victim.Should().Be("Lander");
		rpLines[0].Entry.IsDeathblow.Should().BeFalse("Dwalin was not the killer in the adjacent broadcast");
	}

	[Fact]
	public async Task OwnKill_VictimAndDeathblowFromAdjacentBroadcast()
	{
		// The user's own deathblow: the adjacent broadcast names them as killer.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "Statistics for Dwalin this session:\n" + "[19:30:33] Albprist was just killed by Dwalin in Pennine Mountains.\n" + "[19:30:34] You get 51 realm points!\n" + "[19:30:34] You get 1 bounty points!\n" + "[19:30:35] You get 1 bounty points!\n" + "[19:30:36] You get 1 bounty points!\n" + "[19:30:37] You get 1 bounty points!\n" + "[19:30:38] You get 1 bounty points!\n" + "[19:30:39] You get 1 bounty points!\n" + "[19:30:40] You get 1 bounty points!\n" + "[19:30:41] You get 1 bounty points!\n";

		var lines = await this.WatchAllAsync(content, "[19:30:41]");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Victim.Should().Be("Albprist");
		rpLines[0].Entry.IsDeathblow.Should().BeTrue();
	}

	[Fact]
	public async Task PendingFlushOnKillLine_EmitsBothRpEntryAndKill()
	{
		// A kill broadcast arriving AFTER the bare RP line is not adjacent (it belongs to the next
		// cluster), yet it ends the participation skip budget: the flushed RP entry must not
		// shadow the kill event (LogWatcher.CreateLogLines yields every event of a line).
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:26:20] You get 10 realm points!\n" + "[19:26:21] You get 1 bounty points!\n" + "[19:26:22] You get 1 bounty points!\n" + "[19:26:23] You get 1 bounty points!\n" + "[19:26:24] You get 1 bounty points!\n" + "[19:26:25] You get 1 bounty points!\n" + "[19:26:26] You get 1 bounty points!\n" + "[19:26:27] Godric was just killed by Wizard.\n";

		var lines = await this.WatchAllAsync(content, "Godric");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Misc);
		rpLines[0].Text.Should().Contain("Godric");

		var kills = lines.OfType<KillLogLine>().ToList();
		kills.Should().HaveCount(1);
		kills[0].Event.Victim.Should().Be("Godric");
	}

	[Fact]
	public async Task NoZoneKillBroadcast_ProducesKillEventWithNullZone()
	{
		// chat.log 8140611: Blackthorn omits the zone on some player-kill broadcasts. The monster
		// broadcast (multi-word killer) must not become a kill event.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:42:56] Godric was just killed by Wizard.\n" + "[19:26:56] Speedyy was just killed by a spectral hog.\n";

		var lines = await this.WatchAllAsync(content, "Speedyy");

		var kills = lines.OfType<KillLogLine>().ToList();
		kills.Should().HaveCount(1);
		kills[0].Event.Victim.Should().Be("Godric");
		kills[0].Event.Killer.Should().Be("Wizard");
		kills[0].Event.Zone.Should().BeNull();
	}

	[Fact]
	public async Task ZoneKillBroadcast_StillParses()
	{
		// chat.log 8137184.
		var content = "*** Chat Log Opened: Sun Dec 13 19:26:05 2026\n" + "[19:30:33] Scrimanist was just killed by Goldrake in Pennine Mountains.\n";

		var lines = await this.WatchAllAsync(content, "Scrimanist");

		var kills = lines.OfType<KillLogLine>().ToList();
		kills.Should().HaveCount(1);
		kills[0].Event.Zone.Should().Be("Pennine Mountains");
	}

	[Fact]
	public void DealtCrit_BlackthornWording_MergesWithPendingHit()
	{
		// chat.log 8139221 shape: "[ts] You critical hit {target} for an additional {N} damage! (10%)".
		var parser = new CombatParser();

		parser.TryParse("[19:39:39] You attack the Keep Door with your scourge and hit for 8 (-54) damage!", out var first, out _, out _);
		first.Should().BeNull();

		parser.TryParse("[19:39:39] You critical hit the Keep Door for an additional 2 damage! (10%)", out var damage, out _, out _);

		damage.Should().NotBeNull();
		damage!.BaseDamage.Should().Be(8);
		damage.Absorbed.Should().Be(54);
		damage.CritDamage.Should().Be(2);
		damage.Opponent.Should().Be("the Keep Door");
	}

	[Fact]
	public void TakenCrit_BlackthornWording_MergesWithPendingHit()
	{
		// chat.log 8078880 shape: "[ts] {attacker} critical hits you for an additional {N} damage!".
		var parser = new CombatParser();

		parser.TryParse("[19:42:11] Votan hits you for 25 damage!", out _, out _, out _);

		parser.TryParse("[19:42:11] Votan critical hits you for an additional 6 damage!", out var damage, out _, out _);

		damage.Should().NotBeNull();
		damage!.BaseDamage.Should().Be(25);
		damage.CritDamage.Should().Be(6);
		damage.Opponent.Should().Be("Votan");
	}

	[Fact]
	public void MeleeMiss_BlackthornBarePercent_Parses()
	{
		// chat.log 8078790 shape: "[ts] You miss! (11.67%)".
		var parser = new CombatParser();

		parser.TryParse("[10:42:37] You miss! (11.67%)", out var damage, out var heal, out var miss);

		damage.Should().BeNull();
		heal.Should().BeNull();
		miss.Should().NotBeNull();
		miss!.IsSpell.Should().BeFalse();
	}

	[Fact]
	public void SpellResist_BlackthornBarePercent_Parses()
	{
		// Blackthorn shape: "[ts] {target} resists the effect! (N%)" without the Resist Chance label.
		var parser = new CombatParser();

		parser.TryParse("[10:42:40] The huldu outcast resists the effect! (15.4%)", out var damage, out var heal, out var miss);

		damage.Should().BeNull();
		heal.Should().BeNull();
		miss.Should().NotBeNull();
		miss!.IsSpell.Should().BeTrue();
	}

	[Fact]
	public void BeginCast_AttributesFollowingHit()
	{
		// chat.log shape: "[ts] You begin casting a {spell} spell!" then the hit on completion.
		var parser = new CombatParser();

		parser.TryParse("[10:42:35] You begin casting a Thor's Vigor spell!", out var castDamage, out _, out _);
		castDamage.Should().BeNull();

		parser.TryParse("[10:42:38] You hit the huldu outcast for 44 damage!", out var damage, out _, out _);
		// The hit parks as pending-dealt (it may be followed by a crit line); flush it to inspect.
		damage.Should().BeNull();

		var flushed = parser.FlushPending();

		flushed.Should().NotBeNull();
		flushed!.SpellName.Should().Be("Thor's Vigor");
		flushed.IsWeaponAttack.Should().BeFalse();
	}

	[Fact]
	public void EdenTakenCrit_StillParses()
	{
		// chat.log 8026998 shape: no timestamp, "critically hits", chance label present.
		var parser = new CombatParser();

		parser.TryParse("[21:18:41] Beetlegueuze hits you for 147 (-51) damage!", out _, out _, out _);

		parser.TryParse("Beetlegueuze critically hits you for an additional 39 damage! (Crit Chance: 32%)", out var damage, out _, out _);

		damage.Should().NotBeNull();
		damage!.CritDamage.Should().Be(39);
	}

	[Fact]
	public void EdenDealtCrit_StillParses()
	{
		var parser = new CombatParser();

		parser.TryParse("[21:20:31] You hit Keep Gate for 55 damage!", out var first, out _, out _);
		first.Should().BeNull();

		parser.TryParse("You critically hit Keep Gate for an additional 17 damage! (Crit Chance: 12.5%)", out var damage, out _, out _);

		damage.Should().NotBeNull();
		damage!.CritDamage.Should().Be(17);
	}

	[Fact]
	public async Task EdenKillRp_StillClassifiesPlayerKill()
	{
		// chat.log 8026991/8026992: Eden kill confirmation vocabulary unchanged.
		var content = "*** Chat Log Opened: Thu Nov 26 21:17:17 2026\n" + "[21:18:41] Sculli was just killed by Festus in Caer Benowyc Watchtower.\n" + "[21:18:41] You get 82 realm points!\n" + "[21:18:41] You gain a total of 10,464,332 experience points.\n";

		var lines = await this.WatchAllAsync(content, "experience points");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Points.Should().Be(82);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
	}

	[Fact]
	public async Task BountyClaim_WithoutBroadcast_ClassifiesPlayerKillWithClaimVictim()
	{
		// session-20261216 lines 15210-15230 (chat.log + 8183255): no broadcast for Karmaj. The
		// Johnlock broadcast from 6 s earlier is out of the adjacency window and must not be used.
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[11:59:02] Johnlock was just killed by Lleafy in Caer Benowyc.\n" + "[11:59:08] Therapy casts a spell!\n" + "[11:59:08] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 1485 RP)\n" + "[11:59:08] You get 131 realm points!\n" + "[11:59:08] You claim 9 additional bounty points from Karmaj!\n" + "[11:59:08] You get 19 bounty points!\n" + "[11:59:08] You get 24,934,052 XP ( 24,934,052 base XP )\n" + "[11:59:08] You receive 1 gold, 26 silver, 61 copper\n" + "[11:59:08] Bowie's extra strength fades.\n" + "[11:59:08] Bowie's holy aura wears off.\n" + "[11:59:08] Bowie is surrounded by an acidic cloud!\n" + "[11:59:08] Bowie was just killed by Femur in Caer Benowyc.\n";

		var lines = await this.WatchAllAsync(content, "Bowie was just killed");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Points.Should().Be(131);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		rpLines[0].Entry.Victim.Should().Be("Karmaj");
		rpLines[0].Entry.IsDeathblow.Should().BeFalse();
	}

	[Fact]
	public async Task BountyClaim_OverridesAdjacentBroadcastVictim()
	{
		// session-20261216 lines 15337-15388: the Haevns broadcast (5 s earlier) is adjacent, but the
		// claim line names the real victim of this RP, Chimosh, whose own death has no broadcast.
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[11:59:33] Haevns was just killed by Chimosh in Caer Benowyc.\n" + "[11:59:33] Haevns just died. His corpse lies on the ground.\n" + "[11:59:38] Chimosh just died. His corpse lies on the ground.\n" + "[11:59:38] Your kill adds 58 RP to the siege of Caer Benowyc! (Pool: 11117 RP)\n" + "[11:59:38] You get 88 realm points!\n" + "[11:59:38] You claim 62 additional bounty points from Chimosh!\n" + "[11:59:38] You get 69 bounty points!\n" + "[11:59:38] You get 16,826,886 XP ( 16,826,886 base XP )\n" + "[11:59:38] You receive 85 silver, 44 copper\n" + "[11:59:38] Chimosh's energy field dissipates.\n" + "[11:59:39] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Points.Should().Be(88);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		rpLines[0].Entry.Victim.Should().Be("Chimosh");
		rpLines[0].Entry.IsDeathblow.Should().BeFalse();
	}

	[Fact]
	public async Task KillAddsLine_WithBroadcast_ClassifiesPlayerKillWithoutClaim()
	{
		// session-20261216 lines 15230-15236: second kill in the same second, no claim line.
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[11:59:08] Bowie was just killed by Femur in Caer Benowyc.\n" + "[11:59:08] Bowie just died. His corpse lies on the ground.\n" + "[11:59:08] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 4247 RP)\n" + "[11:59:08] You get 111 realm points!\n" + "[11:59:08] You get 9 bounty points!\n" + "[11:59:08] You get 21,447,502 XP ( 21,447,502 base XP )\n" + "[11:59:08] You receive 1 gold, 8 silver, 91 copper\n" + "[11:59:08] RvR Task: 3/20 kills (Tier 2)\n" + "[11:59:08] Bowie's energy vulnerability fades.\n" + "[11:59:08] Bowie's extra protection against physical magic fades.\n" + "[11:59:08] Bowie's extra protection against matter magic fades.\n" + "[11:59:09] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Points.Should().Be(111);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		rpLines[0].Entry.Victim.Should().Be("Bowie");
	}

	[Fact]
	public async Task KillAddsLine_WithoutBroadcastOrClaim_ClassifiesPlayerKillWithNullVictim()
	{
		// Same shape as the Bowie cluster minus the broadcast: kill-adds adjacency alone decides.
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[11:59:08] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 4247 RP)\n" + "[11:59:08] You get 111 realm points!\n" + "[11:59:08] You get 9 bounty points!\n" + "[11:59:08] You get 21,447,502 XP ( 21,447,502 base XP )\n" + string.Concat(Enumerable.Range(1, 8).Select(i => $"[11:59:09] filler {i}\n")) + "[11:59:10] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		rpLines[0].Entry.Victim.Should().BeNull();
	}

	[Fact]
	public async Task KillAddsOnly_WithNonAdjacentBroadcast_KeepsVictimNull()
	{
		// The Johnlock broadcast is 10 s old: not adjacent, and LogLineParser must not correlate it
		// into the kill-adds-only entry either.
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[11:58:58] Johnlock was just killed by Lleafy in Caer Benowyc.\n" + "[11:59:08] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 4247 RP)\n" + "[11:59:08] You get 111 realm points!\n" + "[11:59:08] You get 9 bounty points!\n" + string.Concat(Enumerable.Range(1, 8).Select(i => $"[11:59:09] filler {i}\n")) + "[11:59:10] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.PlayerKill);
		rpLines[0].Entry.Victim.Should().BeNull();
		rpLines[0].Entry.IsDeathblow.Should().BeFalse();
	}

	[Fact]
	public async Task CaptureBroadcastAndKillAddsSameSecond_WithoutMarker_ClassifiesSiege()
	{
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[11:59:08] The forces of Midgard have captured Caer Benowyc!\n" + "[11:59:08] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 4247 RP)\n" + "[11:59:08] You get 111 realm points!\n" + string.Concat(Enumerable.Range(1, 8).Select(i => $"[11:59:09] filler {i}\n")) + "[11:59:10] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Siege);
		rpLines[0].Entry.SubSource.Should().Be("Keep Capture: Caer Benowyc");
	}

	[Fact]
	public async Task KillAddsTwoSecondsBeforeBareRp_StaysMisc()
	{
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[11:59:06] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 4247 RP)\n" + "[11:59:08] You get 111 realm points!\n" + string.Concat(Enumerable.Range(1, 8).Select(i => $"[11:59:09] filler {i}\n")) + "[11:59:10] end marker\n";

		var lines = await this.WatchAllAsync(content, "end marker");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Misc);
	}

	[Theory]
	[InlineData("Haevns", true)]
	[InlineData("Chimosh", false)]
	public void BountyClaim_Deathblow_RequiresClaimVictimToMatchOwnBroadcast(string claimVictim, bool expectedDeathblow)
	{
		var parser = new RealmPointParser();
		var kill = new KillEvent
		           {
			           Timestamp = new TimeOnly(11, 59, 33),
			           Victim = "Haevns",
			           Killer = "Dwalin",
			           Zone = "Caer Benowyc"
		           };

		parser.TryParse("[11:59:38] You get 88 realm points!", kill, "Dwalin", out _);
		var parsed = parser.TryParse($"[11:59:38] You claim 62 additional bounty points from {claimVictim}!", kill, "Dwalin", out var entry);

		parsed.Should().BeTrue();
		entry!.Source.Should().Be(RealmPointSource.PlayerKill);
		entry.Victim.Should().Be(claimVictim);
		entry.IsDeathblow.Should().Be(expectedDeathblow);
	}

	[Fact]
	public async Task KillAddsLine_30SecondsBeforeTickCluster_StaysTick()
	{
		// session-20261216 lines 22510-22520: the war efforts marker wins, and a kill-adds line 30 s
		// earlier is outside the adjacency window anyway.
		var content = "*** Chat Log Opened: Wed Dec 16 11:00:00 2026\n" + "[12:37:17] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 4247 RP)\n" + "[12:37:47] You get 771,751,936 XP ( 771,751,936 base XP )\n" + "[12:37:47] You get 115 realm points!\n" + "[12:37:47] You get 29 bounty points!\n" + "[12:37:47] Keep ownership bonus: +15% (+5% foothold in the home frontier (8 keeps); +5% foothold in the Hibernia frontier (1 keep); +5% foothold in the Albion frontier (3 keeps)).\n" + "[12:37:47] Your war efforts have been rewarded with experience and realm points!\n" + "You now have a total of 75 contribution points.\n";

		var lines = await this.WatchAllAsync(content, "You now have a total of 75 contribution points.");

		var rpLines = lines.OfType<RealmPointLogLine>().ToList();
		rpLines.Should().HaveCount(1);
		rpLines[0].Entry.Points.Should().Be(115);
		rpLines[0].Entry.Source.Should().Be(RealmPointSource.Tick);
	}
}
