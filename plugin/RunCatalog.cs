using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

// Plugin-only. The run modes this build ships: data/runs/*.json, embedded as SoloStone.Runs.<id>-v<n>.json and parsed with
// the strict EmbeddedJson parser once, on first use. A definition that fails to parse fails loudly: it is shipped data.
internal static class RunCatalog
{
    private const string Prefix = "SoloStone.Runs.";
    private static readonly Lazy<IReadOnlyList<RunDefinition>> all = new Lazy<IReadOnlyList<RunDefinition>>(Load);

    internal static IReadOnlyList<RunDefinition> All => all.Value;

    // The run mode whose client scenario this is (Dungeon Run: 2663), or null.
    internal static RunDefinition ForScenario(int scenario) =>
        scenario == 0 ? null : All.FirstOrDefault(definition => definition.Client.Scenario == scenario);

    private static IReadOnlyList<RunDefinition> Load()
    {
        if (NpcWorldJson.Parser == null) NpcWorldJson.Parser = EmbeddedJson.Parse;
        var assembly = Assembly.GetExecutingAssembly();
        var definitions = new List<RunDefinition>();
        var saveKeys = new HashSet<int>();
        foreach (string name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal))
        {
            using (Stream stream = assembly.GetManifestResourceStream(name))
            using (var reader = new StreamReader(stream))
            {
                RunDefinition definition = RunDefinition.Parse(reader.ReadToEnd());
                if (definition.ResourceName != name) throw new InvalidDataException(name + " holds " + definition.ResourceName);
                if (definitions.Any(d => d.Client.Scenario == definition.Client.Scenario))
                    throw new InvalidDataException(name + ": scenario " + definition.Client.Scenario + " belongs to two run modes");
                foreach (int key in new[] { definition.Client.ServerKey, definition.Client.ClientKey })
                    if (!saveKeys.Add(key)) throw new InvalidDataException(name + ": duplicate run save key " + key);
                definitions.Add(definition);
            }
        }
        // The reward table loads with the definitions it pays (#27): every shipped round has a row, and no row — paid under
        // any pace a save can carry — exceeds the receipt amount cap a paid receipt must fit (LocalProfile's validation).
        RunRewardTable rewards = RunRewardTable.Rewards();
        rewards.CheckPayoutBounds(GrindTiers.All, LocalProfile.MaximumRunRewardAmount);
        foreach (RunDefinition definition in definitions)
            rewards.CheckCoverage(definition.Rounds.Count);
        return definitions;
    }
}
