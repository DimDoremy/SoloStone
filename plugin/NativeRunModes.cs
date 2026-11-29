using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using MiniJSON;

// Run modes in the client's own adventure screen (Dungeon Run first: adventure 414, mode DUNGEON_CRAWL; plugin/Runs holds the
// rules, RunCatalog the shipped definitions). It is an entry of the Modes screen (NativeModesMenu) while run modes are
// enabled. The client's Dungeon Crawl display reads the run from the save data served here.
internal static class NativeRunModes
{
    private static ManualLogSource log;

    // The public build shows run modes once the shipped one is complete against this engine and this client (a boss for
    // every round, loot for every class, both treasure pools); developer and test-hook builds always show them (an
    // incomplete run plays there). Decided once the client's cards have loaded.
    internal static bool Enabled
    {
        get
        {
#if !ENGINE_SOURCE
            return false;
#else
            if (RunCatalog.All.Count == 0) return false;
#if SOLOSTONE_RELEASE
            if (ready == null)
            {
                if (!(DefLoader.Get()?.GetAllEntityDefs()?.Count > 0)) return false;
                RunAdmission admission = EngineFor(Current).Admission;
                ready = admission.IsReady;
                if (!admission.IsReady) log?.LogWarning("RUNMODE " + Current.Id + " hidden, not complete: " + string.Join("; ", admission.Problems()));
            }
            return ready.Value;
#else
            return true;
#endif
#endif
        }
    }
#if ENGINE_SOURCE && SOLOSTONE_RELEASE
    private static bool? ready;
#endif

    // The run mode the Modes screen's entry opens (the first shipped one until there is a chooser).
    internal static RunDefinition Current => RunCatalog.All.FirstOrDefault();

    internal static void Install(Harmony harmony, ManualLogSource logger)
    {
        log = logger;
        // The entry borrows the retail Solo Adventures row's look: Dungeon Run was a solo adventure.
        NativeModesMenu.Add(new NativeModesMenu.Entry("ADVENTURE", "Dungeon Run",
            "Pick a class and defeat eight bosses in a row. Grow your deck with loot and treasures after every win.", () => Enabled, Open));
        harmony.Patch(AccessTools.Method(typeof(GameMgr), "FindGameWithHero"), prefix: new HarmonyMethod(typeof(NativeRunModes), nameof(FindGameWithHero)));
        harmony.Patch(AccessTools.Method(typeof(AbsDeckPickerTrayDisplay), "OnPlayGameButtonReleased"),
            prefix: new HarmonyMethod(typeof(NativeRunModes), nameof(PickerPlayReleased)));
        foreach (string handler in new[] { "ContinueButtonPress_PrevMode", "ContinueButtonPress_Common" })
            harmony.Patch(AccessTools.Method(typeof(EndGameScreen), handler), prefix: new HarmonyMethod(typeof(NativeRunModes), nameof(EndScreenContinue)));
        harmony.Patch(AccessTools.Method(typeof(EndGameScreen), "Show"), postfix: new HarmonyMethod(typeof(NativeRunModes), nameof(EndScreenShown)));
        harmony.Patch(AccessTools.Method(typeof(AdventureConfig), "OnAdventureSceneAwake"), postfix: new HarmonyMethod(typeof(NativeRunModes), nameof(AdventureSceneAwake)));
        harmony.Patch(AccessTools.Method(typeof(AdventureDungeonCrawlDisplay), "OnBackButtonPress"), prefix: new HarmonyMethod(typeof(NativeRunModes), nameof(DisplayBack)));
        harmony.Patch(AccessTools.Method(typeof(RewardPopups), "ShowRewardsForAdventureUnlocks"), prefix: new HarmonyMethod(typeof(NativeRunModes), nameof(AdventureUnlocks)));
        harmony.Patch(AccessTools.Method(typeof(AdventureDungeonCrawlDisplay), "OnRewardOptionSelected"), postfix: new HarmonyMethod(typeof(NativeRunModes), nameof(RewardChosen)));
    }

    // The display's Back goes to the client's adventure chooser, which offers only Practice (not playable offline). Back
    // returns to the Modes screen the run mode was opened from.
    private static bool DisplayBack()
    {
        if (!InRunMode) return true;
        Trace("display back: modes");
        NativeModesMenu.Open();
        return false;
    }

