internal static partial class NativeArena
{
    // An Arena match owns the match while its pending record says Arena. After settlement the record is in history and the
    // client is still in GAMEPLAY (results, then the post-game route): the last settled match decides until the scene changes.
    private static bool OwnsArenaMatch()
    {
        var profile = LocalLadder.Profile;
        if (profile == null) return false;
        if (profile.HasPendingMatch) return ArenaRules.IsArena(profile.PendingMode);
        return SceneMgr.IsInitialized() && SceneMgr.Get().GetMode() == SceneMgr.Mode.GAMEPLAY && ArenaRules.IsArena(profile.LastSettledMode);
    }

    // Presentation only: show the player's favorite hero skin on the Arena draft screen when the client defines it
    // (and its hero power), while ArenaRun / ArenaService keep the base HERO_01..HERO_11 class id.
    private static string DisplayHero(string baseHero)
    {
        if (string.IsNullOrEmpty(baseHero)) return string.Empty;
        string skin = LocalLadder.Profile?.DeckHero(null, baseHero) ?? baseHero;
        if (skin == baseHero) return baseHero;
        return DefLoader.Get()?.GetEntityDef(skin) != null
            && !string.IsNullOrEmpty(GameUtils.GetHeroPowerCardIdFromHero(skin)) ? skin : baseHero;
    }
}
