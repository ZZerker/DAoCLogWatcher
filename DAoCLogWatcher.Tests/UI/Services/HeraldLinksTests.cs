using DAoCLogWatcher.Core.Models;
using DAoCLogWatcher.UI.Services;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.UI.Services;

public sealed class HeraldLinksTests
{
	[Fact]
	public void PlayerProfileUrl_Eden_UsesEdenHeraldQuery()
	{
		HeraldLinks.PlayerProfileUrl(GameServer.Eden, "Andwyn").Should().Be("https://eden-daoc.net/herald?n=player&k=Andwyn");
	}

	[Fact]
	public void PlayerProfileUrl_Blackthorn_UsesHeraldStatsPath()
	{
		// Site shape given by the user: https://herald.blackthorn-daoc.com/stats/player/Ewemek
		HeraldLinks.PlayerProfileUrl(GameServer.Blackthorn, "Ewemek").Should().Be("https://herald.blackthorn-daoc.com/stats/player/Ewemek");
	}

	[Fact]
	public void PlayerProfileUrl_Blackthorn_EscapesName()
	{
		HeraldLinks.PlayerProfileUrl(GameServer.Blackthorn, "A B/C").Should().Be("https://herald.blackthorn-daoc.com/stats/player/A%20B%2FC");
	}

	[Fact]
	public void PlayerProfileUrl_ActiveServer_ReflectsCurrentSetting()
	{
		var previous = HeraldLinks.ActiveServer;
		try
		{
			HeraldLinks.ActiveServer = GameServer.Blackthorn;
			HeraldLinks.PlayerProfileUrl("Ewemek").Should().StartWith("https://herald.blackthorn-daoc.com/");

			HeraldLinks.ActiveServer = GameServer.Eden;
			HeraldLinks.PlayerProfileUrl("Ewemek").Should().StartWith("https://eden-daoc.net/");
		}
		finally
		{
			HeraldLinks.ActiveServer = previous;
		}
	}
}
