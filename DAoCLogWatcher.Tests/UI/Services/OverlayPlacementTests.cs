using Avalonia;
using DAoCLogWatcher.UI.Services;
using FluentAssertions;

namespace DAoCLogWatcher.Tests.UI.Services;

public sealed class OverlayPlacementTests
{
	private static readonly PixelRect Main = new(0, 0, 2560, 1440);
	private static readonly PixelRect Second = new(2560, 0, 1920, 1080);
	private static readonly PixelSize Size = new(300, 200);

	[Fact]
	public void FullyInside_ReturnsTrue()
	{
		OverlayPlacement.IsFullyInsideAnyArea([Main], new PixelPoint(100, 100), Size).Should().BeTrue();
	}

	[Fact]
	public void OriginOfScreen_ReturnsTrue()
	{
		OverlayPlacement.IsFullyInsideAnyArea([Main], new PixelPoint(0, 0), Size).Should().BeTrue();
	}

	[Fact]
	public void XBeyondRightEdge_ReturnsFalse()
	{
		OverlayPlacement.IsFullyInsideAnyArea([Main], new PixelPoint(2584, 100), Size).Should().BeFalse();
	}

	[Fact]
	public void PartlyBelowBottom_ReturnsFalse()
	{
		OverlayPlacement.IsFullyInsideAnyArea([Main], new PixelPoint(100, 1300), Size).Should().BeFalse();
	}

	[Fact]
	public void InsideSecondMonitorWithOffset_ReturnsTrue()
	{
		OverlayPlacement.IsFullyInsideAnyArea([Main, Second], new PixelPoint(2600, 50), Size).Should().BeTrue();
	}

	[Fact]
	public void SpanningTwoMonitors_ReturnsFalse()
	{
		OverlayPlacement.IsFullyInsideAnyArea([Main, Second], new PixelPoint(2500, 50), Size).Should().BeFalse();
	}

	[Fact]
	public void NoScreens_ReturnsFalse()
	{
		OverlayPlacement.IsFullyInsideAnyArea([], new PixelPoint(0, 0), Size).Should().BeFalse();
	}
}
