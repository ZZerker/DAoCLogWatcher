namespace DAoCLogWatcher.UI.Services;

/// <summary>
/// Realm ids as both the Eden warmap and the Blackthorn herald number them:
/// 1 = Albion, 2 = Midgard, 3 = Hibernia, anything else = no realm.
/// </summary>
internal static class Realms
{
	public static int IdOf(string? name)
	{
		return name switch
		       {
				       "Albion" => 1,
				       "Midgard" => 2,
				       "Hibernia" => 3,
				       _ => 0
		       };
	}

	public static string? NameOf(int id)
	{
		return id switch
		       {
				       1 => "Albion",
				       2 => "Midgard",
				       3 => "Hibernia",
				       _ => null
		       };
	}
}
