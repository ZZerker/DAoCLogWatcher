namespace DAoCLogWatcher.Core.Models;

/// <summary>
/// IsZone is true for the plain "You have entered {Zone}." zone-crossing line, false for the
/// "(Region) You have entered X." keep or sub-area line.
/// </summary>
public sealed record RegionEvent(TimeOnly Timestamp, string Location, bool IsZone);
