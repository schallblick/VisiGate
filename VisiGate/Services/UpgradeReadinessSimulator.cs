using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Pure FFXIV average item-level calculator and "what-if" upgrade path simulator.
/// Mirrors FFXIV's official 12-slot average iLvl calculation (2H weapons count for both
/// MainHand and OffHand when OffHand is empty).
/// </summary>
public static class UpgradeReadinessSimulator
{
    public static int ComputeAverageItemLevel(IReadOnlyDictionary<string, uint> equippedSlotItemLevels, bool weaponIsTwoHanded)
    {
        if (equippedSlotItemLevels.Count == 0)
            return 0;

        uint sum = 0;
        foreach (var (slot, ilvl) in equippedSlotItemLevels)
        {
            if (slot.Equals("OffHand", StringComparison.OrdinalIgnoreCase) && weaponIsTwoHanded)
                continue;

            sum += ilvl;
        }

        // In FFXIV, a 2-handed weapon counts twice (MainHand + OffHand) out of 12 total slots
        if (weaponIsTwoHanded && equippedSlotItemLevels.TryGetValue("Weapon", out var weaponIlvl))
            sum += weaponIlvl;

        return (int)(sum / 12u);
    }

    public static UpgradePathSimulation? SimulateToReachItemLevel(
        IReadOnlyDictionary<string, uint> currentSlotItemLevels,
        bool weaponIsTwoHanded,
        int targetItemLevel,
        VisiBiSUpgradeSnapshot? visiBiSSnapshot)
    {
        var currentAvg = ComputeAverageItemLevel(currentSlotItemLevels, weaponIsTwoHanded);
        if (targetItemLevel <= 0 || currentAvg >= targetItemLevel)
            return null;

        if (visiBiSSnapshot == null || visiBiSSnapshot.Upgrades.Count == 0)
            return null;

        // Apply highest-impact non-relic upgrades first; only fall back to long-term Relics if still short
        var orderedCandidates = visiBiSSnapshot.Upgrades
            .Where(u => u.BisItemLevel > u.CurrentItemLevel)
            .OrderBy(u => u.IsLongTermRelic ? 1 : 0)
            .ThenByDescending(u => EffectiveSlotGain(u, weaponIsTwoHanded))
            .ThenBy(u => u.Rank)
            .ToList();

        var simulatedSlots = new Dictionary<string, uint>(currentSlotItemLevels, StringComparer.OrdinalIgnoreCase);
        var chosen = new List<VisiBiSUpgradeCandidate>();
        var projected = currentAvg;

        foreach (var candidate in orderedCandidates)
        {
            if (projected >= targetItemLevel)
                break;

            var existing = simulatedSlots.GetValueOrDefault(candidate.Slot);
            if (candidate.BisItemLevel <= existing)
                continue;

            simulatedSlots[candidate.Slot] = candidate.BisItemLevel;
            chosen.Add(candidate);
            projected = ComputeAverageItemLevel(simulatedSlots, weaponIsTwoHanded);
        }

        if (chosen.Count == 0)
            return null;

        var reached = projected >= targetItemLevel;
        var names = string.Join(", ", chosen.Take(3).Select(c => $"{c.Slot} (+{c.ItemLevelDelta} iLvl)"));
        if (chosen.Count > 3)
            names += $", +{chosen.Count - 3} more";

        var summary = reached
            ? $"After getting {chosen.Count} VisiBiS upgrade{(chosen.Count == 1 ? string.Empty : "s")} ({names}) and melding them, your avg iLvl reaches {projected} (meets iLvl {targetItemLevel})."
            : $"Even after {chosen.Count} tracked VisiBiS upgrade{(chosen.Count == 1 ? string.Empty : "s")} ({names}), avg iLvl reaches {projected} (still {targetItemLevel - projected} short of {targetItemLevel}).";

        return new UpgradePathSimulation(
            CanReachTarget: reached,
            CurrentAverageItemLevel: currentAvg,
            ProjectedAverageItemLevel: projected,
            TargetItemLevel: targetItemLevel,
            RequiredUpgrades: chosen,
            SummaryText: summary);
    }

    private static int EffectiveSlotGain(VisiBiSUpgradeCandidate candidate, bool weaponIsTwoHanded)
    {
        var delta = Math.Max(0, (int)candidate.BisItemLevel - (int)candidate.CurrentItemLevel);
        if (weaponIsTwoHanded && candidate.Slot.Equals("Weapon", StringComparison.OrdinalIgnoreCase))
            return delta * 2;
        return delta;
    }
}
