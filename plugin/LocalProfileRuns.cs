using System;
using System.Collections.Generic;
using System.Linq;

// A boss fight under way: its id (settled with ResolveRunFight) and what to stage.
public sealed class LocalRunFight
{
    public string Id;
    public RunEncounter Encounter;
}

// Run modes on the save (plugin/Runs drives the rules; LocalProfile.cs stores LocalRunSlot). Each operation is one commit:
// the run, the fight marker, the class tallies and the run's end-of-run reward move together or not at all; run fights
// never touch the match ledger, XP, ladder, quests or achievements. Plugin-only half, like LocalProfileNpcWorld.cs: the
// test projects that link LocalProfile.cs do not compile plugin/Runs.
public sealed partial class LocalProfile
{

    // The stored run of this mode, when it belongs to this definition (same version, every boss and the class still in
    // it); else null. A run saved by an older definition cannot be continued.
    internal RunState RunOf(RunDefinition definition)
    {
        var slot = data.Runs?.FirstOrDefault(s => s.Definition == definition.Id);
        return slot?.Run == null ? null : Usable(definition, slot.Run);
    }

    internal bool RunFightUnderway(RunDefinition definition) => data.Runs?.Any(s => s.Definition == definition.Id && s.FightId != null) == true;

    internal IReadOnlyList<LocalRunClassWins> RunWins(RunDefinition definition) =>
        (data.Runs?.FirstOrDefault(s => s.Definition == definition.Id)?.Wins ?? new List<LocalRunClassWins>())
            .Select(w => new LocalRunClassWins { Class = w.Class, Bosses = w.Bosses, Runs = w.Runs }).ToList();

    // A new run. Refused while a ladder match or a run fight is pending, or while this mode's run is still active.
    internal RunState StartRun(RunEngine engine, string cls, string hero, long seed) => CommitChange(next =>
    {
        RequireIdle(next);
        LocalRunSlot slot = Slot(next, engine.Definition.Id, true);
        RunState current = slot.Run == null ? null : Usable(engine.Definition, slot.Run);
        if (current != null && current.Status == RunStatus.Active) throw new InvalidOperationException("A run of " + engine.Definition.Id + " is already active.");
        RunState state = engine.Start(cls, hero, seed);
        slot.Run = ToRecord(state);
        return state;
    });

    // Marks the next boss fight as under way and returns what to stage; the match's result goes to ResolveRunFight.
    internal LocalRunFight BeginRunFight(RunEngine engine) => CommitChange(next =>
    {
        RequireIdle(next);
        LocalRunSlot slot = Slot(next, engine.Definition.Id, false);
        RunState state = slot?.Run == null ? null : Usable(engine.Definition, slot.Run);
        if (state == null) throw new InvalidOperationException("No run of " + engine.Definition.Id + " to continue.");
        RunEncounter encounter = engine.NextEncounter(state);
        slot.FightId = Guid.NewGuid().ToString();
        return new LocalRunFight { Id = slot.FightId, Encounter = encounter };
    });

    // A staging failure rolls back only the marker created by that start.
    internal void CancelRunFight(RunDefinition definition, string fightId) => CommitChange(next =>
    {
        var slot = Slot(next, definition.Id, false);
        if (slot != null && slot.FightId == fightId) slot.FightId = null;
        return 0;
    });

