using System.Collections.Generic;

namespace DAoCLogWatcher.UI.Models;

public class AppSettings
{
	/// <summary>SelectedServer value that pins Blackthorn parsing and keeps Eden integrations off.</summary>
	public const string BlackthornServerSetting = "Blackthorn";

	public bool HighlightMultiKills { get; set; } = true;

	public bool HighlightMultiHits { get; set; } = true;

	public string? CustomChatLogPath { get; set; }

	// Which DAoC server's line formats to assume: "Auto" (detect from log evidence, Eden until
	// proven otherwise), "Eden", or "Blackthorn". New field with a default keeps old settings.json loadable.
	public string SelectedServer { get; set; } = "Auto";

	// Master switch for the Blackthorn herald live feed (one HTML seed request + one WebSocket to
	// herald.blackthorn-daoc.com). Default OFF: no background network traffic unless the user enables it.
	public bool BlackthornLiveData { get; set; }

	public bool ShowSendNotifications { get; set; } = true;

	public int SendNotificationSeconds { get; set; } = 60;

	public bool ShowDashboardTab { get; set; } = true;

	public bool ShowRealmPointsTab { get; set; } = true;

	public bool ShowCombatTab { get; set; } = true;

	public int ZoneKillWindowMinutes { get; set; } = 10;

	public bool ShowHealLogTab { get; set; } = true;

	public List<DashboardWidgetConfig> DashboardWidgets { get; set; } = [];

	public Dictionary<string, List<DashboardWidgetConfig>> DashboardProfiles { get; set; } = new();

	public string? ActiveDashboardProfile { get; set; }

	public bool OverlayEnabled { get; set; }

	public double? OverlayX { get; set; }

	public double? OverlayY { get; set; }

	public bool OverlayShowRp { get; set; } = true;

	public bool OverlayShowKd { get; set; } = true;

	public bool OverlayShowKillFeed { get; set; } = true;

	public double OverlayOpacity { get; set; } = 0.6;

	public KWinRuleConsent KWinRuleConsent { get; set; } = KWinRuleConsent.NotAsked;

	// When true, the in-app updater also offers pre-release (beta/rc) builds; otherwise only stable releases.
	public bool UsePrereleases { get; set; }

	// How often (in minutes) the running app re-checks GitHub for a newer release. A floor is enforced in code.
	public int UpdateCheckIntervalMinutes { get; set; } = 120;

	public bool WarmapShowHeatmap { get; set; } = true;

	public bool WarmapShowFights { get; set; } = true;

	public bool WarmapShowGroups { get; set; } = true;

	public bool WarmapShowEvents { get; set; } = true;

	public bool WarmapShowRelics { get; set; } = true;

	public double? WindowX { get; set; }

	public double? WindowY { get; set; }

	public double? WindowWidth { get; set; }

	public double? WindowHeight { get; set; }

	public bool WindowMaximized { get; set; }
}