    // A won run's end sequence hands its last step (the run marked seen, Back enabled) to the client's reward popups for the
    // adventure's unlocks, whose "all shown" never fires offline. A run mode has no such unlocks: with none to show, that
    // step runs at once.
    private static bool AdventureUnlocks(List<AdventureHeroPowerDbfRecord> unlockedHeroPowers, List<AdventureDeckDbfRecord> unlockedDecks,
        List<AdventureLoadoutTreasuresDbfRecord> unlockedLoadoutTreasures, List<AdventureLoadoutTreasuresDbfRecord> upgradedLoadoutTreasures, Action callback)
    {
        if (!InRunMode || unlockedHeroPowers?.Count > 0 || unlockedDecks?.Count > 0 || unlockedLoadoutTreasures?.Count > 0 || upgradedLoadoutTreasures?.Count > 0)
            return true;
        Trace("run end: no adventure unlocks to show");
        callback?.Invoke();
        return false;
    }

    // A chosen bundle or treasure goes into the deck tray card by card (BasePhoneDeckTray.AddCard), which leaves the tray's
    // card count as it was; the client sets the count only when it loads a whole deck. The choice is already saved by now
    // (the client's save request is answered in place), so the count is set from the run: its cards and passive treasures.
    private static readonly System.Reflection.FieldInfo TrayDeck = AccessTools.Field(typeof(AdventureDungeonCrawlDeckTray), "m_deck");
    private static readonly System.Reflection.MethodInfo TrayCountUpdated = AccessTools.Method(typeof(BasePhoneDeckTray), "OnCardCountUpdated");

    private static void RewardChosen(AdventureDungeonCrawlDisplay __instance)
    {
        if (!InRunMode) return;
        try
        {
            RunState run = LocalLadder.Profile?.RunOf(Current);
            var tray = __instance.m_dungeonCrawlDeckTray;
            if (run == null || run.Status != RunStatus.Active || tray == null) return;
            int count = run.Deck.Count + run.Passives.Count;
            var deck = (CollectionDeck)TrayDeck.GetValue(tray);
            TrayCountUpdated.Invoke(tray, new object[] { count, deck?.GetMaxCardCount() ?? count });
            Trace("deck tray count " + count);
        }
        catch (Exception error) { log?.LogWarning("RUNMODE deck tray count not updated: " + error.Message); }
    }

    // After a run fight the client's victory or defeat screen waits on services that do not exist offline (achievements,
    // rewards) and never registers its own continue or leaves the game scene. A click on it goes back to the run mode's
    // adventure screen, which shows the run as it now stands.
    private static void EndScreenShown(EndGameScreen __instance)
    {
        if (!OwnsMatch || __instance?.m_hitbox == null) return;
        string shownFight = fightId;
        __instance.m_hitbox.AddEventListener(UIEventType.RELEASE, _ => {
            if (fightId == shownFight) EndScreenContinue();
        });
        Trace("fight " + fightId + " end screen shown");
    }

    private static bool EndScreenContinue()
    {
        if (!OwnsMatch) return true;
        if (phase == FightPhase.Settling && !TrySettleFight())
        {
            Notice("The fight result could not be saved. Select Continue again to retry.");
            return false;
        }
        if (phase == FightPhase.Ended && !leaving)
        {
            leaving = true;
            Trace("fight " + fightId + " end screen continued: back to the adventure screen");
            Open();
        }
        return false;
    }
    private static bool leaving;

    // In a run mode's hero picker, Play skips the client's Battle.net login check (offline it opens a reconnect dialog and
    // stops) and does the rest of its own handler: lock the buttons and play.
    private static bool PickerPlayReleased(AbsDeckPickerTrayDisplay __instance)
    {
        if (!InRunMode) return true;
        SetPickerEnabled(__instance, false);
        pickerStarting = __instance;
        try { AccessTools.Method(typeof(AbsDeckPickerTrayDisplay), "PlayGame").Invoke(__instance, null); }
        catch (Exception error) { ReportStartFailure(error); }
        finally { pickerStarting = null; }
        return false;
    }

    private static AbsDeckPickerTrayDisplay pickerStarting;

    private static void SetPickerEnabled(AbsDeckPickerTrayDisplay picker, bool enabled)
    {
        AccessTools.Method(typeof(AbsDeckPickerTrayDisplay), "SetPlayButtonEnabled").Invoke(picker, new object[] { enabled });
        AccessTools.Method(typeof(AbsDeckPickerTrayDisplay), "SetHeroButtonsEnabled").Invoke(picker, new object[] { enabled });
    }

    private static void ReportStartFailure(Exception error)
    {
        log?.LogError("RUNMODE fight not started: " + error);
        if (pickerStarting != null) SetPickerEnabled(pickerStarting, true);
        Notice("The fight could not start. Select Play to try again.");
    }

