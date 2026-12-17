using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using DAoCLogWatcher.Core.Models;

namespace DAoCLogWatcher.Core.Parsing;

public sealed partial class RealmPointParser
{
	public const string RESTED_BONUS_SUB_SOURCE = "Rested Bonus";
	public const string KEEP_CAPTURE_SUB_SOURCE = "Keep Capture";
	public const string KEEP_DEFENSE_SUB_SOURCE = "Keep Defense";
	public const string KEEP_LEVEL_SUB_SOURCE = "Keep Level";

	// Blackthorn writes the capture broadcast before the bare RP line, in the same second.
	private const double RECENT_CAPTURE_CLASSIFICATION_SECONDS = 1;

	// Blackthorn kill broadcasts precede the bare "You get N realm points!" line by at most a
	// second or two; periodic war-effort rewards arrive on a 3 minute cadence, so this window
	// must stay far below that to never classify a tick reward as a kill.
	private const double RECENT_KILL_CLASSIFICATION_SECONDS = 5;

	private const double RECENT_KILL_ADDS_SECONDS = 1;

	// Hourly installments of an N-installment schedule are all paid within N hours; one hour of
	// slack, then the budget is dropped so a stale schedule cannot claim an unrelated gain.
	private const double SIEGE_BUDGET_SLACK_HOURS = 1;

	private const string CHAT_LOG_OPENED_MARKER = "*** Chat Log Opened:";

	private static readonly Regex RealmPointRegex = GenerateRealmPointRegex();
	private static readonly Regex MissionPayoutRegex = GenerateMissionPayoutRegex();

	private enum ParserState
	{
		Idle,
		AwaitingParticipation,
		AwaitingRelicCapture,
		AwaitingFairFight
	}

	// A kill/capture confirmation can be separated from its RP line by unrelated
	// chatter (spell-cast notices, etc.). Skip up to this many such lines before
	// giving up and classifying the pending entry as Misc.
	private const int MAX_PARTICIPATION_SKIPS = 6;

	private RealmPointEntry? pendingEntry;
	// One line can produce several entries (a flushed pending gain, its deferred rested bonus, and
	// the RP line that forced the flush). TryParse returns one entry per call, so the rest wait
	// here in chronological order and drain on the following calls.
	private readonly Queue<RealmPointEntry> bufferedEntries = new();
	private ParserState state = ParserState.Idle;
	private int participationSkips;

	// Kill broadcast passed in for the current line by LogLineParser. Evaluated ONCE when a bare
	// RP line arrives (Blackthorn kill clusters broadcast the kill before the RP line; tick
	// rewards have no preceding kill). The stored adjacency decides unconfirmed flushes.
	private KillEvent? recentKill;
	private bool pendingKillAdjacent;

	// The kill broadcast that was adjacent (before) the pending bare RP line. Its victim is the
	// correct attribution for the pending gain: in a zerg, dozens of OTHER kills broadcast
	// between the RP line and the flush, and the global "last kill" would then name a random
	// one (e.g. a same-realm player's death) as the victim.
	private KillEvent? pendingKill;
	private string? characterName;

	// Rested bonus RP that arrived while a bare RP gain is still awaiting its confirmation:
	// emitted after it, with its source, once the source is known.
	private readonly List<(TimeOnly Timestamp, int Points, string RawLine)> pendingRested = [];

	// Blackthorn siege installments: "Siege of X: you earned N realm points (base N), paid in 10
	// hourly installments." announces the SCHEDULE; the RP itself arrives later as bare
	// "You get N realm points!" lines with no kill broadcast and no war-effort marker. Each
	// announcement opens a budget; a bare gain whose amount matches an open installment exactly
	// (kills fluctuate, installments are flat) is classified Siege and consumes one unit.
	private readonly List<(int Remaining, int Value, string Keep, TimeOnly Announced, int Count)> siegeBudgets = [];
	private string? pendingSiegeSubSource;

	// Last "The forces of X have captured Y!" broadcast. Judged once when a bare RP line creates its
	// pending entry, like kill adjacency, because the broadcast precedes the RP line.
	private TimeOnly? lastCaptureTimestamp;
	private string? lastCaptureKeep;
	private bool pendingCaptureAdjacent;
	private string? pendingCaptureKeep;

