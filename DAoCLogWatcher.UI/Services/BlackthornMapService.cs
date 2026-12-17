using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Platform;
using ScottPlot;
using SkiaSharp;

namespace DAoCLogWatcher.UI.Services;

/// <summary>
/// Renders the Blackthorn frontier collage for the warmap surfaces (full tab, sidebar and dashboard
/// minimaps) from <c>Assets/blackthorn_frontier.json</c> + bundled tile art in
/// <c>Assets/blackthorn_map/</c>. Everything draws in the herald site's 0-2000 SVG pixel space (the
/// same space <see cref="BlackthornHeraldService.TryGameToSvg"/> produces), with y negated for
/// ScottPlot exactly like <see cref="ZoneMapService"/> does for the Eden 1408x1536 map.
/// <para>
/// Static geometry comes from the shipped asset; live ownership, siege and death heat only while
/// <see cref="BlackthornHeraldService"/> runs. With no feed the keeps still render in their
/// capture-time owner colours so the collage never depends on network consent.
/// </para>
/// </summary>
public sealed class BlackthornMapService
{
	/// <summary>One collage tile: a frontier zone image in a TileSize (400 px) slot in site SVG space.</summary>
	public sealed record Tile(int ZoneId, double X, double Y, string? Group, string? Name, string Art);

	/// <summary>A keep from the site's map SVG. <c>HomeRealm</c> is its own realm; <c>IconRealm</c>
	/// the owner shown at capture time (icon file name digit, 0 when unknown).</summary>
	public sealed record Keep(int Id, string Name, int HomeRealm, double CenterX, double CenterY, int IconRealm, bool IsRelicPad);

	public sealed record Portal(int Realm, double X, double Y);

	private const double MAP_SIZE = 2000;

	// Site keep <image> elements are 50x40 WITH x="-25" y="-20", so the stored translate is the
	// icon center already. Portal flags are 40x53 with no x/y offset, so their translate is the
	// top-left corner and (20, 26.5) must be added to reach the visual center.
	private const double KEEP_W = 50;
	private const double KEEP_H = 40;
	private const double PORTAL_W = 40;
	private const double PORTAL_H = 53;

	// Heat grid over the collage, same Gaussian approach as the Eden overlay.
	private const int HEAT_GRID = 100;
	private const double HEAT_CELL = MAP_SIZE/HEAT_GRID;
	private const double HEAT_SIGMA = 2.2;

	private BlackthornAssetData? asset;
	private bool loadAttempted;
	private readonly Dictionary<int, SKBitmap?> tileBitmaps = new();
	private SKBitmap? keepR1, keepR2, keepR3;
	private bool iconsLoadAttempted;

	// The service is one singleton drawn into three plots (sidebar, dashboard minimap, war-map tab)
	// with different layers, so hit targets are kept per plot: a tooltip must only name what that
	// plot actually drew.
	private readonly ConditionalWeakTable<Plot, HitTargets> hitsByPlot = new();

	private sealed class HitTargets
	{
		public List<(Keep Keep, BlackthornKeepState? State)> Keeps { get; } = [];

		public List<(BlackthornRelicPlacement Placement, Keep At)> Relics { get; } = [];
	}

	public BlackthornMapService()
	{
	}

	/// <summary>Internal for tests: uses <paramref name="data"/> instead of the shipped asset and
	/// skips the bundled art, so rendering needs no Avalonia asset loader.</summary>
	internal BlackthornMapService(BlackthornAssetData data)
	{
		this.asset = data;
		this.loadAttempted = true;
		this.iconsLoadAttempted = true;
	}

	/// <summary>False when the shipped asset cannot be read; callers then keep the Eden path.</summary>
	public bool IsAvailable => this.Load() != null;