    // The fight's result: the run moves on (or ends), the marker clears and a win counts for the run's class. A won run
    // that completes the mode's every-class set grants its card backs (owned at once, presented later in the client). A run
    // that ends here with at least one boss defeated pays its end-of-run reward in this same commit.
    internal RunState ResolveRunFight(RunEngine engine, string fightId, RunFightResult result, IReadOnlyList<string> deckAdditions = null) => CommitChange(next =>
    {
        LocalRunSlot slot = Slot(next, engine.Definition.Id, false);
        if (slot == null || slot.FightId == null || slot.FightId != fightId) throw new InvalidOperationException("No matching run fight.");
        RunState state = Usable(engine.Definition, slot.Run) ?? throw new InvalidOperationException("The run under way no longer fits its definition.");
        engine.ResolveFight(state, result, deckAdditions);
        if (result == RunFightResult.Won)
        {
            LocalRunClassWins wins = slot.Wins.FirstOrDefault(w => w.Class == state.Class);
            if (wins == null) slot.Wins.Add(wins = new LocalRunClassWins { Class = state.Class });
            wins.Bosses++;
            if (state.Status == RunStatus.Won) wins.Runs++;
            if (state.Status == RunStatus.Won)
                foreach (int back in engine.Definition.EarnedCardBacks(cls => slot.Wins.FirstOrDefault(w => w.Class == cls)?.Runs ?? 0))
                    if (!slot.CardBacks.Contains(back))
                    {
                        slot.CardBacks.Add(back);
                        slot.UnshownCardBacks.Add(back);
                        if (!next.OwnedCardBacks.Contains(back)) next.OwnedCardBacks.Add(back);
                    }
        }
        slot.FightId = null;
        slot.Run = ToRecord(state);
        if (state.Status != RunStatus.Active) PayRunReward(next, slot, state, engine.Definition);
        return state;
    });

    internal RunState ChooseRunReward(RunEngine engine, int index) => ChangeRun(engine, state => engine.Choose(state, index));
    internal RunState RetireRun(RunEngine engine) => ChangeRun(engine, engine.Retire, true);
    internal RunState MarkRunEndSeen(RunEngine engine) => ChangeRun(engine, engine.MarkRunEndSeen);

    // Card backs the mode granted that the client has not presented yet.
    internal IReadOnlyList<int> UnshownRunCardBacks(RunDefinition definition) =>
        data.Runs?.FirstOrDefault(s => s.Definition == definition.Id)?.UnshownCardBacks.ToList() ?? new List<int>();

    internal void MarkRunCardBacksShown(RunDefinition definition, IEnumerable<int> shownBacks) => CommitChange(next =>
    {
        LocalRunSlot slot = Slot(next, definition.Id, false);
        var shown = new HashSet<int>(shownBacks ?? Enumerable.Empty<int>());
        slot?.UnshownCardBacks.RemoveAll(back => shown.Contains(back));
        return 0;
    });

    // Run rewards the mode paid that the client has not presented yet (#27), oldest first. The grant already happened with
    // the run's end; a receipt that survives a reload (the game closed before its popup) is presented on the next launch.
    internal IReadOnlyList<LocalRunRewardReceipt> UnshownRunRewards(RunDefinition definition) =>
        (data.Runs?.FirstOrDefault(s => s.Definition == definition.Id)?.RunRewards ?? new List<LocalRunRewardReceipt>())
            .Where(receipt => receipt != null && !receipt.Shown).Select(Copy).ToList();

