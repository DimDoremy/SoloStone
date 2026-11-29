using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// Arena (#6). Opponents of a run: an NPC plays a deck that was drafted by the same offer rules the player drafted under
// (data/npc/arena-decks-v1.json, made by the draft bot with fixed seeds). Pure and deterministic per
// (run seed, match index, record, the run's earlier opponents). Inputs are the run's record and its own opponent history only:
// never the player's deck, hand, collection or ladder state (no counter-picking, no rigging of the result).
public sealed class ArenaRequest
{
    public long RunSeed { get; }
    public int MatchIndex { get; }                       // matches already played in this run (ties included)
    public int Wins { get; }
    public int Losses { get; }
    public IReadOnlyList<string> UsedDeckIds { get; }    // this run's earlier opponent decks
    public IReadOnlyList<string> UsedNpcIds { get; }     // this run's earlier opponents
    // The save's NPC difficulty when the match starts (#305); null or Hard = the Arena queue as it was, unchanged.
    public NpcDifficultyLevel Difficulty { get; }
    public ArenaRequest(long runSeed, int matchIndex, int wins, int losses, IEnumerable<string> usedDeckIds, IEnumerable<string> usedNpcIds,
        NpcDifficultyLevel difficulty = null)
    {
        RunSeed = runSeed; MatchIndex = matchIndex; Wins = wins; Losses = losses;
        UsedDeckIds = GoldenData.Copy(usedDeckIds ?? new string[0]); UsedNpcIds = GoldenData.Copy(usedNpcIds ?? new string[0]);
        Difficulty = difficulty;
    }
    internal bool Shifted => Difficulty != null && !Difficulty.IsHard;
}

// Arena deck catalog: data/npc/arena-decks-v1.json. Deck rows have the same shape as decks-v1.json (cards as {id, count}, counts
// are not limited: a draft has no copy limit), every deck has admission "arena" so no ladder, Casual or inference pool ever sees
// it, plus the draft's provenance: rulesVersion, seed, skill and quality (the drafter's mean pick score).
public sealed class ArenaDeckCatalog
{
    public const string ResourceName = "SoloStone.Npc.arena-decks-v1.json";
    public const string Admission = "arena";
    public const int BucketCount = 5;
    public NpcDeckLibrary Library { get; }
    public IReadOnlyDictionary<string, double> Quality { get; }
    // Decks by quality, lowest first, in BucketCount near-equal buckets (ties by id): bucket 0 = weakest drafts.
    public IReadOnlyList<IReadOnlyList<NpcDeckEntry>> Buckets { get; }

    public ArenaDeckCatalog(NpcDeckLibrary library, IDictionary<string, double> quality)
    {
        Library = library ?? throw new ArgumentNullException(nameof(library));
        if (library.Decks.Count < BucketCount) throw new InvalidDataException("The Arena deck catalog is too small.");
        Quality = new Dictionary<string, double>(quality ?? throw new ArgumentNullException(nameof(quality)), StringComparer.Ordinal);
        foreach (var deck in library.Decks)
        {
            if (deck.Admission != Admission) throw new InvalidDataException("Arena deck must have admission \"arena\": " + deck.Id);
            if (!deck.Id.StartsWith("npc-arena-", StringComparison.Ordinal)) throw new InvalidDataException("Arena deck id must start with npc-arena-: " + deck.Id);
            if (deck.Cards.Sum(card => card.Count) != 30 || deck.Cards.Any(card => card.Count < 1)) throw new InvalidDataException("Arena deck must have 30 cards: " + deck.Id);
            if (!Quality.ContainsKey(deck.Id) || double.IsNaN(Quality[deck.Id]) || double.IsInfinity(Quality[deck.Id]))
                throw new InvalidDataException("Arena deck has no quality score: " + deck.Id);
        }
        var ordered = library.Decks.OrderBy(deck => Quality[deck.Id]).ThenBy(deck => deck.Id, StringComparer.Ordinal).ToList();
        var buckets = new List<IReadOnlyList<NpcDeckEntry>>();
        for (int b = 0; b < BucketCount; b++)
            buckets.Add(ordered.Skip(ordered.Count * b / BucketCount).Take(ordered.Count * (b + 1) / BucketCount - ordered.Count * b / BucketCount).ToArray());
        Buckets = buckets;
    }