    private static void Notice(string text, Action dismissed = null)
    {
        var info = new AlertPopup.PopupInfo {
            m_id = "solostone.run.notice", m_headerText = "Dungeon Run", m_text = text, m_responseDisplay = AlertPopup.ResponseDisplay.OK };
        if (dismissed != null) info.m_responseCallback = (response, data) => dismissed();
        DialogManager.Get()?.ShowPopup(info);
    }

    // The adventure screen is showing a shipped run mode.
    private static bool InRunMode => Enabled && SceneMgr.IsInitialized() && SceneMgr.Get().GetMode() == SceneMgr.Mode.ADVENTURE
        && AdventureConfig.Get() != null && RunCatalog.All.Any(d => (int)AdventureConfig.Get().GetSelectedAdventure() == d.Client.Adventure);

    // ---- Boss fights ----
    private enum FightPhase { None, Staged, Settling, Ended }
    private static FightPhase phase;
    private static string fightId;
    private static RunEngine fightEngine;
    private static NativeMatch fightMatch;
    private static (RunDefinition Definition, string Id)? failedStart;

    // A run fight owns the current match from staging until the player has left its game scene.
    internal static bool OwnsMatch => phase != FightPhase.None;

    // Every collectible card of a class, one id per name (a reprint shares its original's name), for class-pool buckets.
    private static IEnumerable<string> ClassCards(string cardClass) =>
        SabberStoneCore.Model.Cards.All.Where(c => c.Collectible && c.Class.ToString() == cardClass)
            .GroupBy(c => c.Name).Select(g => g.Select(c => c.Id).OrderBy(id => id, StringComparer.Ordinal).First())
            .OrderBy(id => id, StringComparer.Ordinal).ToList();

    // Content is admitted against the engine and the client together: a card plays only if both know it.
    private static RunEngine EngineFor(RunDefinition definition)
    {
        bool Labelled(string id) => ClientBridge.ClientKnowsCard(id);
        bool Playable(string id)
        {
            try { return SabberStoneCore.Model.Cards.FromId(id).Implemented && Labelled(id); }
            catch (KeyNotFoundException) { return false; }
        }
#if SOLOSTONE_RELEASE
        const bool developer = false;
#else
        const bool developer = true;
#endif
        return new RunEngine(RunAdmission.Evaluate(definition, Playable, Labelled, ClassCards), allowIncomplete: developer, report: message => log?.LogWarning(message));
    }

    // The client's Dungeon Run play button (and every later adventure's) asks the server for a game with the chosen hero on
    // the adventure's mission. A run mode's mission is played here: the run starts (or continues), its fight is marked
    // under way and staged as an encounter. Any other game goes on to the client's own code.
    private static bool FindGameWithHero(int missionId, int heroCardDbId)
    {
        RunDefinition definition = Enabled ? RunCatalog.ForScenario(missionId) : null;
        if (definition == null) return true;
        try { StartFight(definition, heroCardDbId); }
        catch (Exception error) { ReportStartFailure(error); }
        return false;
    }

    private static void StartFight(RunDefinition definition, int heroCardDbId)
    {
        LocalProfile profile = LocalLadder.Profile ?? throw new InvalidOperationException("No save is loaded.");
        if (OwnsMatch) throw new InvalidOperationException("A run fight is already staged.");
        if (failedStart is { } failed)
        {
            profile.CancelRunFight(failed.Definition, failed.Id);
            failedStart = null;
        }
        RunEngine engine = EngineFor(definition);
        RunState run = profile.RunOf(definition);
        if (run == null || run.Status != RunStatus.Active)
        {
            // A new run with the class of the hero picked in the client (its base hero plays; skins stay cosmetic). The class
            // picker shows each class's favourite hero, so a skin's card can arrive, and the engine's card data lacks most skins.
            var hero = SabberStoneCore.Model.Cards.FromAssetId(heroCardDbId) ?? SkinClassHero(heroCardDbId)
                ?? throw new ArgumentException("Unknown hero " + heroCardDbId);
            string cls = hero.Class.ToString();
            string baseHero = SabberStoneCore.Model.Cards.HeroCard(hero.Class).Id;
            run = profile.StartRun(engine, cls, baseHero, Environment.TickCount & 0x7fffffff);
            Trace("run started " + definition.Id + " class=" + cls + " hero=" + baseHero + " seed=" + run.Seed);
        }
        LocalRunFight fight = profile.BeginRunFight(engine);
        try
        {
            EncounterSpec encounter = fight.Encounter.ToSpec(definition);
            Trace("fight " + fight.Id + " round=" + fight.Encounter.Round + " boss=" + fight.Encounter.Boss.Id + " health=" + fight.Encounter.PlayerHealth
                + " deck=" + encounter.PlayerDeck.Count + " passives=" + (encounter.PlayerLoadout?.Count ?? 0));
            NativeMatch prepared = ClientBridge.PrepareRunMatch(encounter, Environment.TickCount & 0x7fffffff);
            DebugScenario scenario = null;
#if !SOLOSTONE_RELEASE
            scenario = DebugScenario.Read(null, message => log?.LogWarning(message), ClientBridge.ClientKnowsCard, DebugScenario.RunId, NativeTestControl.DiagnosticsEnabled);
#endif
            fightId = fight.Id;
            fightEngine = engine;
            fightMatch = prepared;
            phase = FightPhase.Staged;
            ClientBridge.StartRunMatch(prepared, "run:" + fight.Id, scenario);
        }
        catch
        {
            phase = FightPhase.None;
            fightId = null;
            fightEngine = null;
            fightMatch = null;
            failedStart = (definition, fight.Id);
            try
            {
                profile.CancelRunFight(definition, fight.Id);
                failedStart = null;
            }
            catch (Exception cleanup) { log?.LogError("RUNMODE fight marker not cleared: " + cleanup.Message); }
            throw;
        }
    }