    // Presentation bookkeeping only: flipping Shown never grants or credits anything again. Exactly the receipts this
    // batch presented flip (a receipt added while a popup was up stays unshown for its own), and the history cap trims
    // shown receipts, oldest first — never one still waiting for its popup.
    internal void MarkRunRewardsShown(RunDefinition definition, IEnumerable<string> shownIds) => CommitChange(next =>
    {
        LocalRunSlot slot = Slot(next, definition.Id, false);
        var shown = new HashSet<string>(shownIds ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        foreach (var receipt in slot?.RunRewards ?? new List<LocalRunRewardReceipt>())
            if (receipt != null && shown.Contains(receipt.Id)) receipt.Shown = true;
        TrimRunRewardReceipts(slot);
        return 0;
    });

    // #27: what a finished run paid, in the same commit as the run's own end. The table row is the run's bosses defeated,
    // the profile's grind tier of the day scales gold and dust (DraftRules' Arena convention), and the packs come from the
    // standard reward pack selection (the same missing-copy weighting as a great-win or Arena pack, drawn from the receipt
    // id and the run's seed). The receipt stores the paid amounts, so neither a retuned table nor a later pace change can
    // rewrite it; a boss-less run pays nothing and stores nothing (start-and-retire cannot farm the mode).
    private static void PayRunReward(LocalProfileData next, LocalRunSlot slot, RunState state, RunDefinition definition)
    {
        if (state.BossesDefeated <= 0) return;
        RunRewardTable table = RunRewardTable.Rewards();
        table.Pay(state.BossesDefeated, out int gold, out int dust, out int packs);
        GrindTier tier = GrindTiers.Find(next.GrindTier);
        string id = Guid.NewGuid().ToString("D");
        var receipt = new LocalRunRewardReceipt {
            Id = id, Definition = definition.Id, Class = state.Class, Status = state.Status.ToString(),
            BossesDefeated = state.BossesDefeated, TableVersion = table.Version, GrindTier = tier.Id,
            Gold = tier.Gold(gold), Dust = tier.Dust(dust),
            PackTypes = Enumerable.Repeat(RewardPackSet(next, new LocalMatchRecord { Id = id, Seed = unchecked((int)state.Seed) }), packs).ToList() };
        next.GoldBalance = checked(next.GoldBalance + receipt.Gold);
        next.DustBalance = checked(next.DustBalance + receipt.Dust);
        foreach (string pack in receipt.PackTypes) AddPacks(next, pack, 1);
        slot.RunRewards.Add(receipt);
        TrimRunRewardReceipts(slot);
    }

    // The history cap (Arena audit receipts: enough to present and audit, never an unbounded save) trims oldest-first and
    // only receipts the client has presented: an unshown one waits for its popup even past the cap (a save may hold the cap
    // of shown receipts plus the cap again waiting), and the trim runs again as receipts are marked shown. Unshown ones can
    // still pile up past the cap itself (runs ended without their popup ever showing); at twice the cap the save would no
    // longer load (ValidateRuns refuses it), so the oldest never-presented one is trimmed there too — its gold, dust and
    // packs were credited with the run's end, so only its audit record is dropped, never a grant.
    private static void TrimRunRewardReceipts(LocalRunSlot slot)
    {
        var receipts = slot?.RunRewards;
        if (receipts == null) return;
        for (int index = 0; index < receipts.Count && receipts.Count > MaximumRunRewardReceipts; index++)
            if (receipts[index].Shown) { receipts.RemoveAt(index); index--; }
        for (int index = 0; index < receipts.Count && receipts.Count > 2 * MaximumRunRewardReceipts; index++)
            if (!receipts[index].Shown) { receipts.RemoveAt(index); index--; }
    }

    internal IReadOnlyList<LocalRunFlag> RunClientFlags(RunDefinition definition) =>
        (data.Runs?.FirstOrDefault(s => s.Definition == definition.Id)?.ClientFlags ?? new List<LocalRunFlag>())
            .Select(f => new LocalRunFlag { Subkey = f.Subkey, Values = f.Values.ToList() }).ToList();

    // Keeps what the client wrote for the mode (voice lines and tutorials it has shown); an empty list removes the flag.
    internal void SetRunClientFlag(RunDefinition definition, int subkey, IList<long> values) => CommitChange(next =>
    {
        if (subkey <= 0 || values == null || values.Count > 512) throw new ArgumentException("Invalid run client flag.");
        LocalRunSlot slot = Slot(next, definition.Id, true);
        slot.ClientFlags.RemoveAll(f => f.Subkey == subkey);
        if (values.Count > 0) slot.ClientFlags.Add(new LocalRunFlag { Subkey = subkey, Values = values.ToList() });
        slot.ClientFlags.Sort((a, b) => a.Subkey.CompareTo(b.Subkey));
        return 0;
    });

    private RunState ChangeRun(RunEngine engine, Action<RunState> change, bool payEndReward = false) => CommitChange(next =>
    {
        LocalRunSlot slot = Slot(next, engine.Definition.Id, false);
        if (slot?.FightId != null) throw new InvalidOperationException("A run fight is under way.");
        RunState state = slot?.Run == null ? null : Usable(engine.Definition, slot.Run);
        if (state == null) throw new InvalidOperationException("No run of " + engine.Definition.Id + ".");
        change(state);
        slot.Run = ToRecord(state);
        if (payEndReward && state.Status != RunStatus.Active) PayRunReward(next, slot, state, engine.Definition);
        return state;
    });

    private static void RequireIdle(LocalProfileData profile)
    {
        if (profile.Pending != null) throw new InvalidOperationException("A local match is already pending.");
        if (RunFightUnderway(profile)) throw new InvalidOperationException("A run fight is under way.");
    }

    private static LocalRunSlot Slot(LocalProfileData profile, string definition, bool create)
    {
        LocalRunSlot slot = profile.Runs.FirstOrDefault(s => s.Definition == definition);
        if (slot == null && create) profile.Runs.Add(slot = new LocalRunSlot { Definition = definition });
        return slot;
    }

    private static RunState Usable(RunDefinition definition, LocalRunRecord run)
    {
        if (run.DefinitionVersion != definition.Version || definition.ClassStart(run.Class) == null) return null;
        if (run.BossesFought.Concat(run.Defeated).Concat(new[] { run.NextBoss, run.LostTo }).Any(id => id != null && definition.Boss(id) == null)) return null;
        try
        {
            RunState state = ToState(definition.Id, run);
            // An Active run that already defeated every boss of the mode cannot exist (the engine ends the run as Won on
            // the last boss): a corrupted save like that is not continued, so it cannot be retired for a full-clear payout.
            if (state.Status == RunStatus.Active && state.BossesDefeated >= definition.Rounds.Count) return null;
            return state;
        }
        catch (ArgumentException) { return null; }
    }

    private static RunState ToState(string definition, LocalRunRecord run) => new RunState {
        Definition = definition, DefinitionVersion = run.DefinitionVersion, Class = run.Class, Hero = run.Hero, Seed = run.Seed,
        Step = run.Step, Status = (RunStatus)Enum.Parse(typeof(RunStatus), run.Status), Deck = run.Deck.ToList(),
        Passives = run.Passives.ToList(), BossesFought = run.BossesFought.ToList(), Defeated = run.Defeated.ToList(), BossesDefeated = run.BossesDefeated,
        NextBoss = run.NextBoss, LostTo = run.LostTo,
        PendingRewards = run.PendingRewards.Select(kind => (RunRewardKind)Enum.Parse(typeof(RunRewardKind), kind)).ToList(),
        Offer = run.Offer == null ? null : new RunOffer {
            Kind = (RunRewardKind)Enum.Parse(typeof(RunRewardKind), run.Offer.Kind),
            Options = run.Offer.Options.Select(o => new RunOption { Title = o.Title, Cards = o.Cards.ToList() }).ToList() },
        RunEndSeen = run.RunEndSeen,
    };

    private static LocalRunRecord ToRecord(RunState state) => new LocalRunRecord {
        DefinitionVersion = state.DefinitionVersion, Class = state.Class, Hero = state.Hero, Seed = state.Seed, Step = state.Step,
        Status = state.Status.ToString(), Deck = state.Deck.ToList(), Passives = state.Passives.ToList(),
        BossesFought = state.BossesFought.ToList(), Defeated = state.Defeated.ToList(), BossesDefeated = state.BossesDefeated, NextBoss = state.NextBoss, LostTo = state.LostTo,
        PendingRewards = state.PendingRewards.Select(kind => kind.ToString()).ToList(),
        Offer = state.Offer == null ? null : new LocalRunOffer { Kind = state.Offer.Kind.ToString(),
            Options = state.Offer.Options.Select(o => new LocalRunOption { Title = o.Title, Cards = o.Cards.ToList() }).ToList() },
        RunEndSeen = state.RunEndSeen,
    };
}
