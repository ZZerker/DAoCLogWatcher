using System;
using ScottPlot;

namespace DAoCLogWatcher.UI.Services;

/// <summary>Turbo ramp with an alpha ramp, so the map art stays visible below the kill heat.</summary>
internal sealed class AlphaScaledTurbo: IColormap
{
	private static readonly ScottPlot.Colormaps.Turbo Inner = new();

	public string Name => "TurboAlpha";

	public Color GetColor(double position)
	{
		position = Math.Clamp(position, 0, 1);
		return Inner.GetColor(position).WithAlpha(Math.Pow(position, 0.4)*0.85);
	}
}