    // The class hero of a hero skin's card (as a new deck maps it), or null for any other card.
    private static SabberStoneCore.Model.Card SkinClassHero(int heroCardDbId)
    {
        string skin;
        try { skin = heroCardDbId > 0 ? GameUtils.TranslateDbIdToCardId(heroCardDbId, false) : null; }
        catch (Exception) { return null; }
        string classHero = skin == null ? null : NativeUIProjection.CreateRequestHero(skin, LocalShop.Default.HeroSkinClass);
        if (classHero == null) return null;
        Trace("run hero skin " + skin + " plays as " + classHero);
        return SabberStoneCore.Model.Cards.FromId(classHero);
    }

    // ClientBridge.Update, every frame: a finished fight settles into its run once (Won, Lost, or a tie).
    internal static void Observe(NativeMatch match)
    {
        if (phase != FightPhase.Staged || match == null || !ReferenceEquals(match, fightMatch) || match.Game?.State != SabberStoneCore.Enums.State.COMPLETE) return;
        phase = FightPhase.Settling;
        TrySettleFight();
    }

    private static bool TrySettleFight()
    {
        var match = fightMatch;
        RunFightResult result;
        RunState run;
        try
        {
            var outcome = MatchOutcome.From(match.Game, match.HumanConceded);
            result = outcome.Result == "Won" ? RunFightResult.Won : outcome.Result == "Lost" ? RunFightResult.Lost : RunFightResult.Tied;
            // Cards the fight added to the run deck ("Add it to your Dungeon Deck"); engine builds only (ENGINE_SOURCE).
            IReadOnlyList<string> additions = null;
#if ENGINE_SOURCE
            additions = SabberStoneCore.Actions.RunDeckRules.Of(match.Game.Player1);
#endif
            run = LocalLadder.Profile.ResolveRunFight(fightEngine, fightId, result, additions);
        }
        catch (Exception error)
        {
            log?.LogError("RUNMODE fight result not saved: " + error);
            return false;
        }
        phase = FightPhase.Ended;
        Trace("fight " + fightId + " " + result + " -> run " + run.Status + " round=" + run.Round + " next=" + (run.NextBoss ?? "-")
            + " offer=" + (run.Offer?.Kind.ToString() ?? "-"));
        // The ladder's screen state follows every staged match; a run fight releases it here (it has no ladder receipt).
        LocalLadder.RewardPresentationComplete();
        return true;
    }

    // NativeUIProbe.Update: once the fight's game scene is gone, the fight no longer owns anything.
    internal static void Update()
    {
        PresentWaitingRunRewards();
        if (phase == FightPhase.Ended && SceneMgr.IsInitialized() && SceneMgr.Get().GetMode() != SceneMgr.Mode.GAMEPLAY && !SceneMgr.Get().IsTransitioning())
        {
            Trace("fight " + fightId + " left its game scene for " + SceneMgr.Get().GetMode());
            phase = FightPhase.None; fightId = null; fightEngine = null; fightMatch = null; leaving = false;
        }
    }

    internal static void Open()
    {
        RunDefinition definition = Current;
        if (definition == null) return;
        AdventureConfig.Get().SetSelectedAdventureMode((AdventureDbId)definition.Client.Adventure, (AdventureModeDbId)definition.Client.Mode);
        log?.LogInfo("RUNMODE open " + definition.Id + " adventure=" + definition.Client.Adventure + " mode=" + definition.Client.Mode);
        openPending = true;
        NativeUIProbe.Navigate(SceneMgr.Mode.ADVENTURE);
    }

