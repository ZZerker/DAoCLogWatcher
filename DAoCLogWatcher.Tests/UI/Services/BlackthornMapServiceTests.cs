using System.Linq;
using DAoCLogWatcher.UI.Services;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.UI.Services;

/// <summary>
/// BlackthornMapService: asset JSON parsing and the pure text/tooltip helpers. ScottPlot rendering
/// itself is exercised by the live smoke test, not here.
/// </summary>
public sealed class BlackthornMapServiceTests
{
	private const string SampleAsset = """
		{
		  "map": {
		    "width": 2000, "height": 2000, "tileSize": 400,
		    "tiles": [
		      { "zoneId": 14, "x": 400.0, "y": 400.0, "group": "alb", "name": "Pennine Mountains", "art": "z014.png" },
		      { "zoneId": 252, "x": 1400.0, "y": 0.0, "group": "thid", "name": "Thidranki", "art": "z299.png" }
		    ],
		    "portals": [ { "realm": "Midgard", "label": "Midgard portal keep", "x": 930.0, "y": 15.0 } ],
		    "keeps": [
		      { "id": 50, "name": "Caer Benowyc", "homeRealm": "Midgard", "x": 111.0, "y": 222.0, "icon": "keep3.png", "isRelicPad": true },
		      { "id": 53, "name": "Caer Boldiam", "homeRealm": "Albion", "x": 10.0, "y": 20.0, "icon": "keep1.png", "isRelicPad": false }
		    ]
		  }
		}
		""";

	[Fact]
	public void ParseAsset_ReadsTilesKeepsPortals()
	{
		var data = BlackthornMapService.ParseAsset(SampleAsset);

		data.Should().NotBeNull();
		data!.Tiles.Should().HaveCount(2);
		data.Tiles[0].ZoneId.Should().Be(14);
		data.Tiles[0].Name.Should().Be("Pennine Mountains");
		data.Tiles[0].Group.Should().Be("alb");

		data.Portals.Should().ContainSingle();
		data.Portals[0].Realm.Should().Be(2, "Midgard portal");

		var benowyc = data.Keeps.Single(k => k.Id == 50);
		benowyc.HomeRealm.Should().Be(2);
		benowyc.IconRealm.Should().Be(3, "keep3.png digit is the capture-time owner");
		benowyc.IsRelicPad.Should().BeTrue();

		// Site keep images are 50x40 with x=-25 y=-20, so the stored translate IS the icon center.
		benowyc.CenterX.Should().Be(111.0);
		benowyc.CenterY.Should().Be(222.0);
	}

	[Fact]
	public void ParseAsset_MissingMapKey_ReturnsNull()
	{
		BlackthornMapService.ParseAsset("""{"other":1}""").Should().BeNull();
	}

	[Fact]
	public void TileMatchesZone_CaseInsensitiveTrim()
	{
		BlackthornMapService.TileMatchesZone("Pennine Mountains", " pennine mountains ").Should().BeTrue();
		BlackthornMapService.TileMatchesZone(null, "Pennine").Should().BeFalse();
		BlackthornMapService.TileMatchesZone("Emain Macha", "Meath").Should().BeFalse();
	}

	[Fact]
	public void BuildKeepTooltip_LiveState_ShowsOwnerGuildAndSiege()
	{
		var keep = new BlackthornMapService.Keep(50, "Caer Benowyc", 2, 133.5, 242.0, 3, true);
		var state = new BlackthornKeepState(50, "Caer Benowyc", 1, "Tuatha De", 0, true);

		var tip = BlackthornMapService.BuildKeepTooltip(keep, state);

		tip.Should().Contain("Caer Benowyc");
		tip.Should().Contain("Albion", "live owner overrides the asset icon realm");
		tip.Should().Contain("Tuatha De");
		tip.Should().Contain("UNDER SIEGE");
	}

	[Fact]
	public void BuildKeepTooltip_NoState_FallsBackToIconRealm()
	{
		var keep = new BlackthornMapService.Keep(53, "Caer Boldiam", 1, 32.5, 40.0, 1, false);

		var tip = BlackthornMapService.BuildKeepTooltip(keep, null);

		tip.Should().Contain("Caer Boldiam");
		tip.Should().Contain("Albion");
		tip.Should().NotContain("SIEGE");
	}

	[Fact]
	public void BlackthornRelicTooltip_NamesRealmTypeAndHost()
	{
		var keep = new BlackthornMapService.Keep(50, "Caer Benowyc", 2, 133.5, 242.0, 3, true);
		var tip = BlackthornMapService.BlackthornRelicTooltip(new BlackthornRelicPlacement(1, 0, 50), keep);

		tip.Should().Contain("Albion Strength relic");
		tip.Should().Contain("Caer Benowyc");
	}

	// ── Per-plot hit targets ──────────────────────────────────────────────────

	// Albion Strength relic stored at keep 50 (Caer Benowyc).
	private const string RELIC_SEED_HTML = """
		<tr id="keep-row-50" class="row-background Midgard">
		  <td class="relic"><svg><title>Albion Strength relic</title></svg></td>
		  <td id="keep-name-50">Caer Benowyc</td>
		</tr>
		""";

	// Relic diamond center in tooltip coordinates (y positive): keep center minus half the icon minus 4.
	private const double RELIC_X = 111.0 - 25 - 4;
	private const double RELIC_Y = 222.0 - 20 - 4;

	// Keeps only: no tiles or portals, so rendering touches no bundled art. Built directly because
	// ParseAsset rejects an asset without tiles.
	private static BlackthornMapService KeepsOnlyMap()
	{
		var benowyc = new BlackthornMapService.Keep(50, "Caer Benowyc", 2, 111.0, 222.0, 3, true);
		return new BlackthornMapService(new BlackthornMapService.BlackthornAssetData([], [benowyc], [], 400));
	}

	[Fact]
	public void GetTooltip_HitTargetsArePerPlot_HiddenRelicsGiveNoRelicTooltip()
	{
		var map = KeepsOnlyMap();
		using var feed = new BlackthornHeraldService();
		feed.ApplySeed(BlackthornKeepsHtml.Parse(RELIC_SEED_HTML));
		var minimap = new ScottPlot.Plot();
		var tab = new ScottPlot.Plot();

		map.Render(tab, feed, showHeat: false, showRelics: false, currentZoneName: null, compact: false);
		map.Render(minimap, feed, showHeat: false, showRelics: true, currentZoneName: null, compact: true);

		map.GetTooltip(minimap, RELIC_X, RELIC_Y).Should().Contain("Albion Strength relic", "the minimap drew the relic diamond");
		map.GetTooltip(tab, RELIC_X, RELIC_Y).Should().NotContain("Albion Strength relic", "the tab hid relics, whatever rendered last");
		map.GetTooltip(tab, 111.0, 222.0).Should().Contain("Caer Benowyc");
	}

	[Fact]
	public void GetTooltip_PlotNeverRendered_ReturnsNull()
	{
		var map = KeepsOnlyMap();
		var rendered = new ScottPlot.Plot();
		map.Render(rendered, null, showHeat: false, showRelics: true, currentZoneName: null, compact: true);

		map.GetTooltip(rendered, 111.0, 222.0).Should().Contain("Caer Benowyc");
		map.GetTooltip(new ScottPlot.Plot(), 111.0, 222.0).Should().BeNull();
	}
}
