using System.Numerics;

namespace VisiGate.Models;

public enum DutyCategory
{
    Dungeon = 0,
    Trial = 1,
    NormalRaid = 2,
    AllianceRaid = 3,
    Extreme = 4,
    Savage = 5,
    Ultimate = 6,
    ChaoticOrCriterion = 7,
}

[Flags]
public enum RouletteFlags
{
    None = 0,
    Expert = 1 << 0,
    LevelCapDungeons = 1 << 1,
    HighLevelDungeons = 1 << 2,
    Leveling = 1 << 3,
    Trials = 1 << 4,
    NormalRaids = 1 << 5,
    AllianceRaids = 1 << 6,
    MainScenario = 1 << 7,
    Mentor = 1 << 8,
}

public enum QuestStepState
{
    Unknown = 0,
    Completed = 1,
    Accepted = 2,
    AvailableNext = 3,
    Locked = 4,
}

public enum UnlockSourceKind
{
    None = 0,
    LuminaQuest = 1,
    LuminaCustomTalk = 2,
    InheritedTier = 3,
    WikiFallback = 4,
}

public enum DutyReadinessStatus
{
    ReadyNow = 0,
    NeedsUnlockOnly = 1,
    ReachableWithUpgrades = 2,
    NeedsMoreItemLevel = 3,
    NeedsHigherJobLevel = 4,
}

public sealed record AetherytePoint(uint Id, string Name, float? WorldX, float? WorldZ);

/// <param name="AetherytesByDistance">Aetherytes in the zone, nearest first, or nearby ones if the zone has none.</param>
/// <param name="AetherytesOutsideZone">Whether the Aetherytes are in another zone than the target.</param>
public sealed record QuestLocationInfo(
    uint NpcId,
    string NpcName,
    string ZoneName,
    uint TerritoryId,
    uint MapId,
    Vector3 WorldPosition,
    float MapX,
    float MapY,
    IReadOnlyList<AetherytePoint> AetherytesByDistance,
    bool AetherytesOutsideZone = false)
{
    public AetherytePoint? NearestAetheryte => AetherytesByDistance.Count > 0 ? AetherytesByDistance[0] : null;
    public string FormattedCoordinates => $"X: {MapX:0.0}, Y: {MapY:0.0}";
    public string ShortLocation => $"{NpcName} — {ZoneName} ({FormattedCoordinates})";
}

public sealed record QuestChainStep(
    uint QuestId,
    string QuestName,
    ushort RequiredLevel,
    bool IsMainScenario,
    QuestLocationInfo? IssuerLocation);

public sealed record ActiveQuestObjectiveInfo(
    byte Sequence,
    string? ObjectiveText,
    QuestLocationInfo? ObjectiveLocation,
    bool IsReadyToTurnIn);

public sealed record WikiUnlockInfo(
    string DutyName,
    string? PageUrl,
    string? QuestName,
    string? UnlockRequirementText,
    string? NpcHint,
    DateTimeOffset FetchedAtUtc)
{
    public bool HasUsefulData =>
        !string.IsNullOrWhiteSpace(QuestName) || !string.IsNullOrWhiteSpace(UnlockRequirementText);
}

public sealed record DutyCatalogEntry(
    uint ContentFinderConditionId,
    uint InstanceContentId,
    string Name,
    DutyCategory Category,
    RouletteFlags Roulettes,
    uint ExpansionId,
    string ExpansionName,
    byte RequiredJobLevel,
    ushort RequiredItemLevel,
    ushort SyncItemLevel,
    bool HighEndDuty,
    bool IsLevelCapContent,
    uint? PrerequisiteInstanceId,
    string? PrerequisiteInstanceName,
    uint? DirectUnlockQuestId,
    IReadOnlyList<QuestChainStep> UnlockQuestChain,
    QuestLocationInfo? UnlockNpcLocation = null,
    string? UnlockHint = null,
    UnlockSourceKind UnlockSource = UnlockSourceKind.None)
{
    public bool IsHighEnd => Category is DutyCategory.Savage or DutyCategory.Extreme or DutyCategory.Ultimate or DutyCategory.ChaoticOrCriterion;
}

public sealed record LearningItemLevelRecommendation(
    int MinEntryItemLevel,
    int RecommendedLearningItemLevel,
    string SourceLabel,
    string AdviceNote);

public sealed record VisiBiSUpgradeCandidate(
    int Rank,
    string Slot,
    uint BisItemId,
    string BisItemName,
    uint CurrentItemLevel,
    uint BisItemLevel,
    int ItemLevelDelta,
    bool IsLongTermRelic,
    bool CanAffordNow,
    string AcquisitionSummary);

public sealed record VisiBiSUpgradeSnapshot(
    string JobAbbreviation,
    string SetName,
    List<VisiBiSUpgradeCandidate> Upgrades);

public sealed record UpgradePathSimulation(
    bool CanReachTarget,
    int CurrentAverageItemLevel,
    int ProjectedAverageItemLevel,
    int TargetItemLevel,
    IReadOnlyList<VisiBiSUpgradeCandidate> RequiredUpgrades,
    string SummaryText);

public sealed record EvaluatedQuestStep(
    QuestChainStep Step,
    QuestStepState State,
    byte CurrentSequence = 0,
    string? ActiveObjectiveText = null,
    QuestLocationInfo? ActiveObjectiveLocation = null)
{
    public bool IsReadyToTurnIn => State == QuestStepState.Accepted && CurrentSequence == 255;

    public QuestLocationInfo? BestLocation =>
        State == QuestStepState.Accepted
            ? ActiveObjectiveLocation ?? Step.IssuerLocation
            : Step.IssuerLocation;
}

public sealed record EvaluatedDuty(
    DutyCatalogEntry Duty,
    bool IsUnlocked,
    bool IsCleared,
    bool PrerequisiteCleared,
    int CurrentJobLevel,
    int CurrentAverageItemLevel,
    int ItemLevelShortfall,
    LearningItemLevelRecommendation LearningRecommendation,
    int LearningItemLevelShortfall,
    DutyReadinessStatus Readiness,
    UpgradePathSimulation? EntryUpgradeSimulation,
    UpgradePathSimulation? LearningUpgradeSimulation,
    IReadOnlyList<EvaluatedQuestStep> QuestChain,
    EvaluatedQuestStep? NextQuestToPickUp,
    EvaluatedQuestStep? ActiveQuestInLog = null,
    WikiUnlockInfo? WikiInfo = null,
    bool QuestChainFromWiki = false)
{
    public (QuestLocationInfo Location, string Label)? GetActionableNavigationTarget()
    {
        if (ActiveQuestInLog is { BestLocation: { } activeLoc })
            return (activeLoc, ActiveQuestInLog.Step.QuestName);

        if (!IsUnlocked)
        {
            if (NextQuestToPickUp is { BestLocation: { } nextLoc })
                return (nextLoc, NextQuestToPickUp.Step.QuestName);

            if (Duty.UnlockNpcLocation is { } npcLoc)
                return (npcLoc, $"Unlock {Duty.Name}");
        }

        return null;
    }
}

public sealed record RouletteProgressSummary(
    RouletteFlags Flag,
    string DisplayName,
    string ShortDescription,
    int TotalDuties,
    int UnlockedDuties,
    int ClearedDuties)
{
    public int MissingCount => Math.Max(0, TotalDuties - UnlockedDuties);
    public bool IsComplete => TotalDuties > 0 && UnlockedDuties >= TotalDuties;
}
