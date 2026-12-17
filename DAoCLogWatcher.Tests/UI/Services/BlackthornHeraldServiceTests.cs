using System.Linq;
using DAoCLogWatcher.UI.Services;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.UI.Services;

/// <summary>
/// BlackthornHeraldService: HTML seed parsing, socket delta handling, and the DAoC-to-collage
/// coordinate transform. No network: messages are fed straight through ProcessMessage.
/// </summary>
public sealed class BlackthornHeraldServiceTests
{
	// ── Seed HTML parse ───────────────────────────────────────────────────────

	private const string SAMPLE_KEEPS_HTML = """
		<table>
		  <tr id="df-owner-row" class="text-accent row-background large Midgard">
		    <td id="df-owner-cell">Darkness Falls: Midgard</td>
		  </tr>
		  <tr id="keep-row-50" class="row-background Midgard">
		    <td id="keep-realm-50"><a href="/keeps/midgard"><img title="Midgard"></a></td>
		    <td class="relic"><svg><title>Albion Strength relic</title></svg></td>
		    <td id="keep-name-50">Caer Benowyc</td>
		    <td id="keep-emblem-50"><svg></svg></td>
		    <td id="keep-guild-50"><a href="/stats/guild/No%20Need%20to%20Discuss">No Need to Discuss</a></td>
		    <td id="keep-time-50" data-timestamp="1797190530">37min</td>
		  </tr>
		  <tr id="keep-row-53" class="row-background Albion">
		    <td id="keep-realm-53"><a href="/keeps/albion"><img title="Albion"></a></td>
		    <td class="relic"></td>
		    <td id="keep-name-53">Caer Boldiam</td>
		    <td id="keep-guild-53"><a href="/stats/guild/Lost%20in%20DAoC">Lost in DAoC</a></td>
		    <td id="keep-time-53" data-timestamp="1797190254">41min</td>
		  </tr>
		</table>
		""";

	[Fact]
	public void Parse_ExtractsOwnershipGuildTimeRelicAndDf()
	{
		var seed = BlackthornKeepsHtml.Parse(SAMPLE_KEEPS_HTML);

		seed.Keeps.Should().HaveCount(2);

		var benowyc = seed.Keeps.Find(k => k.KeepId == 50);
		benowyc.Should().NotBeNull();
		benowyc!.Name.Should().Be("Caer Benowyc");
		benowyc.OwnerRealm.Should().Be(2, "Midgard row");
		benowyc.Guild.Should().Be("No Need to Discuss");
		benowyc.CapturedUnix.Should().Be(1797190530);
		benowyc.UnderSiege.Should().BeFalse();

		var boldiam = seed.Keeps.Find(k => k.KeepId == 53);
		boldiam!.OwnerRealm.Should().Be(1);

		seed.Relics.Should().ContainSingle()
				.Which.Should().Be(new BlackthornRelicPlacement(OriginRealm: 1, Type: 0, KeepId: 50));

		seed.DarknessFallsOwner.Should().Be("Midgard");
	}

	[Fact]
	public void Parse_EmptyOrGarbage_YieldsNoCrash()
	{
		var seed = BlackthornKeepsHtml.Parse("<html><body>nothing here</body></html>");
		seed.Keeps.Should().BeEmpty();
		seed.Relics.Should().BeEmpty();
		seed.DarknessFallsOwner.Should().BeNull();
	}

	[Fact]
	public void Parse_GuildAndKeepNames_AreHtmlDecodedButNotUrlDecoded()
	{
		const string HTML = """
			<tr id="keep-row-60" class="row-background Hibernia">
			  <td id="keep-name-60">Dun Crimthain&#39;s &amp; Co</td>
			  <td id="keep-guild-60"><a href="/stats/guild/x">50%20Off &#39;n&#39; Rock &amp; Roll</a></td>
			</tr>
			""";

		var keep = BlackthornKeepsHtml.Parse(HTML).Keeps.Should().ContainSingle().Subject;

		keep.Name.Should().Be("Dun Crimthain's & Co");
		keep.Guild.Should().Be("50%20Off 'n' Rock & Roll", "a literal percent sign in a name is text, not a URL escape");
		keep.OwnerRealm.Should().Be(3);
	}

	// ── Socket messages ───────────────────────────────────────────────────────

	[Fact]
	public void ProcessMessage_KeepUpdate_UpdatesRealmAndGuild()
	{
		using var svc = new BlackthornHeraldService();
		svc.ProcessMessage("""{"type":"update","table":"keep","data":{"KeepID":50,"Realm":3,"Name":"Caer Benowyc","ClaimedGuildName":"Tuatha De","CapturedTimestamp":1797199000}}""");

		var keep = svc.GetKeepsSnapshot().FirstOrDefault(k => k.KeepId == 50);
		keep.Should().NotBeNull();
		keep!.OwnerRealm.Should().Be(3);
		keep.Guild.Should().Be("Tuatha De");
		keep.CapturedUnix.Should().Be(1797199000);
	}