    // Set from Open until the adventure scene has loaded: the scene being loaded is the run mode's.
    private static bool openPending;

    // The adventure scene, waking up, restores the last adventure from the options and falls back to Practice for one the
    // account does not own; coming back from a run fight it then waits for Practice's save data forever. While a run mode
    // is being opened, its own adventure is selected right after.
    private static void AdventureSceneAwake(AdventureConfig __instance)
    {
        if (!Enabled || !openPending || Current == null) return;
        __instance.SetSelectedAdventureMode((AdventureDbId)Current.Client.Adventure, (AdventureModeDbId)Current.Client.Mode);
        Trace("adventure scene awake: selected " + Current.Id);
    }

    // The adventure scene opens on its chooser; a run mode goes straight to its own screen (as the chooser's Choose would).
    internal static void SceneLoaded()
    {
        if (!Enabled || Current == null) return;
        var config = AdventureConfig.Get();
        Trace("adventure scene loaded: selected=" + config.GetSelectedAdventure() + "/" + config.GetSelectedMode() + " subscene=" + config.CurrentSubScene);
        // The scene restores the last adventure the player chose on load; select the run mode's again.
        openPending = false;
        if (config.GetSelectedAdventure() != (AdventureDbId)Current.Client.Adventure || config.GetSelectedMode() != (AdventureModeDbId)Current.Client.Mode)
            config.SetSelectedAdventureMode((AdventureDbId)Current.Client.Adventure, (AdventureModeDbId)Current.Client.Mode);
        // From the hub the scene opens on its chooser; back from a fight it already shows the run mode's screen.
        if (config.CurrentSubScene != Assets.AdventureData.Adventuresubscene.DUNGEON_CRAWL) config.ChangeSubSceneToSelectedAdventure();
        Trace("subscene -> " + config.CurrentSubScene);
        // A card back or run reward still unshown (the game closed before) shows now, unless a run-end sequence is about
        // to show it. A retired run has no run-end sequence (the client skips its end screen for one and never writes
        // RunEndSeen), so it queues here like an already-seen run.
        RunState run = LocalLadder.Profile?.RunOf(Current);
        if (run == null || run.Status == RunStatus.Active || run.Status == RunStatus.Retired || run.RunEndSeen) QueueRunRewards(Current);
    }

    // ---- Rewards ----
    // A run's end-of-run rewards (#27: gold, dust, packs) and the mode's card backs (Dungeon Run: Candle King) show in the
    // client's own reward display; the grants themselves were committed with the run's end (LocalProfileRuns). They wait
    // until the adventure screen is settled and the run-end banner ("Dungeon cleared with ...") is closed, then show
    // together in one batch: the currencies and packs first, the card backs behind them, so neither can overlap or drop
    // the other. Dismissed, they count as shown — and only then: closing the game with the popup up re-presents the same
    // receipts next launch, never re-granting them.
    private static bool presentingRewards;
    // Bumped by every batch: a dismissal callback only clears presentingRewards while its batch is still the newest one, so
    // a late callback from a batch the watchdog already stood down cannot end a newer batch's presentation.
    private static int presentationToken;
    private static RunDefinition rewardsWaiting;
    // The batch under the client's display (LoadAndDisplayRewards), waiting for its callback: what it holds, since when,
    // and what a fallback notice would say. Exactly these receipts and backs are acknowledged when it ends.
    private static RunDefinition presentingDefinition;
    private static List<string> presentingReceiptIds = new List<string>();
    private static List<int> presentingBackIds = new List<int>();
    private static string presentingSummary;
    private static float presentingSince;
    private const float PresentationTimeoutSeconds = 60f;

    private static void QueueRunRewards(RunDefinition definition)
    {
        if (definition != null) rewardsWaiting = definition;
    }