    public IReadOnlyList<NpcDeckEntry> Decks => Library.Decks;
    public int BucketOf(string deckId)
    {
        for (int b = 0; b < Buckets.Count; b++) if (Buckets[b].Any(deck => deck.Id == deckId)) return b;
        return -1;
    }

    public static ArenaDeckCatalog Parse(string json) => Load(NpcWorldJson.Parse(json));
    public static ArenaDeckCatalog Load(object root)
    {
        var library = NpcDeckLibrary.Load(root);
        var quality = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (object value in NpcWorldJson.List(NpcWorldJson.Object(root), "decks"))
        {
            var row = NpcWorldJson.Object(value);
            quality[NpcWorldJson.Text(row, "id")] = NpcWorldJson.Number(row, "quality");
        }
        return new ArenaDeckCatalog(library, quality);
    }

    // The library plus these decks, one lookup for plans and LocalDecks.Get (served only while an encounter references them).
    // Ladder generation, matchmakers and deck inference read admitted decks only, so these change no pool. An id that collides
    // with an existing deck is left out (never replaces it).
    public NpcDeckLibrary MergeInto(NpcDeckLibrary other)
    {
        if (other == null) throw new ArgumentNullException(nameof(other));
        return new NpcDeckLibrary(other.Schema, other.LibraryVersion, other.ActiveMeta,
            other.Decks.Concat(Library.Decks.Where(d => other.Find(d.Id) == null)));
    }

