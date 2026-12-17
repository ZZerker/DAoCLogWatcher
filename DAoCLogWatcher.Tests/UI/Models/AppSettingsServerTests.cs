using DAoCLogWatcher.UI.Models;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.UI.Models;

public sealed class AppSettingsServerTests
{
	[Fact]
	public void SelectedServer_DefaultsToAuto()
	{
		new AppSettings().SelectedServer.Should().Be("Auto");
	}
}