    private static void PresentWaitingRunRewards()
    {
        // Watchdog (NativeRewardUI's presentation fallback, bounded like its load timeout): the client's
        // LoadAndDisplayRewards owes a callback, and a silent failure (a prefab that never loads) must not leave
        // presentingRewards held forever, stalling every later popup. It only ever fires on a load that stalled BEFORE
        // showing: once the batch is on screen (the client's reward display, or any dialog or popup over it) the callback
        // is waiting on the player, not a stall, so the clock restarts while it is visible and a display that closes
        // without its callback still gets one full stall window. After the timeout the batch is acknowledged with a
        // plain notice instead — the grants were already committed with the run's end, so the player is told what they
        // got and nothing waits on a presentation that will never answer. A late real callback after it is harmless:
        // acknowledging the same ids again credits nothing.
        if (presentingRewards && RewardPresentationVisible()) presentingSince = UnityEngine.Time.realtimeSinceStartup;
        if (presentingRewards && UnityEngine.Time.realtimeSinceStartup - presentingSince > PresentationTimeoutSeconds)
        {
            presentationToken++;
            presentingRewards = false;
            log?.LogWarning("RUNMODE run rewards not presented in " + (int)PresentationTimeoutSeconds + " s; falling back to a notice");
            FallbackNotice(presentingDefinition, presentingReceiptIds, presentingBackIds, presentingSummary);
        }
        if (rewardsWaiting == null || presentingRewards || !SceneMgr.IsInitialized() || SceneMgr.Get().IsTransitioning()
            || SceneMgr.Get().GetMode() != SceneMgr.Mode.ADVENTURE || BannerManager.Get()?.IsShowing == true) return;
        RunDefinition definition = rewardsWaiting;
        rewardsWaiting = null;
        LocalProfile profile = LocalLadder.Profile;
        if (profile == null) return;
        var receipts = profile.UnshownRunRewards(definition);
        var backs = profile.UnshownRunCardBacks(definition).Where(id => GameDbf.CardBack?.GetRecord(id) != null).ToList();
        var receiptIds = receipts.Select(receipt => receipt.Id).ToList();
        int gold = receipts.Sum(receipt => receipt.Gold), dust = receipts.Sum(receipt => receipt.Dust);
        var items = new List<RewardData>();
        if (gold > 0) items.Add(new GoldRewardData(gold));
        if (dust > 0) items.Add(new ArcaneDustRewardData(dust));
        foreach (var packs in receipts.SelectMany(receipt => receipt.PackTypes).GroupBy(type => type, StringComparer.Ordinal))
            items.Add(new BoosterPackRewardData(BoosterId(packs.Key), packs.Count()));
        items.AddRange(backs.Select(id => (RewardData)new CardBackRewardData(id)));
        if (items.Count == 0)
        {
            // Nothing this client can display (pack art and card back records all missing): keep the receipts' own
            // bookkeeping moving so they are not retried forever, but never clear backs that were not shown.
            if (receipts.Count > 0) try { profile.MarkRunRewardsShown(definition, receiptIds); }
                catch (Exception error) { log?.LogError("RUNMODE run rewards not marked shown: " + error.Message); }
            return;
        }
        presentingRewards = true;
        presentingSince = UnityEngine.Time.realtimeSinceStartup;
        presentingDefinition = definition;
        presentingReceiptIds = receiptIds;
        presentingBackIds = backs;
        presentingSummary = Summary(gold, dust, receipts.Sum(receipt => receipt.PackTypes.Count), backs);
        Trace("run rewards shown: gold=" + gold + " dust=" + dust + " backs=" + string.Join(",", backs));
        int token = ++presentationToken;
        try
        {
            RewardUtils.LoadAndDisplayRewards(items, () => {
                // Only the newest batch clears the flag (the token): a late callback from one the watchdog stood down
                // must not end a newer batch's presentation while its popup is still up.
                if (token == presentationToken) presentingRewards = false;
                Trace("run rewards dismissed");
                // The batch's own lists, not the fields: a late callback after a newer batch began acknowledges only
                // what it presented.
                RunPresented(definition, receiptIds, backs);
            });
        }
        catch (Exception error)
        {
            log?.LogError("RUNMODE run rewards not shown: " + error);
            presentationToken++;
            presentingRewards = false;
            FallbackNotice(definition, receiptIds, backs, presentingSummary);
        }
    }

    // A finished presentation — the display's own callback, or the dismissal of the notice a stalled or failed one fell
    // back to — acknowledges exactly the receipts and card backs of its batch: one added while a popup was up (another run
    // ended) stays unshown for its own presentation. Presentation bookkeeping only; nothing is granted again.
    private static void RunPresented(RunDefinition definition, List<string> receiptIds, List<int> backs)
    {
        LocalProfile profile = LocalLadder.Profile;
        if (definition == null || profile == null) return;
        try
        {
            if (receiptIds != null && receiptIds.Count > 0) profile.MarkRunRewardsShown(definition, receiptIds);
            if (backs != null && backs.Count > 0) profile.MarkRunCardBacksShown(definition, backs);
        }
        catch (Exception error) { log?.LogError("RUNMODE run rewards not marked shown: " + error.Message); }
    }