	// Blackthorn "Your kill adds N RP to the siege of X!" precedes the RP line of a player kill in
	// the same second, even when no kill broadcast exists. Judged once at pending creation.
	private TimeOnly? lastKillAddsTimestamp;

	// Source of the most recently emitted entry; inherited by rested bonus RP so that a
	// "rested bonus" line riding a kill stays a PlayerKill in the source breakdown.
	private RealmPointSource? lastConfirmedSource;

	public void Reset()
	{
		this.pendingEntry = null;
		this.bufferedEntries.Clear();
		this.state = ParserState.Idle;
		this.participationSkips = 0;
		this.recentKill = null;
		this.pendingKillAdjacent = false;
		this.pendingKill = null;
		this.characterName = null;
		this.pendingRested.Clear();
		this.lastConfirmedSource = null;
		this.siegeBudgets.Clear();
		this.pendingSiegeSubSource = null;
		this.lastCaptureTimestamp = null;
		this.lastCaptureKeep = null;
		this.pendingCaptureAdjacent = false;
		this.pendingCaptureKeep = null;
		this.lastKillAddsTimestamp = null;
	}

	// Evidence remembered across lines that must not leak into the next game session. Pending and
	// buffered entries are left alone: they flush normally and dropping them would lose RP.
	private void ClearSessionEvidence()
	{
		this.siegeBudgets.Clear();
		this.lastCaptureTimestamp = null;
		this.lastCaptureKeep = null;
		this.lastKillAddsTimestamp = null;
	}

	public bool TryParse(string line, out RealmPointEntry? entry)
	{
		return this.TryParse(line, null, null, out entry);
	}

	public bool TryParse(string line, KillEvent? recentKill, string? characterName, out RealmPointEntry? entry)
	{
		this.recentKill = recentKill;
		this.characterName = characterName;

		// LogWatcher skips blank lines without yielding, so an entry dequeued here would be lost.
		if(string.IsNullOrWhiteSpace(line))
		{
			entry = null;
			return false;
		}

		// A path either returns its single entry directly or queues all of its entries, never both,
		// so appending the direct result keeps every entry in log order.
		if(this.TryParseInternal(line, out var direct)&&direct != null)
		{
			this.bufferedEntries.Enqueue(direct);
		}

		return this.bufferedEntries.TryDequeue(out entry);
	}

