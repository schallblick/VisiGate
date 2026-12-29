using System.Text.Json;
using System.Text.RegularExpressions;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Pure calculator for community-recommended learning / progression item levels
/// and XIVGear baseline index parsing.
/// </summary>
public static partial class LearningIlvlCalculator
{
    // Matches 3-digit (500-999) and 4-digit (1000-1999) item levels so 8.0 Evercold / 9.0+ and any future iLvl squish work seamlessly.
    [GeneratedRegex(@"(?:(?:ilvl|il|baseline)[/\s_-]*)(?<num>[5-9]\d{2}|1\d{3})\b|\b(?<num2>[5-9]\d{2}|1\d{3})\s*(?:ilvl|il)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BaselineIlvlRegex();

    public static LearningItemLevelRecommendation ComputeRecommendation(
        DutyCatalogEntry duty,
        uint latestExpansionId,
        int? communityBaselineIlvl,
        string? communitySourceLabel)
    {
        var minEntry = (int)duty.RequiredItemLevel;
        var isCurrentExpansion = duty.ExpansionId == latestExpansionId;

        if (duty.Category == DutyCategory.Ultimate)
        {
            var rec = duty.SyncItemLevel > 0 ? Math.Max(minEntry, (int)duty.SyncItemLevel) : minEntry;
            return new LearningItemLevelRecommendation(
                MinEntryItemLevel: minEntry,
                RecommendedLearningItemLevel: rec,
                SourceLabel: duty.SyncItemLevel > 0 ? "Ultimate Sync Cap" : "Duty Finder Minimum",
                AdviceNote: duty.SyncItemLevel > 0
                    ? $"Ultimates sync to iLvl {duty.SyncItemLevel}. Bring gear at or above sync iLvl (or Ultimate BiS from VisiBiS) + current raid food."
                    : "Bring BiS / synced gear and current raid food before starting Ultimate progression.");
        }

        if (duty.Category == DutyCategory.Savage)
        {
            if (isCurrentExpansion)
            {
                if (communityBaselineIlvl.HasValue &&
                    communityBaselineIlvl.Value >= minEntry &&
                    communityBaselineIlvl.Value <= minEntry + 25)
                {
                    var rec = Math.Max(minEntry, communityBaselineIlvl.Value);
                    return new LearningItemLevelRecommendation(
                        MinEntryItemLevel: minEntry,
                        RecommendedLearningItemLevel: rec,
                        SourceLabel: communitySourceLabel ?? "XIVGear / Balance Baseline",
                        AdviceNote: $"Entry floor is iLvl {minEntry}, and community prog baselines target ~iLvl {rec} (crafted/seasonal/prog melded gear + food) for comfortable learning.");
                }

                var comfort = minEntry > 0 ? minEntry + 5 : 0;
                return new LearningItemLevelRecommendation(
                    MinEntryItemLevel: minEntry,
                    RecommendedLearningItemLevel: comfort,
                    SourceLabel: "Savage Learning Comfort (+5)",
                    AdviceNote: $"Minimum Duty Finder entry is iLvl {minEntry}. Targeting iLvl {comfort}+ with melds & raid food gives safer HP margins for learning mechanics.");
            }

            return new LearningItemLevelRecommendation(
                MinEntryItemLevel: minEntry,
                RecommendedLearningItemLevel: minEntry,
                SourceLabel: "Legacy Savage Floor",
                AdviceNote: $"Minimum entry is iLvl {minEntry} (older expansion — easily met at level cap or synced for MINE runs).");
        }

        if (duty.Category is DutyCategory.Extreme or DutyCategory.ChaoticOrCriterion)
        {
            if (isCurrentExpansion && minEntry > 0)
            {
                var comfort = minEntry + 5;
                if (communityBaselineIlvl.HasValue &&
                    communityBaselineIlvl.Value >= minEntry &&
                    communityBaselineIlvl.Value <= minEntry + 15)
                {
                    comfort = communityBaselineIlvl.Value;
                }

                return new LearningItemLevelRecommendation(
                    MinEntryItemLevel: minEntry,
                    RecommendedLearningItemLevel: comfort,
                    SourceLabel: communityBaselineIlvl.HasValue && comfort == communityBaselineIlvl.Value
                        ? (communitySourceLabel ?? "Community Baseline")
                        : "Extreme / High-End Learning (+5)",
                    AdviceNote: $"Entry floor is iLvl {minEntry}. Around iLvl {comfort} with melds and food is comfortable for Party Finder learning parties.");
            }
        }

        return new LearningItemLevelRecommendation(
            MinEntryItemLevel: minEntry,
            RecommendedLearningItemLevel: minEntry,
            SourceLabel: "Duty Finder Minimum",
            AdviceNote: minEntry > 0
                ? $"Meeting the Duty Finder requirement (iLvl {minEntry}) is sufficient to learn and clear."
                : $"Requires job level {duty.RequiredJobLevel} — no item level gate.");
    }

    public static int? ExtractHighestBaselineIlvl(string staticIndexJson)
    {
        if (string.IsNullOrWhiteSpace(staticIndexJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(staticIndexJson);
            var candidates = new List<int>();
            WalkForBaselines(doc.RootElement, isBaselineContext: false, candidates);
            return candidates.Count > 0 ? candidates.Max() : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WalkForBaselines(JsonElement node, bool isBaselineContext, List<int> found)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return;

        var fileName = node.TryGetProperty("fileName", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString() ?? string.Empty : string.Empty;
        var contentName = node.TryGetProperty("contentName", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() ?? string.Empty : string.Empty;
        var contentDesc = node.TryGetProperty("contentDescription", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString() ?? string.Empty : string.Empty;

        var lowerFn = fileName.ToLowerInvariant();
        if (lowerFn == "archive")
            return;

        var inBaseline = isBaselineContext ||
                         lowerFn.Contains("baseline") ||
                         lowerFn.Contains("prog") ||
                         contentName.Contains("baseline", StringComparison.OrdinalIgnoreCase) ||
                         contentName.Contains("prog", StringComparison.OrdinalIgnoreCase);

        if (inBaseline)
        {
            foreach (var text in new[] { fileName, contentName, contentDesc })
            {
                foreach (Match m in BaselineIlvlRegex().Matches(text))
                {
                    var valStr = m.Groups["num"].Success ? m.Groups["num"].Value : m.Groups["num2"].Value;
                    if (int.TryParse(valStr, out var ilvl) && ilvl is >= 500 and <= 2000)
                        found.Add(ilvl);
                }
            }
        }

        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
                WalkForBaselines(child, inBaseline, found);
        }
    }
}
