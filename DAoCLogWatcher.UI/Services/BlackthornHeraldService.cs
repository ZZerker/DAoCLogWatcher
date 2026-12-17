using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DAoCLogWatcher.UI.Services;

/// <summary>
/// Blackthorn's answer to Eden's <see cref="WarmapWebSocketService"/>: a live keep/siege/death feed
/// from the herald site. The site publishes no full-state snapshot, so the feed seeds from the
/// static <c>/keeps</c> HTML page (ownership, relic-on-pad placement, Darkness Falls owner) before
/// every connection attempt (once at startup and again after any drop, since relic moves are only
/// visible in the page, never pushed) and then applies deltas from
/// <c>wss://herald.blackthorn-daoc.com/ws/</c> exactly as the site's own websocket.js does.
/// <para>
/// Traffic is intentionally minimal: one GET per connection attempt plus a re-seed GET every
/// 10 minutes, and one persistent socket with a 30 s protocol heartbeat. It runs only while the
/// resolved server is Blackthorn, like the Eden warmap runs only while it is Eden.
/// </para>
/// </summary>
public sealed class BlackthornHeraldService: IDisposable
{
	private const string KEEPS_URL = "https://herald.blackthorn-daoc.com/keeps";
	private const string WS_URI = "wss://herald.blackthorn-daoc.com/ws/";
	private const string USER_AGENT = "DAoCLogWatcher (https://github.com/ZZerker/DAoCLogWatcher)";