	/// <summary>
	/// Redraws the whole map. <paramref name="feed"/> may be null (no consent/off): keeps then use
	/// their capture-time colours and no heat/relic/siege layers appear.
	/// </summary>
	public void Render(Plot plot, BlackthornHeraldService? feed, bool showHeat, bool showRelics, string? currentZoneName, bool compact)
	{
		var data = this.Load();
		if(data == null)
		{
			this.hitsByPlot.Remove(plot);
			return;
		}

		this.EnsureIconsLoaded();
		plot.Clear();
		var hits = new HitTargets();
		this.hitsByPlot.AddOrUpdate(plot, hits);

		plot.FigureBackground.Color = Color.FromHex("#252525");
		plot.DataBackground.Color = Color.FromHex("#1E1E1E");
		plot.Grid.IsVisible = false;

		// ── tile art, in document order like the site so half-overlaps land the same way ──────
		foreach(var tile in data.Tiles)
		{
			var bmp = this.GetTileBitmap(tile);
			if(bmp != null)
			{
				plot.Add.ImageRect(new Image(bmp), Rect(tile.X, tile.Y, data.TileSize));
			}
		}

		// ── zone borders + labels ──────────────────────────────────────────────────────────────
		foreach(var tile in data.Tiles)
		{
			if(tile.Name == null)
			{
				continue;
			}

			if(!compact)
			{
				var border = plot.Add.Rectangle(tile.X, tile.X + data.TileSize, -(tile.Y + data.TileSize), -tile.Y);
				border.FillColor = Color.FromHex("#000000").WithAlpha(0);
				border.LineColor = GroupColor(tile.Group);
				border.LineWidth = 1.5f;
			}

			// Compact minimaps: the 2000-px collage at ~200 px turns every label into mush, so the
			// small render is pure art + markers. All text lives on the full war-map tab.
			if(compact)
			{
				continue;
			}

			var lbl = plot.Add.Text(tile.Name, tile.X + data.TileSize/2, -(tile.Y + data.TileSize/2));
			lbl.LabelFontSize = 10;
			lbl.LabelFontColor = Color.FromHex("#FFFFFF");
			lbl.LabelBackgroundColor = Color.FromHex("#000000").WithAlpha(0.55);
			lbl.LabelAlignment = Alignment.MiddleCenter;
		}

		// ── live death heat (only with a feed) ─────────────────────────────────────────────────
		if(showHeat&&feed != null)
		{
			this.DrawDeathHeat(plot, feed);
		}

		// ── keeps: live owner colour, else capture-time icon colour ────────────────────────────
		var states = feed?.GetKeepsSnapshot();
		foreach(var keep in data.Keeps)
		{
			var state = states?.FirstOrDefault(s => s.KeepId == keep.Id);
			var owner = state?.OwnerRealm ?? keep.IconRealm;

			if(state?.UnderSiege == true)
			{
				var ring = plot.Add.Marker(keep.CenterX, -keep.CenterY, MarkerShape.OpenCircle, compact?20:26);
				ring.Color = Color.FromHex("#FF8C00");
				ring.LineWidth = 2f;
			}

			DrawKeepIcon(plot, IconFor(owner), keep, compact);
			if(!compact)
			{
				var lbl = plot.Add.Text(keep.Name, keep.CenterX, -(keep.CenterY + KEEP_H/2 + 2));
				lbl.LabelFontSize = 9;
				lbl.LabelFontColor = Color.FromHex("#FFFFFF");
				lbl.LabelBackgroundColor = Color.FromHex("#000000").WithAlpha(0.6);
				lbl.LabelAlignment = Alignment.UpperCenter;
			}

			hits.Keeps.Add((keep, state));
		}

		// ── relic pads (seed-only positions) ───────────────────────────────────────────────────
		if(showRelics&&feed != null)
		{
			foreach(var placement in feed.GetRelicsSnapshot())
			{
				var host = data.Keeps.FirstOrDefault(k => k.Id == placement.KeepId);
				if(host == null)
				{
					continue;
				}

				var m = plot.Add.Marker(host.CenterX - KEEP_W/2 - 4, -(host.CenterY - KEEP_H/2 - 4), MarkerShape.FilledDiamond, compact?7:11);
				m.Color = GroupColor(RealmGroup(placement.OriginRealm));
				hits.Relics.Add((placement, host));
			}
		}

		// ── portals ────────────────────────────────────────────────────────────────────────────
		foreach(var portal in data.Portals)
		{
			var p = plot.Add.Marker(portal.X + PORTAL_W/2, -(portal.Y + PORTAL_H/2), MarkerShape.FilledTriangleUp, compact?6:9);
			p.Color = GroupColor(RealmGroup(portal.Realm));
		}

		// ── Darkness Falls owner banner ────────────────────────────────────────────────────────
		if(!compact)
		{
			var df = feed?.GetDarknessFallsOwner();
			if(!string.IsNullOrEmpty(df))
			{
				var t = plot.Add.Text($"Darkness Falls: {df}", 16, -18);
				t.LabelFontSize = 11;
				t.LabelFontColor = Color.FromHex("#FFFFFF");
				t.LabelBackgroundColor = GroupColor(RealmGroup(Realms.IdOf(df))).WithAlpha(0.75);
				t.LabelAlignment = Alignment.UpperLeft;
			}
		}

		// ── current-zone highlight ─────────────────────────────────────────────────────────────
		var here = currentZoneName == null?null:data.Tiles.FirstOrDefault(t => TileMatchesZone(t.Name, currentZoneName));
		if(here != null)
		{
			var rect = plot.Add.Rectangle(here.X, here.X + data.TileSize, -(here.Y + data.TileSize), -here.Y);
			rect.FillColor = Color.FromHex("#000000").WithAlpha(0);
			rect.LineColor = Color.FromHex("#FFCC00");
			rect.LineWidth = 2.5f;
		}

		plot.Axes.SetLimits(-10, MAP_SIZE + 10, -(MAP_SIZE + 10), 10);
	}

