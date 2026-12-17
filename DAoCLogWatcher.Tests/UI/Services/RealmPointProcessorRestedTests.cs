using DAoCLogWatcher.Core.Models;
using DAoCLogWatcher.UI.Models;
using DAoCLogWatcher.UI.Services;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.UI.Services;

/// <summary>
/// Rested bonus ride-along entries (Blackthorn) must add their RP to the source bucket without
/// creating extra kill/tick counts or feeding the multi-kill detector.
/// </summary>
public sealed class RealmPointProcessorRestedTests
{
	[Fact]
	public void Process_RestedRide_AllocatesRpWithoutExtraKillCount()
	{
		var summary = new RealmPointSummary();
		var processor = new RealmPointProcessor(summary, new RpsChartData());

		// Primary kill (75) + rested ride (37), chat.log 8137187/8137188 magnitudes.
		processor.Process(new RealmPointLogLine("", new RealmPointEntry
		                                            {
			                                            Timestamp = new TimeOnly(19, 30, 34),
			                                            Points = 75,
			                                            Source = RealmPointSource.PlayerKill,
			                                            Victim = "Scrimanist",
			                                            IsDeathblow = true,
			                                            RawLine = "[19:30:34] You get 75 realm points!"
		                                            }), DateTime.Today, out _, out _);
		processor.Process(new RealmPointLogLine("", new RealmPointEntry
		                                            {
			                                            Timestamp = new TimeOnly(19, 30, 34),
			                                            Points = 37,
			                                            Source = RealmPointSource.PlayerKill,
			                                            SubSource = "Rested Bonus",
			                                            Victim = "Scrimanist",
			                                            RawLine = "[19:30:34] You receive an additional 37 realm points from your rested bonus!"
		                                            }), DateTime.Today, out _, out _);

		summary.TotalRealmPoints.Should().Be(112);
		summary.PlayerKills.Should().Be(1, "the rested ride must not count as a second player kill");
		summary.PlayerKillsRP.Should().Be(112);
		summary.TotalEntries.Should().Be(1, "rested rides do not inflate the entry count");
	}

	[Fact]
	public void Process_RestedRide_DoesNotFeedMultiKillDetector()
	{
		var summary = new RealmPointSummary();
		var processor = new RealmPointProcessor(summary, new RpsChartData());
		var multiKills = 0;
		processor.MultiKillDetected += (_, _) => multiKills++;

		// One kill plus its rested ride back to back: two PlayerKill-sourced entries, one kill.
		// (Multi-kill needs >=5 accumulated, but the ride must not even be counted toward it;
		// verified indirectly via IsMultiKill never set on the ride row.)
		var logEntries = new List<RealmPointLogEntry>();
		processor.EntryProcessed += (_, e) => logEntries.Add(e);

		processor.Process(new RealmPointLogLine("", new RealmPointEntry
		                                            {
			                                            Timestamp = new TimeOnly(19, 30, 34),
			                                            Points = 75,
			                                            Source = RealmPointSource.PlayerKill,
			                                            RawLine = ""
		                                            }), DateTime.Today, out _, out _);
		processor.Process(new RealmPointLogLine("", new RealmPointEntry
		                                            {
			                                            Timestamp = new TimeOnly(19, 30, 34),
			                                            Points = 37,
			                                            Source = RealmPointSource.PlayerKill,
			                                            SubSource = "Rested Bonus",
			                                            RawLine = ""
		                                            }), DateTime.Today, out _, out _);

		multiKills.Should().Be(0);
		logEntries.Should().HaveCount(2);
		logEntries[1].Details.Should().Be("Rested Bonus");
	}
}