    // The catalog restricted to the decks keep accepts; null when too few remain (the caller then plays no Arena matches).
    public ArenaDeckCatalog Keep(Func<NpcDeckEntry, bool> keep)
    {
        var decks = Library.Decks.Where(keep).ToList();
        var kept = new HashSet<string>(decks.Select(d => d.Id), StringComparer.Ordinal);
        return new ArenaDeckCatalog(new NpcDeckLibrary(Library.Schema, Library.LibraryVersion, Library.ActiveMeta, decks),
            Quality.Where(pair => kept.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
    }
}

public sealed class ArenaQueueRules
{
    // Target quality bucket of a run record: the middle bucket at 0-0, one half bucket up per net win, down per net loss.
    // The spread narrows with the wins (BucketSigma at 0 wins, BucketSigmaPerWin less per win, never below BucketSigmaMin), so
    // a deep run meets the strongest drafts: at 10+ wins about nine decks in ten come from the top bucket.
    public double MiddleBucket { get; set; } = 2;
    public double BucketPerNetWin { get; set; } = 0.5;
    public double BucketSigma { get; set; } = 0.9;
    public double BucketSigmaPerWin { get; set; } = 0.04;
    public double BucketSigmaMin { get; set; } = 0.5;
    public double BucketSigmaFor(int wins) => Math.Max(BucketSigmaMin, BucketSigma - Math.Max(0, wins) * BucketSigmaPerWin);
    // NPCs: the Casual opponent skill scale (an NPC plays at its own rating's tier). Arena has no rating of its own: the field
    // is centred on NpcTargetRating at 0 wins, climbs NpcRatingPerWin per win of the run and drops NpcRatingPerLoss per loss.
    // Each NPC's weight is divided by how many NPCs share its rating (NpcDensityWindow either side), so the field follows the
    // target, not the shape of the population (which thins out above 1700): 0 wins meets mostly Casual to Skilled pilots,
    // 5 wins Skilled to Master, and 10+ wins mostly Master and Elite with a few Experts and almost nobody below.
    public double NpcTargetRating { get; set; } = 1250;
    public double NpcRatingPerWin { get; set; } = 45;
    public double NpcRatingPerLoss { get; set; } = 25;
    public double NpcTargetFor(int wins, int losses = 0) =>
        NpcTargetRating + Math.Max(0, wins) * NpcRatingPerWin - Math.Max(0, losses) * NpcRatingPerLoss;
    public double NpcDensityWindow { get; set; } = 50;
    // NPC difficulty (#305). Hard is the queue above, untouched. Easy and Medium meet the field of a lower rating (the level's
    // ShiftRating, as in Casual), draw from weaker drafts (the bucket centre moves down by these many buckets) and play with the
    // level's boost at the ladder position of the Hard target, so the boost fades as the run's wins climb. Winning runs still
    // meet stronger opponents on every level.
    public double EasyBucketShift { get; set; } = 1.0;
    public double MediumBucketShift { get; set; } = 0.5;
    public double BucketShiftFor(NpcDifficultyLevel level) =>
        level == null || level.IsHard ? 0 : level.Id == NpcDifficulties.EasyId ? EasyBucketShift : MediumBucketShift;
    // The field's spread narrows with the wins like the deck spread: NpcSigma at 0 wins, NpcSigmaPerWin less per win, never
    // below NpcSigmaMin, so a deep run rarely meets a weak pilot.
    public double NpcSigma { get; set; } = 150;
    public double NpcSigmaPerWin { get; set; } = 5;
    public double NpcSigmaMin { get; set; } = 100;
    public double NpcSigmaFor(int wins) => Math.Max(NpcSigmaMin, NpcSigma - Math.Max(0, wins) * NpcSigmaPerWin);
    public double NotableWeight { get; set; } = 1.5;
    public static ArenaQueueRules Default => new ArenaQueueRules();
}

public sealed class ArenaMatchmaker
{
    private const long ArenaTag = 0x41524e41;   // "ARNA"
    private const long SkinTag = 0x41534b4e;    // "ASKN"
    private const int StreamBucket = 1, StreamDeck = 2, StreamNpc = 3, StreamMatch = 4;
    public NpcWorld World { get; }
    public ArenaDeckCatalog Catalog { get; }
    public ArenaQueueRules Rules { get; }
    private readonly NpcProfileBuilder buildProfile;

    public ArenaMatchmaker(NpcWorld world, ArenaDeckCatalog catalog, ArenaQueueRules rules = null, NpcProfileBuilder profileBuilder = null)
    {
        World = world ?? throw new ArgumentNullException(nameof(world));
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Rules = rules ?? ArenaQueueRules.Default;
        buildProfile = profileBuilder ?? NpcEncounterProfiles.Build;
    }

    // Weight of each quality bucket for a record (before the used-deck filter).
    public double[] BucketWeights(int wins, int losses, NpcDifficultyLevel difficulty = null)
    {
        // The difficulty shift applies after the top clamp, so Easy and Medium stay below Hard even deep in a winning run.
        double centre = Math.Max(0, Math.Min(ArenaDeckCatalog.BucketCount - 1, Rules.MiddleBucket + (wins - losses) * Rules.BucketPerNetWin)
            - Rules.BucketShiftFor(difficulty));
        var weights = new double[ArenaDeckCatalog.BucketCount];
        for (int b = 0; b < weights.Length; b++)
        {
            double z = (b - centre) / Rules.BucketSigmaFor(wins);
            weights[b] = Math.Exp(-0.5 * z * z);
        }
        return weights;
    }

    public NpcEncounter Next(ArenaRequest request) => Choose(request);

    // For each candidate, how many candidates (itself included) are within NpcDensityWindow of its rating. Sorted ratings and
    // two pointers: linear after the sort, so a large world stays cheap.
    private double[] Density(IReadOnlyList<NpcIdentity> npcs)
    {
        var order = Enumerable.Range(0, npcs.Count).OrderBy(i => npcs[i].HomeRating).ToArray();
        var density = new double[npcs.Count];
        int lo = 0, hi = 0;
        foreach (int i in order)
        {
            double r = npcs[i].HomeRating;
            while (npcs[order[lo]].HomeRating < r - Rules.NpcDensityWindow) lo++;
            while (hi < order.Length && npcs[order[hi]].HomeRating <= r + Rules.NpcDensityWindow) hi++;
            density[i] = Math.Max(1, hi - lo);
        }
        return density;
    }

    public NpcEncounter Choose(ArenaRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (request.MatchIndex < 0 || request.Wins < 0 || request.Losses < 0) throw new ArgumentException("Invalid Arena request.");
        int seed = StableSeed.Derive(request.RunSeed, ArenaTag, request.MatchIndex);
        var usedDecks = new HashSet<string>(request.UsedDeckIds, StringComparer.Ordinal);
        var usedNpcs = new HashSet<string>(request.UsedNpcIds, StringComparer.Ordinal);

        var free = Catalog.Buckets.Select(bucket => bucket.Where(candidate => !usedDecks.Contains(candidate.Id)).ToArray()).ToArray();
        var weights = BucketWeights(request.Wins, request.Losses, request.Difficulty);
        for (int b = 0; b < weights.Length; b++) if (free[b].Length == 0) weights[b] = 0;
        if (weights.All(w => w <= 0))
        {
            // Every deck was met (not reachable in one run): repeat rather than refuse.
            free = Catalog.Buckets.Select(bucket => bucket.ToArray()).ToArray();
            weights = BucketWeights(request.Wins, request.Losses, request.Difficulty);
        }
        int bucketIndex = new MatchRng(seed, StreamBucket).Pick(weights);
        var deck = free[bucketIndex][new MatchRng(seed, StreamDeck).Pick(Enumerable.Repeat(1.0, free[bucketIndex].Length).ToArray())];

        var npcs = World.All.Where(npc => !usedNpcs.Contains(npc.Id)).ToList();
        if (npcs.Count == 0) npcs = World.All.ToList();
        if (npcs.Count == 0) throw new InvalidOperationException("The NPC world has no Arena opponent.");
        double hardTarget = Rules.NpcTargetFor(request.Wins, request.Losses);
        double npcTarget = request.Shifted ? hardTarget - request.Difficulty.ShiftRating : hardTarget;
        var density = Density(npcs);
        double sigma = Rules.NpcSigmaFor(request.Wins);
        var npcWeights = npcs.Select((npc, i) =>
        {
            double z = (npc.HomeRating - npcTarget) / sigma;
            return Math.Exp(-0.5 * z * z) * (npc.Notable ? Rules.NotableWeight : 1) / density[i];
        }).ToArray();
        var chosen = npcs[new MatchRng(seed, StreamNpc).Pick(npcWeights)];

        var skill = chosen.SkillId != null ? World.Catalogs.Skills.Find(chosen.SkillId)
            : NpcPopulationRules.SkillFor(World.Catalogs.Skills, chosen.HomeRating);
        var personality = World.Catalogs.Personalities.Find(chosen.PersonalityId);
        if (skill == null || personality == null)
            throw new InvalidOperationException("NPC " + chosen.Id + " references an unknown skill or personality.");
        var profile = BuildArenaProfile(chosen, deck, personality, skill);
        int matchSeed = StableSeed.Derive(seed, StreamMatch) & int.MaxValue;
        var encounter = new NpcEncounter(chosen, deck, skill, personality, profile, chosen.HomeRating, matchSeed, "arena");
        // Drafted decks have no Core step: Easy/Medium shape only the NPC's play (NpcDifficultyShaper.Shape returns Hard untouched).
        int position = request.Shifted ? request.Difficulty.RatingPosition(hardTarget) : 0;
        return NpcDifficultyShaper.Shape(encounter, request.Difficulty, position, World, BuildArenaProfile);
    }

    private static int Hash(string text)
    {
        unchecked { uint h = 2166136261; foreach (char c in text) h = (h ^ c) * 16777619; return (int)h; }
    }

    // Skinned NPCs only have hero skins pre-generated for their ladder pool's 1-2 classes (NpcPopulation), so an off-class
    // Arena draft would otherwise fall back to the base hero. Deterministically pick a curated skin for (npc, hero) here
    // without touching NpcPopulation or any ladder world golden.
    private NpcProfile BuildArenaProfile(NpcIdentity npc, NpcDeckEntry deck, PersonalityArchetype personality, SkillProfile skill)
    {
        var profile = buildProfile(npc, deck, personality, skill);
        if (profile == null || !string.IsNullOrEmpty(profile.HeroSkin) || string.IsNullOrEmpty(deck.Hero)
            || npc.HeroSkins.ContainsKey(deck.Hero) || !npc.HeroSkins.Values.Any(s => !string.IsNullOrEmpty(s)))
            return profile;
        var cosmetics = World.Catalogs.Cosmetics;
        IReadOnlyList<string> options;
        if (cosmetics?.HeroSkinsByHero == null || !cosmetics.HeroSkinsByHero.TryGetValue(deck.Hero, out options) || options == null || options.Count == 0)
            return profile;
        int skinSeed = StableSeed.Derive(World.WorldSeed, SkinTag, Hash(npc.Id ?? ""), Hash(deck.Hero));
        string skin = options[StableSeed.Index(skinSeed, options.Count)];
        string power = null;
        if (cosmetics.HeroSkinPowers != null) cosmetics.HeroSkinPowers.TryGetValue(skin, out power);
        return new NpcProfile(profile.Id, profile.Version, profile.DisplayName, profile.DeckId, skin,
            profile.CardBack, profile.Personality, profile.Budget, profile.PlanId, power, profile.Fixes);
    }
}