	/// <summary>Axis limits zoomed onto the tile hosting <paramref name="zoneName"/>, or the full
	/// collage when no tile matches. Returns false when the asset is unavailable.</summary>
	public bool TryFocusZone(Plot plot, string zoneName, double margin)
	{
		var data = this.Load();
		if(data == null)
		{
			return false;
		}

		var tile = data.Tiles.FirstOrDefault(t => TileMatchesZone(t.Name, zoneName));
		if(tile == null)
		{
			plot.Axes.SetLimits(-10, MAP_SIZE + 10, -(MAP_SIZE + 10), 10);
			return false;
		}

		plot.Axes.SetLimits(tile.X - margin, tile.X + data.TileSize + margin, -(tile.Y + data.TileSize + margin), -(tile.Y - margin));
		return true;
	}

	/// <summary>Tooltip for the keep under the cursor on <paramref name="plot"/>, or null. Takes site SVG
	/// coordinates (y positive downward), so callers pass the plot's <c>-coords.Y</c>. Also covers relic diamonds, which name the relic and its host keep.
	/// Only targets drawn by the last <see cref="Render"/> into that same plot count.</summary>
	public string? GetTooltip(Plot plot, double x, double y)
	{
		if(!this.hitsByPlot.TryGetValue(plot, out var hits))
		{
			return null;
		}

		foreach(var (placement, at) in hits.Relics)
		{
			if(Math.Abs(at.CenterX - KEEP_W/2 - 4 - x) <= 12&&Math.Abs(at.CenterY - KEEP_H/2 - 4 - y) <= 12)
			{
				return BlackthornRelicTooltip(placement, at);
			}
		}

		Keep? best = null;
		BlackthornKeepState? bestState = null;
		var bestDist = double.MaxValue;

		foreach(var (keep, state) in hits.Keeps)
		{
			var dx = Math.Abs(keep.CenterX - x);
			var dy = Math.Abs(keep.CenterY - y);
			if(dx <= 30&&dy <= 30&&dx + dy < bestDist)
			{
				bestDist = dx + dy;
				best = keep;
				bestState = state;
			}
		}

		return best == null?null:BuildKeepTooltip(best, bestState);
	}

	// ── internals ──────────────────────────────────────────────────────────────────────────────

	internal sealed record BlackthornAssetData(List<Tile> Tiles, List<Keep> Keeps, List<Portal> Portals, double TileSize);

	private BlackthornAssetData? Load()
	{
		if(this.loadAttempted)
		{
			return this.asset;
		}

		this.loadAttempted = true;
		try
		{
			using var stream = AssetLoader.Open(new Uri("avares://DAoCLogWatcher.UI/Assets/blackthorn_frontier.json"));
			using var reader = new StreamReader(stream);
			this.asset = ParseAsset(reader.ReadToEnd());
		}
		catch(Exception ex)
		{
			AppLog.Exception("blackthorn-map-asset", ex);
			this.asset = null;
		}

		return this.asset;
	}

	/// <summary>Internal for tests: parses the shipped asset JSON shape.</summary>
	internal static BlackthornAssetData? ParseAsset(string json)
	{
		using var doc = JsonDocument.Parse(json);
		if(!doc.RootElement.TryGetProperty("map", out var mapEl))
		{
			return null;
		}

		var tileSize = mapEl.TryGetProperty("tileSize", out var tsEl)&&tsEl.TryGetInt32(out var ts)?ts:400;

		var tiles = new List<Tile>();
		foreach(var t in EnumerateArray(mapEl, "tiles"))
		{
			var zoneId = GetInt(t, "zoneId");
			var x = GetDouble(t, "x");
			var y = GetDouble(t, "y");
			tiles.Add(new Tile(zoneId, x, y, GetString(t, "group"), GetString(t, "name"), GetString(t, "art") ?? $"z{zoneId:d3}.png"));
		}

		var keeps = new List<Keep>();
		foreach(var k in EnumerateArray(mapEl, "keeps"))
		{
			var id = GetInt(k, "id");
			var name = GetString(k, "name") ?? $"Keep {id}";
			var home = Realms.IdOf(GetString(k, "homeRealm"));
			var x = GetDouble(k, "x");
			var y = GetDouble(k, "y");
			var iconRealm = IconRealmOf(GetString(k, "icon"));
			var pad = k.TryGetProperty("isRelicPad", out var pEl)&&pEl.ValueKind == JsonValueKind.True;
			keeps.Add(new Keep(id, name, home, x, y, iconRealm, pad));
		}

		var portals = new List<Portal>();
		foreach(var p in EnumerateArray(mapEl, "portals"))
		{
			portals.Add(new Portal(Realms.IdOf(GetString(p, "realm")), GetDouble(p, "x"), GetDouble(p, "y")));
		}

		return tiles.Count == 0?null:new BlackthornAssetData(tiles, keeps, portals, tileSize);
	}