    // The fallback for a batch the client's display never showed (a load that stalled, or one that threw): a plain notice
    // says what the run already credited, and the batch counts as shown only when the player closes it — until then it is
    // still owed, exactly like a popup still on screen. If even the notice cannot show, the receipts stay unshown and are
    // re-presented the next time the scene settles.
    private static void FallbackNotice(RunDefinition definition, List<string> receiptIds, List<int> backs, string summary) =>
        Notice("The run's rewards were already added to your profile: " + summary + ".",
            () => RunPresented(definition, receiptIds, backs));

    // Whether the batch is on screen right now: the client's reward display itself, or any dialog or popup over it (the
    // same openness the readiness checks in NativeUIProbe read).
    private static bool RewardPresentationVisible() =>
        RewardBoxesDisplay.Get() != null
        || DialogManager.Get()?.ShowingDialog() == true
        || PopupDisplayManager.Get()?.IsShowing == true;

    // What the fallback notice says the batch credited.
    private static string Summary(int gold, int dust, int packs, List<int> backs)
    {
        var parts = new List<string>();
        if (gold > 0) parts.Add(gold + " Gold");
        if (dust > 0) parts.Add(dust + " Arcane Dust");
        if (packs > 0) parts.Add(packs + (packs == 1 ? " card pack" : " card packs"));
        if (backs.Count > 0) parts.Add(backs.Count == 1 ? "card back " + backs[0] : "card backs " + string.Join(",", backs));
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }

    // A pack type's native booster id with the same safety as the match reward boxes (LocalRewardSafety): a booster whose
    // art this client cannot show falls back to the Classic booster rather than breaking the reward display.
    private static int BoosterId(string packType) => LocalRewardSafety.BoosterId(LocalEconomy.RollRewardVersion, packType,
        FairPackRules.NativeBoosterId, NativeRewardUI.BoosterActorAvailable);

    // ---- Save data ----
    // The save keys a shipped run mode owns (Dungeon Run: server 24, client 42).
    internal static bool OwnsKey(GameSaveKeyId key) => Enabled && DefinitionFor(key) != null;

    // Returning from a run fight, the adventure scene briefly has its default adventure (Practice) selected and asks for that
    // adventure's save key, which is none (0). Answered empty; nothing to serve.
    internal static bool IgnoresKey(GameSaveKeyId key) => Enabled && (int)key == 0;

    private static RunDefinition DefinitionFor(GameSaveKeyId key) =>
        RunCatalog.All.FirstOrDefault(definition => definition.Client.ServerKey == (int)key || definition.Client.ClientKey == (int)key);

    private static int Dbf(string id) => SabberStoneCore.Model.Cards.FromId(id).AssetId;
    private static int ClassId(string cls) => (int)Enum.Parse(typeof(SabberStoneCore.Enums.CardClass), cls);
    private static int Health(string id) => SabberStoneCore.Model.Cards.FromId(id)[SabberStoneCore.Enums.GameTag.HEALTH];

    // Puts the run mode's values for this key into the client's save-data cache: the server key gets the run as the Dungeon
    // Crawl display reads it (RunSaveData), the client key the flags the client wrote before (voice lines, tutorials).
    internal static void Serve(GameSaveKeyId key, Action<PegasusShared.GameSaveDataUpdate> apply)
    {
        RunDefinition definition = DefinitionFor(key);
        LocalProfile profile = LocalLadder.Profile;
        if (definition == null || profile == null) return;
        IEnumerable<KeyValuePair<int, long[]>> values;
        if ((int)key == definition.Client.ServerKey)
        {
            RunState run = profile.RunOf(definition);
            int health = run == null ? 0 : EngineFor(definition).FightStartHealth(run);
            var wins = profile.RunWins(definition).Select(w => new RunClassWinCount { Class = w.Class, Bosses = w.Bosses, Runs = w.Runs });
            values = RunSaveData.Project(definition, run, wins, health, Dbf, ClassId, Health);
            Trace("serve " + key + ": run=" + (run == null ? "none" : run.Status + " round " + run.Round + " next " + (run.NextBoss ?? "-")
                + " offer " + (run.Offer?.Kind.ToString() ?? "-")));
        }
        else values = profile.RunClientFlags(definition).Select(f => new KeyValuePair<int, long[]>(f.Subkey, f.Values.ToArray()));
        apply(new PegasusShared.GameSaveDataUpdate { Tuple = new List<PegasusShared.GameSaveKey> { new PegasusShared.GameSaveKey { Id = (long)key } } });
        foreach (var value in values)
            apply(new PegasusShared.GameSaveDataUpdate {
                Tuple = new List<PegasusShared.GameSaveKey> { new PegasusShared.GameSaveKey { Id = (long)key }, new PegasusShared.GameSaveKey { Id = value.Key } },
                Value = new PegasusShared.GameSaveDataValue { IntValue = value.Value.ToList() },
            });
    }