	private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan MinReconnect = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan MaxReconnect = TimeSpan.FromSeconds(30);
	// The herald backend polls its DB roughly every 90 s and pushes only changed rows, so a keep
	// captured while our socket sat between seed and connect is never replayed. A slow re-seed
	// bounds that drift to one interval; 73 KB / 10 min is negligible next to the heartbeat.
	private static readonly TimeSpan ReseedInterval = TimeSpan.FromMinutes(10);
	// The site flags data stale well past its 30 s heartbeat; 90 s means several beats were missed.
	private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);
	// Mirrors the site's death-dot lifetime: 2 min visible + 5 s fade before removal.
	private const long DEATH_EXPIRY_MS = 125 * 1000;

	private readonly Dictionary<int, BlackthornKeepState> keeps = new();
	private readonly List<BlackthornRelicPlacement> relics = [];
	private readonly List<(BlackthornDeath Death, long ReceivedMs)> deaths = [];
	private readonly Lock stateLock = new();

	private static readonly HttpClient Http = CreateClient();
	private CancellationTokenSource? cts;
	private Timer? reseedTimer;
	private int seedInProgress;
	private DateTime lastMessageUtc = DateTime.MinValue;
	private string? darknessFallsOwner;
	private bool seeded;

	public event EventHandler? KeepsUpdated;

	public event EventHandler? RelicsUpdated;

	public event EventHandler? DeathsUpdated;

	public bool IsRunning { get; private set; }

	/// <summary>False keeps <see cref="Start"/> from opening any connection, so tests that resolve
	/// Blackthorn never reach the herald site.</summary>
	internal bool ConnectEnabled { get; init; } = true;

	/// <summary>True once the HTML seed succeeded; live deltas work either way but the map is incomplete before this.</summary>
	public bool IsSeeded
	{
		get
		{
			lock(this.stateLock)
			{
				return this.seeded;
			}
		}
	}

	/// <summary>True when running but no socket message (or pong) has arrived within <see cref="StaleAfter"/>.</summary>
	public bool IsStale
	{
		get
		{
			if(!this.IsRunning)
			{
				return false;
			}

			lock(this.stateLock)
			{
				return DateTime.UtcNow - this.lastMessageUtc > StaleAfter;
			}
		}
	}

	private static HttpClient CreateClient()
	{
		var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
		client.DefaultRequestHeaders.UserAgent.ParseAdd(USER_AGENT);
		return client;
	}

	public void Start()
	{
		if(this.IsRunning)
		{
			return;
		}

		this.IsRunning = true;
		if(!this.ConnectEnabled)
		{
			return;
		}

		this.cts = new CancellationTokenSource();
		// Captured, not read from this.cts at tick time: a tick racing Stop() would see a null or
		// disposed source. The captured token is already cancelled then, so the late seed is a no-op.
		var token = this.cts.Token;
		this.reseedTimer = new Timer(_ => _ = this.SeedAsync(token), null, ReseedInterval, ReseedInterval);
		_ = this.RunAsync(token);
	}

	/// <summary>
	/// Stops the feed and drops all cached state so widgets fall back to their empty look. Called when
	/// the resolved server is Eden. Idempotent.
	/// </summary>
	public void Stop()
	{
		if(!this.IsRunning)
		{
			return;
		}

		this.IsRunning = false;
		this.cts?.Cancel();
		this.cts?.Dispose();
		this.cts = null;
		this.reseedTimer?.Dispose();
		this.reseedTimer = null;

		lock(this.stateLock)
		{
			this.keeps.Clear();
			this.relics.Clear();
			this.deaths.Clear();
			this.darknessFallsOwner = null;
			this.seeded = false;
			this.lastMessageUtc = DateTime.MinValue;
		}

		this.KeepsUpdated?.Invoke(this, EventArgs.Empty);
		this.RelicsUpdated?.Invoke(this, EventArgs.Empty);
		this.DeathsUpdated?.Invoke(this, EventArgs.Empty);
	}

	public IReadOnlyList<BlackthornKeepState> GetKeepsSnapshot()
	{
		lock(this.stateLock)
		{
			return new List<BlackthornKeepState>(this.keeps.Values);
		}
	}

	public IReadOnlyList<BlackthornRelicPlacement> GetRelicsSnapshot()
	{
		lock(this.stateLock)
		{
			return new List<BlackthornRelicPlacement>(this.relics);
		}
	}

	public string? GetDarknessFallsOwner()
	{
		lock(this.stateLock)
		{
			return this.darknessFallsOwner;
		}
	}

	/// <summary>Deaths still inside the site's dot lifetime, oldest first.</summary>
	public IReadOnlyList<BlackthornDeath> GetDeathsSnapshot()
	{
		var cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - DEATH_EXPIRY_MS;
		lock(this.stateLock)
		{
			var list = new List<BlackthornDeath>();
			foreach(var (death, ms) in this.deaths)
			{
				if(ms > cutoff)
				{
					list.Add(death);
				}
			}

			return list;
		}
	}

	/// <summary>
	/// Converts a DAoC game coordinate (from <c>player_death</c>) to the site's 0-2000 collage pixel
	/// space, using the same per-frontier transforms the herald's own mapDaocToSvg applies. Returns
	/// false for a zone the site does not plot (non-frontier zones).
	/// </summary>
	public static bool TryGameToSvg(int zoneId, double gameX, double gameY, out double svgX, out double svgY)
	{
		svgX = svgY = 0;

		if(zoneId == 238)
		{
			// Thidranki is offset onto the collage's right side.
			svgX = (gameX - 528228) / 165 + 1400;
			svgY = (gameY - 594928) / 165;
			return true;
		}

		if(AlbionZones.Contains(zoneId))
		{
			svgX = (gameX - 502000) / 167;
			svgY = (gameY - 290500) / 165;
			return true;
		}

		if(HiberniaZones.Contains(zoneId))
		{
			svgX = (gameX - 292000) / 163;
			svgY = (gameY - 160000) / 163;
			return true;
		}

		if(MidgardZones.Contains(zoneId))
		{
			svgX = (gameX - 460000) / 165;
			svgY = (gameY - 509000) / 167;
			return true;
		}

		return false;
	}

	private static readonly HashSet<int> AlbionZones = [1, 2, 51, 151, 152, 153, 163, 239];
	private static readonly HashSet<int> MidgardZones = [100, 101, 105, 164, 240, 250, 251, 252];
	private static readonly HashSet<int> HiberniaZones = [200, 201, 165, 241, 253, 254, 255];

	private async Task RunAsync(CancellationToken ct)
	{
		var reconnect = MinReconnect;

		while(!ct.IsCancellationRequested)
		{
			// Seed before every connection attempt: once at startup, and again after any drop,
			// because relic moves are only visible in the static page: the socket never pushes them.
			await this.SeedAsync(ct);

			try
			{
				await this.RunConnectionAsync(ct);
				reconnect = MinReconnect;
			}
			catch(OperationCanceledException)
			{
				break;
			}
			catch
			{
				// connection lost or refused: back off before retrying, like the site's client
			}

			if(ct.IsCancellationRequested)
			{
				break;
			}

			await Task.Delay(reconnect, ct).ConfigureAwait(false);
			reconnect = TimeSpan.FromSeconds(Math.Min(reconnect.TotalSeconds * 2, MaxReconnect.TotalSeconds));
		}
	}

	/// <summary>Merges a parsed keeps-page seed into the live state. Internal for tests.</summary>
	internal void ApplySeed(BlackthornSeedResult seed)
	{
		lock(this.stateLock)
		{
			foreach(var keep in seed.Keeps)
			{
				// The page carries no siege state, so a keep we already flagged stays flagged.
				this.keeps[keep.KeepId] = this.keeps.TryGetValue(keep.KeepId, out var existing)&&existing.UnderSiege
						?keep with { UnderSiege = true }
						:keep;
			}

			this.relics.Clear();
			this.relics.AddRange(seed.Relics);
			this.darknessFallsOwner = seed.DarknessFallsOwner;
			this.seeded = this.keeps.Count > 0;
		}

		this.KeepsUpdated?.Invoke(this, EventArgs.Empty);
		this.RelicsUpdated?.Invoke(this, EventArgs.Empty);
	}

	private async Task SeedAsync(CancellationToken ct)
	{
		// The periodic re-seed timer and the connect path can overlap; never run two fetches.
		if(Interlocked.CompareExchange(ref this.seedInProgress, 1, 0) != 0)
		{
			return;
		}

		try
		{
			var html = await Http.GetStringAsync(KEEPS_URL, ct);
			this.ApplySeed(BlackthornKeepsHtml.Parse(html));
		}
		catch(OperationCanceledException)
		{
			// stopping
		}
		catch(Exception ex)
		{
			AppLog.Exception("blackthorn-herald-seed", ex);
		}
		finally
		{
			Interlocked.Exchange(ref this.seedInProgress, 0);
		}
	}

	private async Task RunConnectionAsync(CancellationToken ct)
	{
		using var ws = new ClientWebSocket();
		ws.Options.SetRequestHeader("User-Agent", USER_AGENT);
		await ws.ConnectAsync(new Uri(WS_URI), ct);

		var pingBytes = Encoding.UTF8.GetBytes("{\"type\":\"ping\"}");
		using var pingTimer = new PeriodicTimer(PingInterval);

		var receiveTask = this.ReceiveLoopAsync(ws, ct);

		while(!ct.IsCancellationRequested&&ws.State == WebSocketState.Open)
		{
			if(!await pingTimer.WaitForNextTickAsync(ct).ConfigureAwait(false))
			{
				break;
			}

			if(receiveTask.IsCompleted)
			{
				break;
			}

			await ws.SendAsync(pingBytes, WebSocketMessageType.Text, true, ct);
		}

		await receiveTask.ConfigureAwait(false);
	}

	private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
	{
		var chunk = new byte[16384];
		using var ms = new MemoryStream();

		while(ws.State == WebSocketState.Open&&!ct.IsCancellationRequested)
		{
			ms.SetLength(0);
			WebSocketReceiveResult result;

			do
			{
				result = await ws.ReceiveAsync(chunk, ct);
				if(result.MessageType == WebSocketMessageType.Close)
				{
					return;
				}

				ms.Write(chunk, 0, result.Count);
			} while(!result.EndOfMessage);

			lock(this.stateLock)
			{
				this.lastMessageUtc = DateTime.UtcNow;
			}

			var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
			this.ProcessMessage(json);
		}
	}

	/// <summary>Internal for tests: feeds one raw server message through the parsers.</summary>
	internal void ProcessMessage(string json)
	{
		JsonDocument doc;
		try
		{
			doc = JsonDocument.Parse(json);
		}
		catch(JsonException)
		{
			return;
		}

		using(doc)
		{
			var root = doc.RootElement;
			if(!root.TryGetProperty("type", out var typeEl))
			{
				return;
			}

			var type = typeEl.GetString();
			switch(type)
			{
				case "update":
					this.ProcessKeepUpdate(root);
					break;
				case "keep_siege_update":
					this.ProcessSiege(root);
					break;
				case "player_death":
					this.ProcessDeath(root);
					break;
				default:
					// "pong" and anything unrecognized: the heartbeat already refreshed lastMessageUtc.
					break;
			}
		}
	}

	private void ProcessKeepUpdate(JsonElement root)
	{
		if(!root.TryGetProperty("table", out var tableEl)
				||!string.Equals(tableEl.GetString(), "keep", StringComparison.OrdinalIgnoreCase))
		{
			return;
		}

		if(!root.TryGetProperty("data", out var data)
				||!data.TryGetProperty("KeepID", out var idEl)
				||!idEl.TryGetInt32(out var keepId))
		{
			return;
		}

		lock(this.stateLock)
		{
			var existing = this.keeps.GetValueOrDefault(keepId);

			var realm = data.TryGetProperty("Realm", out var rEl)&&rEl.TryGetInt32(out var r)?r:existing?.OwnerRealm ?? 0;
			var name = (data.TryGetProperty("Name", out var nEl)?nEl.GetString():null) ?? existing?.Name ?? "";
			var guild = data.TryGetProperty("ClaimedGuildName", out var gEl)?NullIfBlank(gEl.GetString()):existing?.Guild;
			var captured = data.TryGetProperty("CapturedTimestamp", out var tEl)&&tEl.TryGetInt64(out var ts)
					?ts
					:existing?.CapturedUnix ?? 0L;

			// Siege is push-only on its own message; a keep update must not clobber it.
			this.keeps[keepId] = new BlackthornKeepState(keepId, name!, realm, guild, captured, existing?.UnderSiege ?? false);

			// The keep payload doubles as the Darkness Falls carrier in the site's own handler.
			if(data.TryGetProperty("DarknessFallsOwner", out var dfEl)&&dfEl.ValueKind == JsonValueKind.String)
			{
				this.darknessFallsOwner = NullIfBlank(dfEl.GetString());
			}
		}

		this.KeepsUpdated?.Invoke(this, EventArgs.Empty);
	}

	private void ProcessSiege(JsonElement root)
	{
		if(!root.TryGetProperty("data", out var data)
				||!data.TryGetProperty("keep_id", out var idEl)
				||!idEl.TryGetInt32(out var keepId)
				||!data.TryGetProperty("status", out var statusEl))
		{
			return;
		}

		var underSiege = string.Equals(statusEl.GetString(), "under_siege", StringComparison.OrdinalIgnoreCase);

		lock(this.stateLock)
		{
			if(!this.keeps.TryGetValue(keepId, out var existing))
			{
				// Siege arrived for a keep the seed never listed (rare pre-seed race): record it bare.
				this.keeps[keepId] = new BlackthornKeepState(keepId, "", 0, null, 0, underSiege);
			}
			else
			{
				this.keeps[keepId] = existing with { UnderSiege = underSiege };
			}
		}

		this.KeepsUpdated?.Invoke(this, EventArgs.Empty);
	}

	private void ProcessDeath(JsonElement root)
	{
		if(!root.TryGetProperty("data", out var data))
		{
			return;
		}

		var victim = data.TryGetProperty("victim_name", out var vEl)?vEl.GetString():null;
		var killer = data.TryGetProperty("killer_name", out var kEl)?kEl.GetString():null;
		if(string.IsNullOrEmpty(victim)||string.IsNullOrEmpty(killer))
		{
			return;
		}

		var zone = data.TryGetProperty("zone_id", out var zEl)&&zEl.TryGetInt32(out var z)?z:0;
		var x = data.TryGetProperty("x_coord", out var xEl)&&xEl.TryGetInt32(out var xv)?xv:0;
		var y = data.TryGetProperty("y_coord", out var yEl)&&yEl.TryGetInt32(out var yv)?yv:0;
		var rps = data.TryGetProperty("victim_realm_points", out var rEl)&&rEl.TryGetInt32(out var rv)?rv:0;

		var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		var death = new BlackthornDeath(victim!, killer!, zone, x, y, rps, DateTime.UtcNow);

		lock(this.stateLock)
		{
			this.deaths.Add((death, now));
			var cutoff = now - DEATH_EXPIRY_MS;
			this.deaths.RemoveAll(d => d.ReceivedMs <= cutoff);
		}

		this.DeathsUpdated?.Invoke(this, EventArgs.Empty);
	}

	private static string? NullIfBlank(string? s)
	{
		return string.IsNullOrWhiteSpace(s)?null:s;
	}

	public void Dispose()
	{
		this.cts?.Cancel();
		this.cts?.Dispose();
		this.reseedTimer?.Dispose();
		this.reseedTimer = null;
		this.IsRunning = false;
	}
}