	private static IEnumerable<JsonElement> EnumerateArray(JsonElement root, string name)
	{
		return root.TryGetProperty(name, out var el)&&el.ValueKind == JsonValueKind.Array?el.EnumerateArray():[];
	}

	private static int GetInt(JsonElement el, string name)
	{
		return el.TryGetProperty(name, out var v)&&v.TryGetInt32(out var i)?i:0;
	}

	private static double GetDouble(JsonElement el, string name)
	{
		if(!el.TryGetProperty(name, out var v))
		{
			return 0;
		}

		if(v.ValueKind == JsonValueKind.Number&&v.TryGetDouble(out var d))
		{
			return d;
		}

		return v.ValueKind == JsonValueKind.String&&double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p)?p:0;
	}

	private static string? GetString(JsonElement el, string name)
	{
		return el.TryGetProperty(name, out var v)&&v.ValueKind == JsonValueKind.String?v.GetString():null;
	}

	/// <summary>Site icons are keepN.png / keepRelicN.png; the digit is the realm shown at capture.</summary>
	private static int IconRealmOf(string? icon)
	{
		if(string.IsNullOrEmpty(icon))
		{
			return 0;
		}

		foreach(var c in icon)
		{
			if(char.IsAsciiDigit(c))
			{
				return c - '0';
			}
		}

		return 0;
	}

	private static string? RealmGroup(int realmId)
	{
		return realmId switch
		       {
				       1 => "alb", 2 => "mid", 3 => "hib", _ => null
		       };
	}

	// Classic realm identity colours, matching AppRealm* in App.axaml.
	private static Color GroupColor(string? group)
	{
		return group switch
		       {
				       "alb" => Color.FromHex("#CC4444"),
				       "mid" => Color.FromHex("#4488FF"),
				       "hib" => Color.FromHex("#44AA55"),
				       "thid" => Color.FromHex("#8E44AD"),
				       _ => Color.FromHex("#888888")
		       };
	}

	/// <summary>Zone names from chat.log vs asset tile names, e.g. "Pennine Mountains".</summary>
	internal static bool TileMatchesZone(string? tileName, string zoneName)
	{
		return !string.IsNullOrEmpty(tileName)&&string.Equals(tileName.Trim(), zoneName.Trim(), StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>Tooltip text for a keep row: live state when available, asset identity otherwise.</summary>
	internal static string BuildKeepTooltip(Keep keep, BlackthornKeepState? state)
	{
		var owner = BlackthornKeepState.RealmName(state?.OwnerRealm ?? keep.IconRealm);
		var lines = $"{keep.Name}\n{owner}";

		if(state?.Guild is { } guild)
		{
			lines += $" · {guild}";
		}

		if(state?.UnderSiege == true)
		{
			lines += "\nUNDER SIEGE";
		}
		else if(state != null&&state.CapturedUnix > 0)
		{
			var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - state.CapturedUnix;
			if(age < 0)
			{
				age = 0;
			}

			var span = TimeSpan.FromSeconds(age);
			var ageText = span.TotalHours >= 1?$"{(int)span.TotalHours}h {span.Minutes}min":$"{span.Minutes}min";
			lines += $"\nCaptured {ageText} ago";
		}

		return lines;
	}

	internal static string BlackthornRelicTooltip(BlackthornRelicPlacement placement, Keep host)
	{
		var typeName = placement.Type == 0?"Strength":"Power";
		return $"{BlackthornKeepState.RealmName(placement.OriginRealm)} {typeName} relic\nResting at: {host.Name}\n(last known: seed page)";
	}

	private static CoordinateRect Rect(double x, double y, double size)
	{
		// y flipped like every other layer.
		return new CoordinateRect(x, x + size, -(y + size), -y);
	}

	private void DrawDeathHeat(Plot plot, BlackthornHeraldService feed)
	{
		var deaths = feed.GetDeathsSnapshot();
		if(deaths.Count == 0)
		{
			return;
		}

		var grid = new double[HEAT_GRID, HEAT_GRID];
		var has = false;

		foreach(var death in deaths)
		{
			if(!BlackthornHeraldService.TryGameToSvg(death.ZoneId, death.GameX, death.GameY, out var sx, out var sy))
			{
				continue;
			}

			if(sx < 0||sx > MAP_SIZE||sy < 0||sy > MAP_SIZE)
			{
				continue;
			}

			var weight = 1.0 + Math.Min(3.0, death.VictimRealmPoints/400000.0);
			ApplyGaussian(grid, sx/HEAT_CELL, sy/HEAT_CELL, weight);
			has = true;
		}

		if(!has)
		{
			return;
		}

		var heatData = new double[HEAT_GRID, HEAT_GRID];
		for(var r = 0; r < HEAT_GRID; r++)
		{
			for(var c = 0; c < HEAT_GRID; c++)
			{
				heatData[r, c] = grid[r, c] > 0?grid[r, c]:double.NaN;
			}
		}

		var hm = plot.Add.Heatmap(heatData);
		hm.Colormap = new AlphaScaledTurbo();
		hm.Rectangle = new CoordinateRect(0, MAP_SIZE, -MAP_SIZE, 0);
	}

	private static void ApplyGaussian(double[,] grid, double gx, double gy, double weight)
	{
		var cx = Math.Clamp((int)gx, 0, HEAT_GRID - 1);
		var cy = Math.Clamp((int)gy, 0, HEAT_GRID - 1);
		var radius = (int)Math.Ceiling(HEAT_SIGMA*3);
		var sigma2 = 2.0*HEAT_SIGMA*HEAT_SIGMA;

		for(var dr = -radius; dr <= radius; dr++)
		{
			for(var dc = -radius; dc <= radius; dc++)
			{
				var r = cy + dr;
				var c = cx + dc;
				if(r < 0||r >= HEAT_GRID||c < 0||c >= HEAT_GRID)
				{
					continue;
				}

				var dist2 = dr*dr + (double)dc*dc;
				grid[r, c] += weight*Math.Exp(-dist2/sigma2);
			}
		}
	}

	private static void DrawKeepIcon(Plot plot, SKBitmap? bmp, Keep keep, bool compact)
	{
		var scale = compact?0.62:1.0;
		var hw = KEEP_W/2*scale;
		var hh = KEEP_H/2*scale;

		if(bmp == null)
		{
			var m = plot.Add.Marker(keep.CenterX, -keep.CenterY, MarkerShape.FilledCircle, 8);
			m.Color = GroupColor(RealmGroup(keep.IconRealm));
			return;
		}

		plot.Add.ImageRect(new Image(bmp), new CoordinateRect(keep.CenterX - hw, keep.CenterX + hw, -(keep.CenterY + hh), -(keep.CenterY - hh)));
	}

	private SKBitmap? IconFor(int realm)
	{
		return realm switch
		       {
				       1 => this.keepR1, 2 => this.keepR2, 3 => this.keepR3, _ => this.keepR2
		       };
	}

	private SKBitmap? GetTileBitmap(Tile tile)
	{
		if(this.tileBitmaps.TryGetValue(tile.ZoneId, out var cached))
		{
			return cached;
		}

		SKBitmap? bmp = null;
		try
		{
			using var stream = AssetLoader.Open(new Uri($"avares://DAoCLogWatcher.UI/Assets/blackthorn_map/tile_{tile.ZoneId}.jpg"));
			bmp = SKBitmap.Decode(stream);
		}
		catch(Exception ex)
		{
			AppLog.Exception("blackthorn-map-tile", ex);
		}

		this.tileBitmaps[tile.ZoneId] = bmp;
		return bmp;
	}

	private void EnsureIconsLoaded()
	{
		if(this.iconsLoadAttempted)
		{
			return;
		}

		this.iconsLoadAttempted = true;
		this.keepR1 = DecodeAsset("avares://DAoCLogWatcher.UI/Assets/map/keep_r1.png");
		this.keepR2 = DecodeAsset("avares://DAoCLogWatcher.UI/Assets/map/keep_r2.png");
		this.keepR3 = DecodeAsset("avares://DAoCLogWatcher.UI/Assets/map/keep_r3.png");
	}

	private static SKBitmap? DecodeAsset(string uri)
	{
		try
		{
			using var stream = AssetLoader.Open(new Uri(uri));
			return SKBitmap.Decode(stream);
		}
		catch(Exception ex)
		{
			AppLog.Exception("blackthorn-map-icon", ex);
			return null;
		}
	}
}