    // A value the client wrote to the run mode's keys: a choice, the run-end screen seen, or retire (server key) becomes a run
    // operation; anything on the client key is kept for the next launch.
    internal static void Write(GameSaveDataManager.SubkeySaveRequest request)
    {
        RunDefinition definition = DefinitionFor(request.Key);
        LocalProfile profile = LocalLadder.Profile;
        if (definition == null || profile == null) return;
        long[] values = request.Long_Values ?? new long[0];
        if ((int)request.Key == definition.Client.ClientKey)
        {
            profile.SetRunClientFlag(definition, (int)request.Subkey, values);
            return;
        }
        RunWrite write = RunSaveData.Interpret((int)request.Subkey, values);
        Trace("write " + request.Subkey + "=" + string.Join(",", values) + " -> " + write.Kind + (write.Kind == RunWriteKind.ChooseLoot || write.Kind == RunWriteKind.ChooseTreasure ? " " + write.Index : ""));
        RunEngine engine = EngineFor(definition);
        RunState run = profile.RunOf(definition);
        switch (write.Kind)
        {
            case RunWriteKind.ChooseLoot:
            case RunWriteKind.ChooseTreasure:
                bool loot = write.Kind == RunWriteKind.ChooseLoot;
                // A choice for the offer the client showed: loot for a loot offer, a treasure for a treasure offer.
                // The client always shows three slots; with fewer options a slot is an empty crate, and choosing it does nothing.
                if (run?.Offer != null && (run.Offer.Kind == RunRewardKind.Loot) == loot && write.Index >= 0 && write.Index < run.Offer.Options.Count)
                    profile.ChooseRunReward(engine, write.Index);
                break;
            case RunWriteKind.RunEndSeen:
                if (run != null && run.Status != RunStatus.Active && !run.RunEndSeen) profile.MarkRunEndSeen(engine);
                // The client writes this at the end of its run-end sequence (the banner may still be up; the rewards wait).
                QueueRunRewards(definition);
                break;
            case RunWriteKind.Retire:
                // The client skips its run-end screen for a retired run and never writes RunEndSeen, so the reward cannot
                // wait on that marker: it queues the moment the retire itself is saved.
                if (run != null && run.Status == RunStatus.Active)
                {
                    profile.RetireRun(engine);
                    QueueRunRewards(definition);
                }
                break;
        }
    }

    internal static void Trace(string message) => log?.LogInfo("RUNMODE " + message);

    // ---- Test tools ----
    // The run as a tester reads it (test control's state, hook builds): status, Health of the next fight, next boss, the
    // pending offer and the deck, with card names. Null without a run mode or a save.
    private static RunEngine testEngine;
    internal static JsonNode TestView()
    {
        RunDefinition definition = Current;
        LocalProfile profile = LocalLadder.Profile;
        if (!Enabled || definition == null || profile == null) return null;
        string Name(string id)
        {
            try { return SabberStoneCore.Model.Cards.FromId(id).Name; }
            catch (KeyNotFoundException) { return id; }
        }
        JsonList Names(IEnumerable<string> ids) { var list = new JsonList(); foreach (string id in ids) list.Add(Name(id)); return list; }
        var node = new JsonNode { { "mode", definition.Id } };
        RunState run = profile.RunOf(definition);
        if (run == null) { node["status"] = "none"; return node; }
        if (testEngine == null || testEngine.Definition != definition) testEngine = EngineFor(definition);
        node["status"] = run.Status.ToString();
        node["class"] = run.Class;
        node["round"] = run.Round;
        node["bossesDefeated"] = run.BossesDefeated;
        node["health"] = testEngine.FightStartHealth(run);
        node["nextBoss"] = run.NextBoss == null ? null : Name(definition.Boss(run.NextBoss).Hero) + " (" + run.NextBoss + ")";
        node["lostTo"] = run.LostTo;
        node["runEndSeen"] = run.RunEndSeen;
        node["deckCount"] = run.Deck.Count;
        node["deck"] = Names(run.Deck);
        node["passives"] = Names(run.Passives);
        if (run.Offer != null)
        {
            var options = new JsonList();
            foreach (RunOption option in run.Offer.Options)
                options.Add(new JsonNode { { "title", option.Title == null ? null : Name(option.Title) }, { "cards", Names(option.Cards) } });
            node["offer"] = new JsonNode { { "kind", run.Offer.Kind.ToString() }, { "options", options } };
        }
        return node;
    }
}