	private bool TryParseInternal(string line, out RealmPointEntry? entry)
	{
		entry = null;

		if(string.IsNullOrWhiteSpace(line))
		{
			return false;
		}

		if(line.StartsWith(CHAT_LOG_OPENED_MARKER, StringComparison.Ordinal))
		{
			this.ClearSessionEvidence();
			return false;
		}

		var captureBroadcast = CaptureBroadcastRegex().Match(line);
		if(captureBroadcast.Success
				&&TimeOnly.TryParseExact(captureBroadcast.Groups["timestamp"].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var captureTime))
		{
			this.lastCaptureTimestamp = captureTime;
			this.lastCaptureKeep = captureBroadcast.Groups["keep"].Value;
		}

		var killAdds = KillAddsRegex().Match(line);
		if(killAdds.Success
				&&TimeOnly.TryParseExact(killAdds.Groups["timestamp"].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var killAddsTime))
		{
			this.lastKillAddsTimestamp = killAddsTime;
		}

		if(line.Contains("has stored the")&&this.state != ParserState.AwaitingRelicCapture)
		{
			this.state = ParserState.AwaitingRelicCapture;
			Debug.WriteLine($"[Parser] Relic capture detected");
			return false;
		}

		if(line.Contains("a fair fight"))
		{
			this.state = ParserState.AwaitingFairFight;
			return false;
		}

		var rested = RestedBonusRegex().Match(line);
		if(rested.Success)
		{
			return this.TryParseRestedBonus(line, rested, out entry);
		}

		// Siege installment schedule (Blackthorn): informational line, opens a budget, emits nothing.
		var installment = SiegeInstallmentRegex().Match(line);
		if(installment.Success
				&&int.TryParse(installment.Groups["points"].Value, out var schedulePoints)
				&&int.TryParse(installment.Groups["count"].Value, out var scheduleCount)
				&&scheduleCount > 0
				&&TimeOnly.TryParseExact(installment.Groups["timestamp"].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var announced))
		{
			this.siegeBudgets.Add((scheduleCount, schedulePoints/scheduleCount, installment.Groups["keep"].Value.Trim(), announced, scheduleCount));
			return false;
		}

		if(this.state == ParserState.AwaitingParticipation&&this.pendingEntry != null)
		{
			// XP Guild Bonus line may appear between the RP line and the XP confirmation line
			if(line.Contains("XP Guild Bonus"))
			{
				return false;
			}

			RealmPointSource? pendingSource = null;
			string? claimVictim = null;
			var keepLevel = KeepLevelRegex().Match(line);
			if(line.Contains("have captured"))
			{
				pendingSource = RealmPointSource.Siege;
			}
			else if(line.Contains("for capturing a keep for the realm"))
			{
				pendingSource = RealmPointSource.Siege;
				this.pendingSiegeSubSource = this.CaptureSubSource();
			}
			else if(KeepDefenseRegex().IsMatch(line))
			{
				pendingSource = RealmPointSource.Siege;
				this.pendingSiegeSubSource = KEEP_DEFENSE_SUB_SOURCE;
			}
			else if(keepLevel.Success)
			{
				pendingSource = RealmPointSource.Siege;
				this.pendingSiegeSubSource = $"{KEEP_LEVEL_SUB_SOURCE}: {keepLevel.Groups["keep"].Value}";
			}
			else if(line.Contains("war efforts have been rewarded with experience and realm points"))
			{
				// Blackthorn's periodic RvR reward: bare RP line plus this marker.
				pendingSource = RealmPointSource.Tick;
			}
			else if(BountyClaimRegex().Match(line) is { Success: true } claim)
			{
				// Blackthorn only: reliable kill evidence even when no kill broadcast exists.
				pendingSource = RealmPointSource.PlayerKill;
				claimVictim = claim.Groups["victim"].Value;
			}
			else if((line.Contains("experience points")||line.Contains("Kill participation"))&&!line.Contains("experience points for exploring"))
			{
				pendingSource = RealmPointSource.PlayerKill;
			}

			// The confirmation can be separated from the RP line by unrelated chatter
			// (e.g. a spell-cast notice between the RP gain and the keep-capture
			// broadcast). Skip a bounded number of such lines before giving up — but
			// never skip another RP line, which must be parsed in its own right.
			if(pendingSource == null&&!IsRealmPointLine(line)&&this.participationSkips < MAX_PARTICIPATION_SKIPS)
			{
				this.participationSkips++;
				return false;
			}

			this.participationSkips = 0;

			var resolvedSource = pendingSource ?? this.ClassifyUnconfirmedPending(this.pendingEntry.Points, this.pendingEntry.Timestamp);
			entry = new RealmPointEntry
			        {
				        Timestamp = this.pendingEntry.Timestamp,
				        Points = this.pendingEntry.Points,
				        Source = resolvedSource,
				        RawLine = this.pendingEntry.RawLine
			        };

			// An installment consumed from the siege budget names its keep as the sub-source.
			if(resolvedSource == RealmPointSource.Siege&&this.pendingSiegeSubSource is { } siegeSubSource)
			{
				entry = entry with { SubSource = siegeSubSource };
			}

			this.pendingSiegeSubSource = null;
			this.pendingCaptureAdjacent = false;
			this.pendingCaptureKeep = null;

			// Attribute the kill to the broadcast that preceded THIS RP line, never to whatever
			// kill happened to broadcast last before the flush (zerg fights broadcast ally and
			// enemy deaths every second).
			if(resolvedSource == RealmPointSource.PlayerKill&&claimVictim != null)
			{
				var deathblow = this.pendingKill is { } claimedKill
						&&string.Equals(claimedKill.Victim, claimVictim, StringComparison.OrdinalIgnoreCase)
						&&this.characterName != null
						&&string.Equals(claimedKill.Killer, this.characterName, StringComparison.OrdinalIgnoreCase);
				entry = entry with
				        {
					        Victim = claimVictim,
					        IsDeathblow = deathblow
				        };
			}
			else if(resolvedSource == RealmPointSource.PlayerKill && this.pendingKill is { } adjacencyKill)
			{
				entry = entry with
				        {
						Victim = adjacencyKill.Victim,
					        IsDeathblow = this.characterName != null && string.Equals(adjacencyKill.Killer, this.characterName, StringComparison.OrdinalIgnoreCase)
				        };
			}

			else if(resolvedSource == RealmPointSource.PlayerKill&&this.pendingKillAdjacent)
			{
				// Adjacency came from the kill-adds line alone, so no broadcast belongs to this gain.
				entry = entry with { IsKillAttributionFinal = true };
			}

			this.pendingEntry = null;
			this.state = ParserState.Idle;
			this.lastConfirmedSource = entry.Source;
			this.pendingKillAdjacent = false;
			this.pendingKill = null;

			// The flush queues everything it produces, in log order: the resolved gain, then its
			// deferred rested bonuses (same reward, inherit the resolved source), then the RP line
			// that forced the flush, re-parsed so its RP are not silently consumed.
			this.bufferedEntries.Enqueue(entry);
			foreach(var restedPending in this.pendingRested)
			{
				this.bufferedEntries.Enqueue(new RealmPointEntry
				                     {
							                     Timestamp = restedPending.Timestamp,
							                     Points = restedPending.Points,
							                     Source = entry.Source,
							                     SubSource = RESTED_BONUS_SUB_SOURCE,
							                     Victim = entry.Victim,
							                     IsKillAttributionFinal = entry.IsKillAttributionFinal,
							                     RawLine = restedPending.RawLine
				                     });
			}

			this.pendingRested.Clear();

			if(IsRealmPointLine(line)&&this.TryParseInternal(line, out var additional)&&additional != null)
			{
				this.bufferedEntries.Enqueue(additional);
			}

			entry = null;
			return false;
		}

		var payout = MissionPayoutRegex.Match(line);
		if(payout.Success)
		{
			// Mission rewards arrive as their own system line, with no "You get N realm points" companion.
			if(!TimeOnly.TryParseExact(payout.Groups["timestamp"].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var payoutTime)||!int.TryParse(payout.Groups["points"].Value, out var payoutPoints))
			{
				return false;
			}

			entry = new RealmPointEntry
			        {
					        Timestamp = payoutTime,
					        Points = payoutPoints,
					        Source = RealmPointSource.TimedMission,
					        SubSource = payout.Groups["mode"].Value,
					        RawLine = line
			        };
			this.lastConfirmedSource = entry.Source;
			return true;
		}

		var match = RealmPointRegex.Match(line);
		if(!match.Success)
		{
			return false;
		}

		if(!TimeOnly.TryParseExact(match.Groups["timestamp"].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
		{
			return false;
		}

		if(!int.TryParse(match.Groups["points"].Value, out var points))
		{
			return false;
		}

		var reason = match.Groups["reason"].Value;

		if((reason.Contains("realm rank")||reason.Contains("guild's buff"))&&line.Contains("an additional"))
		{
			return false;
		}

		var source = DetermineSourceFromReason(reason);

		if(this.state == ParserState.AwaitingRelicCapture)
		{
			entry = new RealmPointEntry
			        {
					        Timestamp = timestamp,
					        Points = points,
					        Source = RealmPointSource.RelicCapture,
					        RawLine = line
			        };
			this.state = ParserState.Idle;
			this.lastConfirmedSource = entry.Source;
			Debug.WriteLine($"[Parser] Relic: {points} RP");
			return true;
		}

		if(this.state == ParserState.AwaitingFairFight)
		{
			this.state = ParserState.Idle;
			entry = new RealmPointEntry
			        {
					        Timestamp = timestamp,
					        Points = points,
					        Source = RealmPointSource.CampaignQuest,
					        SubSource = "Fair Fight",
					        RawLine = line
			        };
			this.lastConfirmedSource = entry.Source;
			return true;
		}

		if(source == RealmPointSource.Misc)
		{
			var subSource = DetermineSubSource(reason);
			if(subSource != null)
			{
				entry = new RealmPointEntry
				        {
						        Timestamp = timestamp,
						        Points = points,
						        Source = RealmPointSource.Misc,
						        SubSource = subSource,
						        RawLine = line
				        };
				this.lastConfirmedSource = entry.Source;
				return true;
			}

			this.pendingEntry = new RealmPointEntry
			                    {
					                    Timestamp = timestamp,
					                    Points = points,
					                    Source = RealmPointSource.Misc,
					                    RawLine = line
			                    };
			this.state = ParserState.AwaitingParticipation;

			// Kill adjacency must be judged HERE, while the RP line is current: Blackthorn
			// broadcasts the kill seconds BEFORE the bare RP line. A kill broadcast that only
			// appears after the RP line belongs to the next cluster.
			var broadcastAdjacent = IsAdjacentKill(timestamp);
			this.pendingKillAdjacent = broadcastAdjacent||(this.lastKillAddsTimestamp is { } killAddsStamp&&TimeHelper.ShortestArcSeconds(timestamp, killAddsStamp) <= RECENT_KILL_ADDS_SECONDS);
			this.pendingKill = broadcastAdjacent ? this.recentKill : null;
			this.lastKillAddsTimestamp = null;
			this.pendingCaptureAdjacent = this.lastCaptureTimestamp is { } captureStamp&&TimeHelper.ShortestArcSeconds(timestamp, captureStamp) <= RECENT_CAPTURE_CLASSIFICATION_SECONDS;
			this.pendingCaptureKeep = this.pendingCaptureAdjacent ? this.lastCaptureKeep : null;
			return false;
		}

		entry = new RealmPointEntry
		        {
				        Timestamp = timestamp,
				        Points = points,
				        Source = source,
				        SubSource = DetermineSubSource(reason),
				        RawLine = line
		        };

		this.lastConfirmedSource = entry.Source;
		return true;
	}

	/// <summary>
	/// Blackthorn only: "[ts] You receive an additional N realm points from your rested bonus!".
	/// While a bare RP gain is awaiting its confirmation the bonus belongs to the same reward
	/// cluster and is deferred, to be emitted with the confirmed source. Otherwise it is emitted
	/// immediately with the source of the last confirmed gain.
	/// </summary>
	private bool TryParseRestedBonus(string line, Match match, out RealmPointEntry? entry)
	{
		entry = null;

		if(!TimeOnly.TryParseExact(match.Groups["timestamp"].Value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)||!int.TryParse(match.Groups["points"].Value, out var points))
		{
			return false;
		}

		if(this.state == ParserState.AwaitingParticipation&&this.pendingEntry != null)
		{
			this.pendingRested.Add((timestamp, points, line));
			return false;
		}

		var source = this.lastConfirmedSource ?? RealmPointSource.Misc;
		entry = new RealmPointEntry
		        {
				        Timestamp = timestamp,
				        Points = points,
				        Source = source,
				        SubSource = RESTED_BONUS_SUB_SOURCE,
				        RawLine = line
		        };
		this.lastConfirmedSource = source;
		return true;
	}

	/// <summary>True when the current call's qualifying player-kill broadcast is within the classification window of the given RP timestamp.</summary>
	private bool IsAdjacentKill(TimeOnly rpTimestamp)
	{
		return this.recentKill != null&&TimeHelper.ShortestArcSeconds(rpTimestamp, this.recentKill.Timestamp) <= RECENT_KILL_CLASSIFICATION_SECONDS;
	}

	/// <summary>
	/// Classification for a bare RP gain whose confirmation never arrived within the skip budget:
	/// Blackthorn kill RP is identified by the kill broadcast preceding the RP line (captured when
	/// the pending entry was created), anything else stays Misc.
	/// </summary>
	private RealmPointSource ClassifyUnconfirmedPending(int points, TimeOnly timestamp)
	{
		// Keep falls broadcast many kills, so an adjacent capture must be judged first.
		if(this.pendingCaptureAdjacent)
		{
			this.pendingSiegeSubSource = this.CaptureSubSource();
			return RealmPointSource.Siege;
		}

		if(this.pendingKillAdjacent)
		{
			return RealmPointSource.PlayerKill;
		}

		if(this.ConsumeSiegeInstallment(points, timestamp))
		{
			return RealmPointSource.Siege;
		}

		return RealmPointSource.Misc;
	}

	/// <summary>True when <paramref name="points"/> matches an open siege installment (within one RP,
	/// because the hourly payout is the announced total divided, e.g. 144/10 paying 14 or 15); consumes
	/// it and records the keep for the emitted entry's SubSource. Only ever called for an unconfirmed
	/// bare gain (no kill adjacency, no tick/capture marker), so it cannot steal a confirmed source.
	/// Budgets older than their schedule plus <see cref="SIEGE_BUDGET_SLACK_HOURS"/> are dropped first.</summary>
	private bool ConsumeSiegeInstallment(int points, TimeOnly timestamp)
	{
		// TimeOnly subtraction wraps past midnight and is always forward, so a budget announced at
		// 22:32 is 2 h old at 00:32. Ages beyond 24 h are not representable; sessions reset budgets.
		this.siegeBudgets.RemoveAll(b => (timestamp - b.Announced).TotalHours > b.Count + SIEGE_BUDGET_SLACK_HOURS);

		for(var i = 0; i < this.siegeBudgets.Count; i++)
		{
			var (remaining, value, keep, announced, count) = this.siegeBudgets[i];
			if(Math.Abs(points - value) > 1)
			{
				continue;
			}

			remaining--;
			if(remaining <= 0)
			{
				this.siegeBudgets.RemoveAt(i);
			}
			else
			{
				this.siegeBudgets[i] = (remaining, value, keep, announced, count);
			}

			this.pendingSiegeSubSource = keep;
			return true;
		}

		return false;
	}

	private string CaptureSubSource()
	{
		if(this.pendingCaptureKeep is { } keep)
		{
			return $"{KEEP_CAPTURE_SUB_SOURCE}: {keep}";
		}

		return KEEP_CAPTURE_SUB_SOURCE;
	}

	private static bool IsRealmPointLine(string line)
	{
		return RealmPointRegex.IsMatch(line)||MissionPayoutRegex.IsMatch(line);
	}

	private static RealmPointSource DetermineSourceFromReason(string reason)
	{
		if(string.IsNullOrWhiteSpace(reason))
		{
			return RealmPointSource.Misc;
		}

		if(reason.Contains("Campaign Quest"))
		{
			return RealmPointSource.CampaignQuest;
		}

		if(reason.Contains("completing your mission")||reason.Contains("reaching Tier")||reason.Contains("Win Streak")||reason.Contains("War Supplies")||reason.Contains("Arena Match"))
		{
			return RealmPointSource.TimedMission;
		}

		if(reason.Contains("Tower Capture")||reason.Contains("Keep Capture"))
		{
			return RealmPointSource.Siege;
		}

		if(reason.Contains("Battle Tick"))
		{
			return RealmPointSource.Tick;
		}

		if(reason.Contains("Assault Order"))
		{
			return RealmPointSource.AssaultOrder;
		}

		if(reason.Contains("support activity in battle"))
		{
			return RealmPointSource.SupportActivity;
		}

		Debug.WriteLine($"[RealmPointParser] Unknown RP reason, classified as Misc: '{reason}'");
		return RealmPointSource.Misc;
	}

	private static string? DetermineSubSource(string reason)
	{
		if(reason.Contains("completing your mission"))
		{
			return "Mission Complete";
		}

		var tierMatch = TierParticipationRegex().Match(reason);
		if(tierMatch.Success)
		{
			return $"Tier {tierMatch.Groups["tier"].Value} Participation";
		}

		if(reason.Contains("Win Streak"))
		{
			return "Win Streak";
		}

		if(reason.Contains("Arena Match"))
		{
			return "Arena Match";
		}

		if(reason.Contains("War Supplies"))
		{
			return "War Supplies";
		}

		if(reason.Contains("Tower Capture"))
		{
			return "Tower Capture";
		}

		if(reason.Contains("Keep Capture"))
		{
			return "Keep Capture";
		}

		if(reason.Contains("Battle Tick"))
		{
			return "Battle Tick";
		}

		if(reason.Contains("Assault Order"))
		{
			return "Assault Order";
		}

		if(reason.Contains("support activity in battle"))
		{
			return "Support Activity";
		}

		// Lowercase "winning streak" is the kill bonus; the capitalised "Win Streak" above is the Arena mission bonus.
		if(reason.Contains("winning streak"))
		{
			return "Winning Streak";
		}

		if(reason.Contains("GroupFinder bonus"))
		{
			return "GroupFinder Bonus";
		}

		if(reason.Contains("repair"))
		{
			return "Repair";
		}

		return null;
	}

	[GeneratedRegex(@"Tier (?<tier>\d+) Participation", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex TierParticipationRegex();

	[GeneratedRegex(@"^\[(?<timestamp>\d{2}:\d{2}:\d{2})\] You get (?:an additional )?(?<points>\d+) realm points?(?<reason>.*)!$", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex GenerateRealmPointRegex();

	[GeneratedRegex(@"^\[(?<timestamp>\d{2}:\d{2}:\d{2})\] (?<mode>[A-Za-z][A-Za-z' ]*?) (?:(?:completed|won)\. Earned|lost\. Participation reward:) (?<points>\d+) RP(?:, \d+ BP)? and \d+ Buff XP\.$", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex GenerateMissionPayoutRegex();

	// Blackthorn only: the rested bonus ride-along reward after a kill or war-effort gain.
	[GeneratedRegex(@"^\[(?<timestamp>\d{2}:\d{2}:\d{2})\] You receive an additional (?<points>\d+) realm points from your rested bonus!$", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex RestedBonusRegex();

	// Blackthorn only: siege reward schedule announcement. Two verified variants:
	//   "Siege of Caer Sursbrooke: you earned 600 realm points (base 600), paid in 10 hourly installments."
	//   "Siege of Nottmoor Faste: you earned 144 realm points (base 96, +50% holding realm), paid in 10 hourly installments."
	// Opens the installment budget; the payouts themselves are bare "You get N realm points!" lines
	// classified via ClassifyUnconfirmedPending.
	[GeneratedRegex(@"^\[(?<timestamp>\d{2}:\d{2}:\d{2})\] Siege of (?<keep>.+?): you earned (?<points>\d+) realm points \(base \d+(?:, \+\d+% holding realm)?\), paid in (?<count>\d+) hourly installments\.$", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex SiegeInstallmentRegex();

	// "[ts] The forces of Midgard have captured Caer Benowyc!" or "... of Midgard led by Giosakis have captured ...".
	[GeneratedRegex(@"^\[(?<timestamp>\d{2}:\d{2}:\d{2})\] The forces of (?<realm>\w+)(?: led by \S+)? have captured (?<keep>.+)!$",RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex CaptureBroadcastRegex();

	// Blackthorn only: "[ts] Your kill adds 57 RP to the siege of Caer Benowyc! (Pool: 1485 RP)".
	[GeneratedRegex(@"^\[(?<timestamp>\d{2}:\d{2}:\d{2})\] Your kill adds \d+ RP to the siege of .+!", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex KillAddsRegex();

	// Blackthorn only: "[ts] You claim 9 additional bounty points from Karmaj!", after the kill RP line.
	[GeneratedRegex(@"^\[\d{2}:\d{2}:\d{2}\] You claim \d+ additional bounty points from (?<victim>.+)!$", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex BountyClaimRegex();

	[GeneratedRegex(@"^\[\d{2}:\d{2}:\d{2}\] Keep defense:", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex KeepDefenseRegex();

	[GeneratedRegex(@"^\[\d{2}:\d{2}:\d{2}\] Siege reward: (?<points>\d+) realm points \((?<keep>.+) reached level \d+\)\.$", RegexOptions.Compiled|RegexOptions.CultureInvariant)]
	private static partial Regex KeepLevelRegex();
}