	[Fact]
	public void ProcessMessage_KeepUpdateCarryingDf_SetsDarknessFallsOwner()
	{
		using var svc = new BlackthornHeraldService();
		svc.ProcessMessage("""{"type":"update","table":"keep","data":{"KeepID":50,"Realm":1,"Name":"X","DarknessFallsOwner":"Hibernia"}}""");
		svc.GetDarknessFallsOwner().Should().Be("Hibernia");
	}

	[Fact]
	public void ProcessMessage_NonKeepTable_Ignored()
	{
		using var svc = new BlackthornHeraldService();
		svc.ProcessMessage("""{"type":"update","table":"player","data":{"name":"Foo"}}""");
		svc.GetKeepsSnapshot().Should().BeEmpty();
	}

	[Fact]
	public void ProcessMessage_Siege_TogglesUnderSiegeKeepingOwner()
	{
		using var svc = new BlackthornHeraldService();
		svc.ProcessMessage("""{"type":"update","table":"keep","data":{"KeepID":50,"Realm":2,"Name":"Caer Benowyc","ClaimedGuildName":"G","CapturedTimestamp":1}}""");

		svc.GetKeepsSnapshot().Should().ContainSingle();
		svc.GetKeepsSnapshot()[0].OwnerRealm.Should().Be(2, "update inserted realm 2");

		svc.ProcessMessage("""{"type":"keep_siege_update","data":{"keep_id":50,"status":"under_siege"}}""");
		svc.GetKeepsSnapshot().Single(k => k.KeepId == 50).UnderSiege.Should().BeTrue();
		svc.GetKeepsSnapshot().Single(k => k.KeepId == 50).OwnerRealm.Should().Be(2, "siege must not clobber owner");

		svc.ProcessMessage("""{"type":"keep_siege_update","data":{"keep_id":50,"status":"safe"}}""");
		svc.GetKeepsSnapshot().Single(k => k.KeepId == 50).UnderSiege.Should().BeFalse();
	}

	[Fact]
	public void ProcessMessage_PlayerDeath_RecordedWithCoords()
	{
		using var svc = new BlackthornHeraldService();
		svc.ProcessMessage("""{"type":"player_death","data":{"victim_name":"Nalarene","killer_name":"Cantbe","x_coord":510000,"y_coord":295000,"zone_id":2,"victim_realm_points":120000}}""");

		var deaths = svc.GetDeathsSnapshot();
		deaths.Should().ContainSingle();
		deaths[0].Victim.Should().Be("Nalarene");
		deaths[0].ZoneId.Should().Be(2);
	}

	[Fact]
	public void ProcessMessage_Pong_MalformedAndBlank_IgnoredWithoutThrow()
	{
		using var svc = new BlackthornHeraldService();
		var act = () =>
		{
			svc.ProcessMessage("""{"type":"pong"}""");
			svc.ProcessMessage("not json");
			svc.ProcessMessage("{}");
			svc.ProcessMessage("""{"type":"player_death","data":{}}""");
		};
		act.Should().NotThrow();
		svc.GetDeathsSnapshot().Should().BeEmpty();
	}

	// ── Coordinate transform ──────────────────────────────────────────────────

	[Theory]
	[InlineData(2, 502000.0, 290500.0, 0.0, 0.0)]        // Albion origin
	[InlineData(200, 292000.0, 160000.0, 0.0, 0.0)]      // Hibernia origin
	[InlineData(100, 460000.0, 509000.0, 0.0, 0.0)]      // Midgard origin
	[InlineData(238, 528228.0, 594928.0, 1400.0, 0.0)]   // Thidranki origin + collage offset
	public void TryGameToSvg_KnownZones_MapToOrigin(int zone, double x, double y, double expX, double expY)
	{
		BlackthornHeraldService.TryGameToSvg(zone, x, y, out var sx, out var sy).Should().BeTrue();
		sx.Should().BeApproximately(expX, 0.5);
		sy.Should().BeApproximately(expY, 0.5);
	}

	[Fact]
	public void TryGameToSvg_UnknownZone_ReturnsFalse()
	{
		BlackthornHeraldService.TryGameToSvg(9999, 0, 0, out _, out _).Should().BeFalse();
	}

	// ── Lifecycle ─────────────────────────────────────────────────────────────

	[Fact]
	public void Stop_NotStarted_IsSafeNoOp()
	{
		// Stop() early-returns when the feed never ran, mirroring the Eden service contract; the
		// state-clearing path is only reachable after Start(). No network in unit tests, so we assert
		// the guard rather than the (obvious) clear.
		using var svc = new BlackthornHeraldService();
		var act = () =>
		{
			svc.Stop();
			svc.Stop();
		};
		act.Should().NotThrow();
		svc.IsRunning.Should().BeFalse();
		svc.IsStale.Should().BeFalse();
		svc.IsSeeded.Should().BeFalse();
	}
}
