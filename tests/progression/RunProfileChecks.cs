using System.Xml.Serialization;
using EngineCards = SabberStoneCore.Model.Cards;

// Run modes on the save (plugin/LocalProfileRuns.cs): a run starts, its boss fights are marked while under way, results move
// the run and the class tallies in one commit, an interrupted fight is fought again, and nothing of it reaches the match
// ledger, XP or ladder. A run that ends with at least one boss defeated pays its end-of-run reward (#27) in the same commit,
// through an immutable receipt that survives reloads until the client has presented it. Older saves stay byte-identical,
// and run data that cannot be right is refused at load.
internal static class RunProfileChecks
{
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }
    static void Reject(Action action, string message)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidOperationException || error is IOException || error is InvalidDataException)
        { Console.WriteLine("PASS " + message); return; }
        throw new Exception("Expected rejection: " + message);
    }

    static bool Playable(string id) { try { return EngineCards.FromId(id).Implemented; } catch (KeyNotFoundException) { return false; } }
    static bool Labelled(string id) { try { return EngineCards.FromId(id) != null; } catch (KeyNotFoundException) { return false; } }

    static string Describe(RunState s) => s == null ? "none" : string.Join("|", s.Status, s.Step, s.Round, s.NextBoss, s.LostTo,
        string.Join(",", s.Deck), string.Join(",", s.Passives), string.Join(",", s.BossesFought), string.Join(",", s.PendingRewards),
        s.Offer == null ? "-" : s.Offer.Kind + ":" + string.Join(";", s.Offer.Options.Select(o => o.Title + "=" + string.Join(",", o.Cards))), s.RunEndSeen);

    internal static void Run(string root)
    {
        if (NpcWorldJson.Parser == null) NpcWorldJson.Parser = text => MiniJSON.Json.Deserialize(text);
        RunDefinition definition = RunDefinition.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "runs", "complete-run.json")));
        var engine = new RunEngine(RunAdmission.Evaluate(definition, Playable, Labelled));
        string dir = Path.Combine(root, "runs"); Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "profile.xml");

        // #27: the end-of-run reward table this build ships, and its full-clear row (a fresh save's default pace scales it).
        RunRewardTable rewardTable = RunRewardTable.Rewards();
        rewardTable.Pay(8, out int fullClearGold, out int fullClearDust, out int fullClearPacks);
        // The table's contract with the save (RunCatalog checks the same at load in the plugin): every round of the shipped
        // mode has a row, no row pays over the receipt amount cap at any pace a save can carry, and the table's raw row
        // bound is the save's receipt cap (the suites compile the two apart, so the pair is pinned here).
        rewardTable.CheckCoverage(definition.Rounds.Count);
        rewardTable.CheckPayoutBounds(GrindTiers.All, LocalProfile.MaximumRunRewardAmount);
        Check(RunRewardTable.MaximumRowAmount == LocalProfile.MaximumRunRewardAmount, "the table's raw row bound is the save's receipt amount cap");
        int Packs(LocalProfile profile) => profile.PackInventory.Sum(pack => pack.Count);
        // Drives a run of cls to a chosen end: bosses wins first (its offers drained), then a loss, a retire, or all eight.
        RunState EndRun(LocalProfile profile, string cls, string hero, long seed, int bosses, string end)
        {
            RunState state = profile.StartRun(engine, cls, hero, seed);
            while (state.Status == RunStatus.Active)
            {
                if (state.Offer != null) state = profile.ChooseRunReward(engine, 0);
                else if (state.BossesDefeated >= bosses && end != "Won")
                    state = end == "Lost" ? profile.ResolveRunFight(engine, profile.BeginRunFight(engine).Id, RunFightResult.Lost)
                        : profile.RetireRun(engine);
                else state = profile.ResolveRunFight(engine, profile.BeginRunFight(engine).Id, RunFightResult.Won);
            }
            return state;
        }

        int gold; long dust; int matches; int stars;
        using (var profile = new LocalProfile(path))
        {
            profile.CommitChange(next => 0);
            Check(profile.RunOf(definition) == null && !File.ReadAllText(path).Contains("<Runs"), "a save that never played a run stores no run data");
            gold = profile.StoredGoldBalance; dust = profile.DustBalance; matches = profile.History.Count; stars = profile.Ladder.StarIndex;
            RunState started = profile.StartRun(engine, "MAGE", "HERO_08", 11);
            Check(started.Status == RunStatus.Active && Describe(profile.RunOf(definition)) == Describe(started), "a run starts and is stored");
            Reject(() => profile.StartRun(engine, "WARRIOR", "HERO_01", 12), "a second run of the mode is refused while one is active");
        }
        string fightId; string before;
        using (var profile = new LocalProfile(path))
        {
            before = Describe(profile.RunOf(definition));
            Check(before.StartsWith("Active|", StringComparison.Ordinal), "the run survives a relaunch");
            LocalRunFight fight = profile.BeginRunFight(engine);
            fightId = fight.Id;
            Check(fight.Encounter.Round == 1 && fight.Encounter.PlayerHealth == 15 && profile.RunFightUnderway(definition), "a boss fight is marked under way");
            Reject(() => profile.BeginLaunch("mage", "warrior", 5, _ => { }), "no ladder match starts during a run fight");
            Reject(() => profile.BeginRunFight(engine), "no second run fight");
            Reject(() => profile.RetireRun(engine), "a run cannot change during its fight");
        }
        using (var profile = new LocalProfile(path))
        {
            // The game closed mid-fight: recovery clears the marker and the same boss waits, with the same Health and deck.
            profile.RecoverInterrupted();
            Check(!profile.RunFightUnderway(definition) && Describe(profile.RunOf(definition)) == before, "an interrupted fight leaves the run as it was");
            Reject(() => profile.ResolveRunFight(engine, fightId, RunFightResult.Won), "the interrupted fight's result is not accepted");
            LocalRunFight again = profile.BeginRunFight(engine);
            Check(again.Encounter.Boss.Id == profile.RunOf(definition).NextBoss && again.Id != fightId, "the same boss is fought again");
            Reject(() => profile.ResolveRunFight(engine, "not-the-fight", RunFightResult.Won), "a result for another fight is refused");
            profile.CancelRunFight(definition, "not-the-fight");
            Check(profile.RunFightUnderway(definition), "a start rollback leaves another fight's marker alone");
            foreach (string fault in new[] { "write", "replace" })
            {
                profile.CommitFailure = step => { if (step == fault) throw new IOException("injected " + fault + " failure"); };
                bool failed = false;
                try { profile.ResolveRunFight(engine, again.Id, RunFightResult.Won); }
                catch (IOException) { failed = true; }
                finally { profile.CommitFailure = null; }
                Check(failed && profile.RunFightUnderway(definition) && Describe(profile.RunOf(definition)) == before
                    && profile.RunWins(definition).Count == 0 && profile.UnshownRunRewards(definition).Count == 0,
                    "failed " + fault + " keeps the result pending");
            }
            RunState won = profile.ResolveRunFight(engine, again.Id, RunFightResult.Won);
            Reject(() => profile.ResolveRunFight(engine, again.Id, RunFightResult.Won), "a settled fight cannot grant a second win");
            Check(won.Offer != null && won.NextBoss != null && !profile.RunFightUnderway(definition), "a win moves the run to its rewards, the next boss already chosen");
            Check(profile.RunWins(definition).Single().Bosses == 1, "the win counts for the class");
        }
        using (var profile = new LocalProfile(path))
        {
            Check(profile.RunOf(definition).Offer != null, "a pending reward survives a relaunch");
            RunState state = profile.RunOf(definition);
            while (state.Status == RunStatus.Active)
            {
                if (state.Offer != null) state = profile.ChooseRunReward(engine, 1);
                else state = profile.ResolveRunFight(engine, profile.BeginRunFight(engine).Id, RunFightResult.Won);
            }
            Check(state.Status == RunStatus.Won && state.BossesDefeated == 8, "a whole run is won through the profile");
            var wins = profile.RunWins(definition).Single();
            Check(wins.Class == "MAGE" && wins.Bosses == 8 && wins.Runs == 1, "eight boss wins and one run win for Mage");
            profile.MarkRunEndSeen(engine);
            Check(profile.RunOf(definition).RunEndSeen, "the run-end screen is remembered");

            RunState lost = profile.StartRun(engine, "WARRIOR", "HERO_01", 13);
            lost = profile.ResolveRunFight(engine, profile.BeginRunFight(engine).Id, RunFightResult.Lost);
            Check(lost.Status == RunStatus.Lost && profile.RunWins(definition).All(w => w.Class != "WARRIOR"), "a loss ends the run and counts nothing");
            // The won run paid its end-of-run reward (#27); the boss-less loss paid nothing. Neither touched the ledger or ladder.
            GrindTier tier = profile.GrindTier;
            Check(profile.StoredGoldBalance == gold + tier.Gold(fullClearGold) && profile.DustBalance == dust + tier.Dust(fullClearDust)
                && profile.UnopenedPacks == fullClearPacks && profile.History.Count == matches && profile.Ladder.StarIndex == stars,
                "a won run pays its end-of-run reward; a boss-less loss pays nothing; neither moves ladder or match history");
            var paid = profile.UnshownRunRewards(definition);
            Check(paid.Count == 1 && paid[0].Status == "Won" && paid[0].BossesDefeated == 8 && paid[0].Class == "MAGE"
                && paid[0].Gold == tier.Gold(fullClearGold) && paid[0].Dust == tier.Dust(fullClearDust) && paid[0].PackTypes.Count == fullClearPacks
                && paid[0].GrindTier == tier.Id && paid[0].TableVersion == rewardTable.Version,
                "the won run's receipt records the table row, the pace and the pack count of its day");

            profile.SetRunClientFlag(definition, 161, new long[] { 3, 4 });
            profile.SetRunClientFlag(definition, 162, new long[] { 1 });
            profile.SetRunClientFlag(definition, 162, new long[0]);
        }
        using (var profile = new LocalProfile(path))
        {
            var flags = profile.RunClientFlags(definition);
            Check(flags.Count == 1 && flags[0].Subkey == 161 && flags[0].Values.SequenceEqual(new long[] { 3, 4 }), "client flags are kept, and an empty one removed");
            Check(profile.RunOf(definition).Status == RunStatus.Lost, "the last run stays readable after it ended");
        }

        // The mode's card back (the fixture's 119, like Candle King) comes with a run won with each of its classes: owned at
        // once, waiting to be shown in the client, granted only once.
        RunState WinWholeRun(LocalProfile profile, string cls, string hero, long seed)
        {
            RunState state = profile.StartRun(engine, cls, hero, seed);
            while (state.Status == RunStatus.Active)
                state = state.Offer != null ? profile.ChooseRunReward(engine, 0) : profile.ResolveRunFight(engine, profile.BeginRunFight(engine).Id, RunFightResult.Won);
            return state;
        }
        using (var profile = new LocalProfile(path))
        {
            Check(!profile.OwnedCardBacks.Contains(119) && profile.UnshownRunCardBacks(definition).Count == 0, "no card back while a class has no won run");
            RunState won = WinWholeRun(profile, "WARRIOR", "HERO_01", 31);
            Check(won.Status == RunStatus.Won && profile.OwnedCardBacks.Contains(119) && profile.UnshownRunCardBacks(definition).SequenceEqual(new[] { 119 }),
                "a run won with the last class grants the card back, waiting to be shown");
        }
        using (var profile = new LocalProfile(path))
        {
            Check(profile.OwnedCardBacks.Contains(119) && profile.UnshownRunCardBacks(definition).Count == 1, "the card back grant survives a relaunch");
            // The Warrior clear that earned the back also paid its run reward; another full clear below pays again.
            int backGold = profile.StoredGoldBalance; long backDust = profile.DustBalance;
            profile.MarkRunCardBacksShown(definition, profile.UnshownRunCardBacks(definition));
            Check(profile.UnshownRunCardBacks(definition).Count == 0 && profile.OwnedCardBacks.Contains(119), "shown, the card back stays owned");
            WinWholeRun(profile, "MAGE", "HERO_08", 32);
            Check(profile.UnshownRunCardBacks(definition).Count == 0 && profile.OwnedCardBacks.Count(back => back == 119) == 1, "a later won run grants it no second time");
            Check(profile.StoredGoldBalance == backGold + profile.GrindTier.Gold(fullClearGold) && profile.DustBalance == backDust + profile.GrindTier.Dust(fullClearDust)
                && profile.History.Count == matches, "the card back itself moves no gold, dust or match history (its run's reward does)");
        }

        // ---- End-of-run rewards (#27) ----
        var serializer = new XmlSerializer(typeof(LocalProfileData));
        LocalProfileData Read(string file) { using (var stream = File.OpenRead(file)) return (LocalProfileData)serializer.Deserialize(stream); }
        void Write(string file, LocalProfileData data) { using (var stream = File.Create(file)) serializer.Serialize(stream, data); }
        // The whole curve, ended every way a run ends, on a fresh save: every row pays its tier-scaled gold and dust and its
        // packs (from the standard reward pack selection), balances and inventory move with the receipt, and the packs are
        // fair expansion sets, never the generic Standard or Legacy pack.
        string rewardsPath = Path.Combine(dir, "rewards.xml");
        using (var profile = new LocalProfile(rewardsPath))
        {
            profile.CommitChange(next => 0);
            GrindTier tier = profile.GrindTier;
            // Eight bosses is a full clear: the eighth win ends the run as Won, so only lesser counts can end Lost or Retired.
            for (int bosses = 1; bosses <= 8; bosses++)
                foreach (string end in bosses == 8 ? new[] { "Won" } : new[] { "Lost", "Retired" })
                {
                    int goldBefore = profile.StoredGoldBalance; long dustBefore = profile.DustBalance; int packsBefore = Packs(profile);
                    int receiptsBefore = profile.UnshownRunRewards(definition).Count;
                    RunState state = EndRun(profile, "MAGE", "HERO_08", 1000 + bosses * 10 + end.Length, bosses, end);
                    rewardTable.Pay(bosses, out int rowGold, out int rowDust, out int rowPacks);
                    var receipts = profile.UnshownRunRewards(definition);
                    var receipt = receipts[receipts.Count - 1];
                    Check(state.Status.ToString() == end && receipts.Count == receiptsBefore + 1
                        && receipt.Status == end && receipt.BossesDefeated == bosses && receipt.Class == "MAGE"
                        && receipt.GrindTier == tier.Id && receipt.TableVersion == rewardTable.Version
                        && receipt.Gold == tier.Gold(rowGold) && receipt.Dust == tier.Dust(rowDust) && receipt.PackTypes.Count == rowPacks
                        && profile.StoredGoldBalance == goldBefore + receipt.Gold && profile.DustBalance == dustBefore + receipt.Dust
                        && Packs(profile) == packsBefore + rowPacks
                        && receipt.PackTypes.All(pack => FairPackRules.IsKnown(pack) && pack != FairPackRules.Standard && pack != FairPackRules.Legacy),
                        "a run ended " + end + " after " + bosses + " bosses pays exactly its table row at the save's pace");
                }
            // Boss-less runs are the anti-farm rule: no receipt, no gold, no dust, no packs.
            int noneGold = profile.StoredGoldBalance; long noneDust = profile.DustBalance; int nonePacks = Packs(profile);
            int noneReceipts = profile.UnshownRunRewards(definition).Count;
            Check(EndRun(profile, "WARRIOR", "HERO_01", 2001, 0, "Lost").Status == RunStatus.Lost
                && EndRun(profile, "WARRIOR", "HERO_01", 2002, 0, "Retired").Status == RunStatus.Retired
                && profile.UnshownRunRewards(definition).Count == noneReceipts
                && profile.StoredGoldBalance == noneGold && profile.DustBalance == noneDust && Packs(profile) == nonePacks,
                "a boss-less loss and a boss-less retire pay nothing and store no receipt");
        }
        // Crash recovery: the receipts outlive the session (they were granted, just not presented), marking them shown
        // credits nothing again, and a reload keeps them shown. Balances never move on either path.
        int unshownCount; int shownGold; long shownDust; int shownPacks;
        using (var profile = new LocalProfile(rewardsPath))
        {
            unshownCount = profile.UnshownRunRewards(definition).Count;
            shownGold = profile.StoredGoldBalance; shownDust = profile.DustBalance; shownPacks = Packs(profile);
            Check(unshownCount > 0, "unshown run rewards wait across a reload");
        }
        using (var profile = new LocalProfile(rewardsPath))
        {
            profile.MarkRunRewardsShown(definition, profile.UnshownRunRewards(definition).Select(receipt => receipt.Id));
            Check(profile.UnshownRunRewards(definition).Count == 0
                && profile.StoredGoldBalance == shownGold && profile.DustBalance == shownDust && Packs(profile) == shownPacks,
                "marking run rewards shown credits nothing again");
        }
        using (var profile = new LocalProfile(rewardsPath))
            Check(profile.UnshownRunRewards(definition).Count == 0, "shown run rewards stay shown after another reload");

        // Every pace scales the same row: the receipt keeps the tier it was paid under.
        foreach (GrindTier pace in GrindTiers.All)
        {
            string tierPath = Path.Combine(dir, "tier-" + pace.Id + ".xml");
            using (var tierProfile = new LocalProfile(tierPath))
            {
                tierProfile.CommitChange(next => 0);
                tierProfile.SetGrindTier(pace.Id);
                Check(tierProfile.GrindTier.Id == pace.Id, "the save plays at the " + pace.Name + " pace");
                EndRun(tierProfile, "MAGE", "HERO_08", 3000 + pace.Id.Length, 2, "Lost");
                rewardTable.Pay(2, out int rowGold, out int rowDust, out int rowPacks);
                var receipt = tierProfile.UnshownRunRewards(definition).Single();
                Check(receipt.GrindTier == pace.Id && receipt.Gold == pace.Gold(rowGold) && receipt.Dust == pace.Dust(rowDust)
                    && receipt.PackTypes.Count == rowPacks, "run rewards follow the " + pace.Name + " pace");
            }
        }
        // A later pace change never rewrites a paid receipt; the next run pays at the new pace.
        string pacePath = Path.Combine(dir, "pace.xml");
        string paidTier; int paidGold; long paidDust;
        using (var profile = new LocalProfile(pacePath))
        {
            profile.CommitChange(next => 0);
            EndRun(profile, "MAGE", "HERO_08", 4001, 3, "Lost");
            var receipt = profile.UnshownRunRewards(definition).Single();
            paidTier = receipt.GrindTier; paidGold = receipt.Gold; paidDust = receipt.Dust;
            profile.SetGrindTier(GrindTiers.GrinderId);
        }
        using (var profile = new LocalProfile(pacePath))
        {
            var receipt = profile.UnshownRunRewards(definition).Single();
            Check(receipt.GrindTier == paidTier && receipt.Gold == paidGold && receipt.Dust == paidDust,
                "a pace change never rewrites a paid receipt");
            EndRun(profile, "WARRIOR", "HERO_01", 4002, 3, "Lost");
            rewardTable.Pay(3, out int rowGold, out int rowDust, out _);
            var newest = profile.UnshownRunRewards(definition).Last();
            Check(newest.GrindTier == GrindTiers.GrinderId && newest.Gold == GrindTiers.Grinder.Gold(rowGold)
                && newest.Dust == GrindTiers.Grinder.Dust(rowDust), "the next run pays at the new pace");
        }

        // The history cap bounds presented receipts, never a payout: 21 grants with none presented keep every receipt (each
        // across its own reload), a receipt left out of a batch stays unshown for its own, and marking the last one shown
        // trims the oldest so shown history settles exactly at the cap.
        string capPath = Path.Combine(dir, "cap.xml");
        using (var profile = new LocalProfile(capPath))
        {
            profile.CommitChange(next => 0);
            for (int run = 1; run <= LocalProfile.MaximumRunRewardReceipts + 1; run++)
                EndRun(profile, "MAGE", "HERO_08", 7000 + run, 1, "Lost");
            Check(profile.UnshownRunRewards(definition).Count == LocalProfile.MaximumRunRewardReceipts + 1,
                "the history cap never trims a receipt the client has not presented");
        }
        using (var profile = new LocalProfile(capPath))
            Check(profile.UnshownRunRewards(definition).Count == LocalProfile.MaximumRunRewardReceipts + 1,
                "an unshown receipt survives the cap across a reload");
        string oldest;
        using (var profile = new LocalProfile(capPath))
        {
            oldest = profile.UnshownRunRewards(definition).First().Id;
            profile.MarkRunRewardsShown(definition, profile.UnshownRunRewards(definition).Skip(1).Select(receipt => receipt.Id));
            Check(profile.UnshownRunRewards(definition).Count == 1 && profile.UnshownRunRewards(definition)[0].Id == oldest,
                "only the receipts of a presented batch count as shown");
        }
        using (var profile = new LocalProfile(capPath))
        {
            profile.MarkRunRewardsShown(definition, profile.UnshownRunRewards(definition).Select(receipt => receipt.Id));
            var history = Read(capPath).Runs[0].RunRewards;
            Check(profile.UnshownRunRewards(definition).Count == 0 && history.Count == LocalProfile.MaximumRunRewardReceipts
                && history.All(receipt => receipt.Shown),
                "shown run reward history settles at the cap of " + LocalProfile.MaximumRunRewardReceipts + ", the last unshown (the oldest) presented");
        }

        // The unshown pile itself is bounded at twice the cap: runs ended without their popups ever showing cannot grow the
        // history past what the save would still load (ValidateRuns refuses more than twice the cap), so the oldest
        // never-presented receipt is trimmed too — its grant was credited with its run's end, so every payout still lands.
        string unshownFloodPath = Path.Combine(dir, "unshown-flood.xml");
        int floodGold; long floodDust; int floodPacks; string firstReceipt = null;
        using (var profile = new LocalProfile(unshownFloodPath))
        {
            profile.CommitChange(next => 0);
            floodGold = profile.StoredGoldBalance; floodDust = profile.DustBalance; floodPacks = Packs(profile);
            int floodRuns = 2 * LocalProfile.MaximumRunRewardReceipts + 5;
            for (int run = 1; run <= floodRuns; run++)
            {
                EndRun(profile, "MAGE", "HERO_08", 7600 + run, 1, "Lost");
                if (run == 1) firstReceipt = profile.UnshownRunRewards(definition)[0].Id;
            }
            rewardTable.Pay(1, out int oneGold, out int oneDust, out int onePacks);
            Check(profile.UnshownRunRewards(definition).Count == 2 * LocalProfile.MaximumRunRewardReceipts
                && profile.UnshownRunRewards(definition).All(receipt => receipt.Id != firstReceipt)
                && profile.StoredGoldBalance == floodGold + floodRuns * profile.GrindTier.Gold(oneGold)
                && profile.DustBalance == floodDust + floodRuns * profile.GrindTier.Dust(oneDust)
                && Packs(profile) == floodPacks + floodRuns * onePacks,
                "past twice the cap of unshown receipts the oldest is trimmed, and all " + floodRuns + " payouts still land");
        }
        using (var profile = new LocalProfile(unshownFloodPath))
            Check(profile.UnshownRunRewards(definition).Count == 2 * LocalProfile.MaximumRunRewardReceipts
                && Read(unshownFloodPath).Runs[0].RunRewards.Count == 2 * LocalProfile.MaximumRunRewardReceipts,
                "a history capped on unshown receipts still saves and reloads cleanly");

        // The grant is as atomic as the run's end: a commit that fails mid-write pays nothing, and the retry pays once.
        string atomicPath = Path.Combine(dir, "atomic.xml");
        using (var profile = new LocalProfile(atomicPath))
        {
            profile.CommitChange(next => 0);
            RunState state = profile.StartRun(engine, "MAGE", "HERO_08", 5001);
            state = profile.ResolveRunFight(engine, profile.BeginRunFight(engine).Id, RunFightResult.Won);
            while (state.Offer != null) state = profile.ChooseRunReward(engine, 0);
            int goldBefore = profile.StoredGoldBalance; long dustBefore = profile.DustBalance; int packsBefore = Packs(profile);
            Check(profile.UnshownRunRewards(definition).Count == 0 && state.Status == RunStatus.Active && state.BossesDefeated == 1,
                "a mid-run win pays nothing yet");
            string payingFight = profile.BeginRunFight(engine).Id;
            foreach (string fault in new[] { "write", "replace" })
            {
                profile.CommitFailure = step => { if (step == fault) throw new IOException("injected " + fault + " failure"); };
                bool failed = false;
                try { profile.ResolveRunFight(engine, payingFight, RunFightResult.Lost); }
                catch (IOException) { failed = true; }
                finally { profile.CommitFailure = null; }
                Check(failed && profile.RunFightUnderway(definition) && profile.UnshownRunRewards(definition).Count == 0
                    && profile.StoredGoldBalance == goldBefore && profile.DustBalance == dustBefore && Packs(profile) == packsBefore,
                    "a failed " + fault + " during a paying run end grants no reward");
            }
            profile.ResolveRunFight(engine, payingFight, RunFightResult.Lost);
            var receipt = profile.UnshownRunRewards(definition).Single();
            rewardTable.Pay(1, out int rowGold, out int rowDust, out _);
            Check(receipt.Status == "Lost" && profile.StoredGoldBalance == goldBefore + receipt.Gold
                && profile.DustBalance == dustBefore + receipt.Dust && receipt.Gold == profile.GrindTier.Gold(rowGold),
                "the retried loss pays its reward exactly once");
        }

        // A save written before run rewards (#27): its ended runs carry no receipts, nothing is re-granted on load, and the
        // emptied list is not written at all (the byte shape of a pre-#27 save).
        string legacyPath = Path.Combine(dir, "legacy.xml");
        using (var profile = new LocalProfile(legacyPath))
        {
            profile.CommitChange(next => 0);
            EndRun(profile, "MAGE", "HERO_08", 6001, 4, "Lost");
            Check(profile.UnshownRunRewards(definition).Count == 1, "the legacy source save holds one receipt");
        }
        var legacy = Read(legacyPath);
        legacy.Runs[0].RunRewards.Clear();
        Write(legacyPath, legacy);
        Check(!File.ReadAllText(legacyPath).Contains("<RunRewards"), "a save without run rewards writes no receipt element");
        using (var profile = new LocalProfile(legacyPath))
            Check(profile.UnshownRunRewards(definition).Count == 0 && profile.RunOf(definition).Status == RunStatus.Lost,
                "a pre-reward save loads with zero breakage and grants nothing on load");

        // A run saved by another version of its definition cannot be continued; a new run can start.
        string Variant(string name, Action<LocalProfileData> change)
        {
            string file = Path.Combine(dir, name + ".xml");
            var data = Read(path); change(data); Write(file, data); return file;
        }
        string old = Variant("older-definition", data => { data.Runs[0].Run.DefinitionVersion = 99; data.Runs[0].Run.Status = "Active"; data.Runs[0].Run.NextBoss = "shaman-a"; data.Runs[0].Run.LostTo = null; });
        using (var profile = new LocalProfile(old))
        {
            Check(profile.RunOf(definition) == null, "a run saved by another definition version is not continued");
            Check(profile.StartRun(engine, "MAGE", "HERO_08", 21).Status == RunStatus.Active, "a new run replaces it");
        }
        // A corrupted Active run that already defeated every boss of the mode cannot exist (the engine ends a run as Won on
        // its last boss): it is refused rather than continued, so it cannot be retired for a full-clear payout.
        string impossible = Variant("active-full-clear", data => { data.Runs[0].Run.Status = "Active"; data.Runs[0].Run.NextBoss = "shaman-a"; data.Runs[0].Run.LostTo = null; });
        using (var profile = new LocalProfile(impossible))
        {
            Check(profile.RunOf(definition) == null, "an Active run with every boss defeated is not continued");
            Check(profile.StartRun(engine, "MAGE", "HERO_08", 23).Status == RunStatus.Active, "a new run replaces the impossible one");
        }
        Reject(() => new LocalProfile(Variant("fight-on-lost-run", data => data.Runs[0].FightId = "x")).Dispose(), "a fight marker on an ended run is refused at load");
        Reject(() => new LocalProfile(Variant("two-slots", data => data.Runs.Add(data.Runs[0]))).Dispose(), "two slots for one mode are refused at load");
        Reject(() => new LocalProfile(Variant("wins-over-bosses", data => data.Runs[0].Wins[0].Runs = data.Runs[0].Wins[0].Bosses + 1)).Dispose(), "more run wins than boss wins is refused at load");
        Reject(() => new LocalProfile(Variant("card-back-not-owned", data => data.OwnedCardBacks.Remove(119))).Dispose(), "a granted card back missing from the owned ones is refused at load");
        Reject(() => new LocalProfile(Variant("card-back-without-grant", data => data.Runs[0].CardBacks.Clear())).Dispose(), "an owned run card back without its grant is refused at load");
        Reject(() => new LocalProfile(Variant("card-back-without-win", data => data.Runs[0].Wins.ForEach(w => w.Runs = 0))).Dispose(), "a run card back without a won run is refused at load");
        Reject(() => new LocalProfile(Variant("unshown-not-granted", data => data.Runs[0].UnshownCardBacks.Add(5))).Dispose(), "an unshown card back that was never granted is refused at load");
        // Receipts are immutable history, but their shape still has to hold: a hand-edited receipt is refused at load.
        Reject(() => new LocalProfile(Variant("receipt-active", data => data.Runs[0].RunRewards[0].Status = "Active")).Dispose(), "a receipt for an active run is refused at load");
        Reject(() => new LocalProfile(Variant("receipt-zero-bosses", data => data.Runs[0].RunRewards[0].BossesDefeated = 0)).Dispose(), "a boss-less receipt is refused at load");
        Reject(() => new LocalProfile(Variant("receipt-unknown-tier", data => data.Runs[0].RunRewards[0].GrindTier = "turbo")).Dispose(), "a receipt of an unknown pace is refused at load");
        Reject(() => new LocalProfile(Variant("receipt-foreign-mode", data => data.Runs[0].RunRewards[0].Definition = "monster-hunt")).Dispose(), "a receipt of another run mode is refused at load");
        Reject(() => new LocalProfile(Variant("receipt-negative-gold", data => data.Runs[0].RunRewards[0].Gold = -1)).Dispose(), "a receipt with negative gold is refused at load");
        Reject(() => new LocalProfile(Variant("receipt-empty-pack", data => data.Runs[0].RunRewards[0].PackTypes.Add(""))).Dispose(), "a receipt with an empty pack type is refused at load");
        Reject(() => new LocalProfile(Variant("receipt-twice", data => data.Runs[0].RunRewards.Add(data.Runs[0].RunRewards[0]))).Dispose(), "the same receipt id twice is refused at load");
        // The cap's overflow is bounded both ways: past twice the cap of receipts altogether, or over the cap of already
        // shown ones, a history is refused at load.
        LocalRunRewardReceipt Receipt(LocalProfileData data) => new LocalRunRewardReceipt { Id = Guid.NewGuid().ToString("D"),
            Definition = data.Runs[0].Definition, Class = "MAGE", Status = "Lost", BossesDefeated = 1, TableVersion = 1, GrindTier = "standard" };
        Reject(() => new LocalProfile(Variant("receipt-flood", data =>
        {
            var receipts = data.Runs[0].RunRewards;
            while (receipts.Count <= 2 * LocalProfile.MaximumRunRewardReceipts) receipts.Add(Receipt(data));
        })).Dispose(), "a run reward history past twice the cap is refused at load");
        Reject(() => new LocalProfile(Variant("receipt-shown-flood", data =>
        {
            var receipts = data.Runs[0].RunRewards;
            receipts.RemoveAll(receipt => true);
            for (int index = 0; index <= LocalProfile.MaximumRunRewardReceipts; index++) { LocalRunRewardReceipt receipt = Receipt(data); receipt.Shown = true; receipts.Add(receipt); }
        })).Dispose(), "more shown run reward receipts than the cap is refused at load");
        // The table's own bounds: a round past its last row, and a row that overflows the receipt amount cap once a pace
        // scales it, are refused when the table is checked (RunCatalog does it at load in the plugin).
        Reject(() => rewardTable.CheckCoverage(rewardTable.MaxBosses + 1), "a round past the table's last row is refused");
        Reject(() => RunRewardTable.Parse("{\"version\": 1, \"rewards\": [{\"bosses\": 0, \"gold\": 0, \"dust\": 0, \"packs\": 0},"
            + " {\"bosses\": 1, \"gold\": 10000000, \"dust\": 0, \"packs\": 0}]}").CheckPayoutBounds(GrindTiers.All, LocalProfile.MaximumRunRewardAmount),
            "a row that overflows the receipt cap at a pace is refused");
    }
}
