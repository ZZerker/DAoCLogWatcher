using System.Collections.Generic;
using Avalonia;

namespace DAoCLogWatcher.UI.Services;

internal static class OverlayPlacement
{
	// True when the whole window rectangle (point + size) lies inside one screen's working area.
	// A window spanning two monitors is deliberately rejected: a saved spot like that is not trustworthy.
	public static bool IsFullyInsideAnyArea(IEnumerable<PixelRect> workingAreas, PixelPoint point, PixelSize size)
	{
		foreach(var area in workingAreas)
		{
			if(point.X >= area.X
			   &&point.Y >= area.Y
			   &&(long)point.X + size.Width <= (long)area.X + area.Width
			   &&(long)point.Y + size.Height <= (long)area.Y + area.Height)
			{
				return true;
			}
		}

		return false;
	}
}
