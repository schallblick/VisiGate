using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Strictly read-only tracker for the player's live equipped average iLvl, Duty Roulette unlock
/// completion, duty unlock/clear flags, active questlog objectives, and prerequisite quest chains.
/// </summary>
public sealed class PlayerProgressService : IDisposable
{
    private static readonly (RouletteFlags Flag, string Name, string Desc)[] TrackedRoulettes =
    [
        (RouletteFlags.Expert, "Expert", "Current patch cap dungeons"),
        (RouletteFlags.LevelCapDungeons, "Level Cap Dungeons", "Max-level expansion dungeons"),
        (RouletteFlags.HighLevelDungeons, "High-Level Dungeons", "Previous-expansion cap dungeons"),
        (RouletteFlags.Trials, "Trials", "8-player story & optional trials"),
        (RouletteFlags.NormalRaids, "Normal Raids", "8-player raid tiers"),
        (RouletteFlags.AllianceRaids, "Alliance Raids", "24-player alliance raid series"),
        (RouletteFlags.Leveling, "Leveling", "Leveling dungeons below cap"),
        (RouletteFlags.Mentor, "Mentor", "All Mentor Roulette duties"),
    ];

    private readonly IGameInventory gameInventory;
    private readonly IClientState clientState;
    private readonly IPlayerState playerState;
    private readonly IDataManager dataManager;
    private readonly IFramework framework;
    private readonly DutyCatalogService dutyCatalog;
    private readonly LearningIlvlService learningIlvlService;
    private readonly WikiUnlockLookupService wikiLookupService;
    private readonly VisiBiSBridgeService visiBiSBridge;
    private readonly IPluginLog log;

    private readonly ExcelSheet<Item>? itemSheet;

    private volatile bool dirty = true;
    private volatile bool wikiBatchQueued;
    private volatile bool isMainWindowOpen;
    private volatile int snapshotVersion;
    private DateTimeOffset lastRefreshUtc = DateTimeOffset.MinValue;

    private volatile Dictionary<string, uint> equippedSlotIlvls = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool weaponIsTwoHanded = true;
    private volatile int averageItemLevel;
    private volatile int currentJobLevel;
    private volatile string currentJobAbbrev = string.Empty;
    private volatile List<EvaluatedDuty> evaluatedDuties = [];
    private volatile List<RouletteProgressSummary> rouletteSummaries = [];
    private volatile VisiBiSUpgradeSnapshot? lastVisiBiSSnapshot;

    public PlayerProgressService(
        IGameInventory gameInventory,
        IClientState clientState,
        IPlayerState playerState,
        IDataManager dataManager,
        IFramework framework,
        DutyCatalogService dutyCatalog,
        LearningIlvlService learningIlvlService,
        WikiUnlockLookupService wikiLookupService,
        VisiBiSBridgeService visiBiSBridge,
        IPluginLog log)
    {
        this.gameInventory = gameInventory;
        this.clientState = clientState;
        this.playerState = playerState;
        this.dataManager = dataManager;
        this.framework = framework;
        this.dutyCatalog = dutyCatalog;
        this.learningIlvlService = learningIlvlService;
        this.wikiLookupService = wikiLookupService;
        this.visiBiSBridge = visiBiSBridge;
        this.log = log;

        itemSheet = dataManager.GetExcelSheet<Item>();

        this.gameInventory.InventoryChanged += OnInventoryChanged;
        this.clientState.Login += OnLogin;
        this.clientState.Logout += OnLogout;
        this.wikiLookupService.CacheUpdated += OnWikiCacheUpdated;
        this.framework.Update += OnFrameworkUpdate;
    }

    public int AverageItemLevel => averageItemLevel;
    public int CurrentJobLevel => currentJobLevel;
    public string CurrentJobAbbreviation => currentJobAbbrev;
    public int SnapshotVersion => snapshotVersion;
    public IReadOnlyList<EvaluatedDuty> EvaluatedDuties => evaluatedDuties;
    public IReadOnlyList<RouletteProgressSummary> RouletteSummaries => rouletteSummaries;
    public VisiBiSUpgradeSnapshot? LastVisiBiSSnapshot => lastVisiBiSSnapshot;

    public void RequestRefresh() => dirty = true;

    public void SetMainWindowOpen(bool isOpen)
    {
        isMainWindowOpen = isOpen;
        if (isOpen)
            dirty = true;
    }

    public string BuildReadinessHeadline()
    {
        if (!clientState.IsLoggedIn)
            return "Log in to check duty unlocks & readiness.";

        var all = evaluatedDuties;
        if (all.Count == 0)
            return $"Avg iLvl {averageItemLevel} — open VisiGate to check unlocks & roulettes.";

        var latestEx = dutyCatalog.Expansions.FirstOrDefault().Id;
        var currentExHighEnd = all.Where(d => d.Duty.ExpansionId == latestEx && d.Duty.IsHighEnd).ToList();
        var expertSummary = rouletteSummaries.FirstOrDefault(r => r.Flag == RouletteFlags.Expert);

        var readyNow = currentExHighEnd.Count(d => d.Readiness == DutyReadinessStatus.ReadyNow);
        var withUpgrades = currentExHighEnd.Count(d => d.Readiness == DutyReadinessStatus.ReachableWithUpgrades);

        var parts = new List<string> { $"iLvl {averageItemLevel}" };
        if (expertSummary is { TotalDuties: > 0 })
            parts.Add($"Expert {expertSummary.UnlockedDuties}/{expertSummary.TotalDuties}");
        parts.Add($"{readyNow} high-end ready");
        if (withUpgrades > 0)
            parts.Add($"{withUpgrades} reachable w/ upgrades");

        return string.Join(" · ", parts);
    }

    private void OnInventoryChanged(IReadOnlyCollection<InventoryEventArgs> _) => dirty = true;

    private void OnWikiCacheUpdated() => dirty = true;

    private void OnLogin()
    {
        wikiBatchQueued = false;
        dirty = true;
    }

    private void OnLogout(int type, int code)
    {
        equippedSlotIlvls = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        averageItemLevel = 0;
        currentJobLevel = 0;
        currentJobAbbrev = string.Empty;
        evaluatedDuties = [];
        rouletteSummaries = [];
        lastVisiBiSSnapshot = null;
        wikiBatchQueued = false;
        dirty = false;
        Interlocked.Increment(ref snapshotVersion);
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (!clientState.IsLoggedIn || !dutyCatalog.IsReady)
            return;

        if (!wikiBatchQueued)
        {
            wikiBatchQueued = true;
            // Politely enrich duties that have no direct Lumina quest chain (e.g. CustomTalk Savages/Extremes/Ultimates, Unreal, Gilded Araya)
            var candidates = dutyCatalog.Duties
                .Where(d => d.UnlockQuestChain.Count == 0)
                .Select(d => d.Name)
                .ToList();
            if (candidates.Count > 0)
                wikiLookupService.EnsureBatchLookupAsync(candidates, dutyCatalog.Duties.Count);
        }

        var now = DateTimeOffset.UtcNow;
        var elapsed = now - lastRefreshUtc;

        // While the window is closed, avoid polling all 373 duties every 3 seconds; only refresh on initial load
        // or lazily if marked dirty after a cooldown (opening the window immediately triggers a fresh snapshot).
        if (!isMainWindowOpen)
        {
            var hasInitialSnapshot = evaluatedDuties.Count > 0;
            if (hasInitialSnapshot && (!dirty || elapsed.TotalSeconds < 15.0))
                return;
        }
        else
        {
            if (!dirty && elapsed.TotalSeconds < 2.0)
                return;
            if (dirty && elapsed.TotalMilliseconds < 300)
                return;
        }

        dirty = false;
        lastRefreshUtc = now;
        RefreshOnFrameworkThread();
    }

    private unsafe void RefreshOnFrameworkThread()
    {
        try
        {
            var slots = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            var hasOffHand = false;
            var equipped = gameInventory.GetInventoryItems(GameInventoryType.EquippedItems);
            foreach (var item in equipped)
            {
                if (item.IsEmpty || item.BaseItemId == 0)
                    continue;

                if (!TryMapEquippedSlotName(item.InventorySlot, out var slotName))
                    continue;

                uint ilvl = 0;
                if (itemSheet != null && itemSheet.TryGetRow(item.BaseItemId, out var row))
                    ilvl = row.LevelItem.RowId;

                slots[slotName] = ilvl;
                if (slotName == "OffHand" && ilvl > 0)
                    hasOffHand = true;
            }

            var twoHanded = !hasOffHand;
            var avgIlvl = UpgradeReadinessSimulator.ComputeAverageItemLevel(slots, twoHanded);

            var jobLv = playerState.IsLoaded ? (int)playerState.Level : 0;
            var jobAbbrev = playerState.IsLoaded
                ? playerState.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? string.Empty
                : string.Empty;

            var visiBiSSnap = visiBiSBridge.GetUpgradeSimulationSnapshot();
            var matchingVisiBiS = (visiBiSSnap != null &&
                                   (string.IsNullOrEmpty(jobAbbrev) ||
                                    visiBiSSnap.JobAbbreviation.Equals(jobAbbrev, StringComparison.OrdinalIgnoreCase)))
                ? visiBiSSnap
                : null;

            var latestExId = dutyCatalog.Expansions.FirstOrDefault().Id;
            var uiState = UIState.Instance();
            var questMgr = QuestManager.Instance();
            var results = new List<EvaluatedDuty>(dutyCatalog.Duties.Count);

            foreach (var duty in dutyCatalog.Duties)
            {
                var isUnlocked = uiState != null && UIState.IsInstanceContentUnlocked(duty.InstanceContentId);
                var isCleared = uiState != null && UIState.IsInstanceContentCompleted(duty.InstanceContentId);
                var prereqCleared = !duty.PrerequisiteInstanceId.HasValue ||
                                    (uiState != null && UIState.IsInstanceContentCompleted(duty.PrerequisiteInstanceId.Value));

                var wikiInfo = wikiLookupService.TryGetCached(duty.Name);

                // Resolve effective quest chain:
                // 1) Direct Lumina quest chain
                // 2) Wiki quest name cross-matched back into Lumina Quest sheet (gives live QuestManager checks + TP/Flag!)
                // 3) Prerequisite duty's quest chain when the prerequisite itself isn't cleared yet
                var effectiveSteps = duty.UnlockQuestChain;
                var chainFromWiki = false;

                if (effectiveSteps.Count == 0 && !string.IsNullOrWhiteSpace(wikiInfo?.QuestName))
                {
                    var wikiResolved = dutyCatalog.TryResolveQuestChainByName(wikiInfo.QuestName);
                    if (wikiResolved.Count > 0)
                    {
                        effectiveSteps = wikiResolved;
                        chainFromWiki = true;
                    }
                }

                if (effectiveSteps.Count == 0 &&
                    !prereqCleared &&
                    duty.PrerequisiteInstanceId.HasValue &&
                    dutyCatalog.TryGetDutyByInstanceId(duty.PrerequisiteInstanceId.Value, out var prereqDuty) &&
                    prereqDuty != null &&
                    prereqDuty.UnlockQuestChain.Count > 0)
                {
                    effectiveSteps = prereqDuty.UnlockQuestChain;
                }

                var chain = EvaluateQuestChain(effectiveSteps, questMgr);
                var activeInLog = chain.FirstOrDefault(s => s.State == QuestStepState.Accepted);
                var nextQuest = activeInLog ?? chain.FirstOrDefault(s => s.State == QuestStepState.AvailableNext);

                var learningRec = learningIlvlService.RecommendForDuty(duty, latestExId);
                var entryShortfall = Math.Max(0, duty.RequiredItemLevel - avgIlvl);
                var learningShortfall = Math.Max(0, learningRec.RecommendedLearningItemLevel - avgIlvl);

                UpgradePathSimulation? entrySim = null;
                UpgradePathSimulation? learningSim = null;
                if (matchingVisiBiS != null)
                {
                    if (entryShortfall > 0)
                        entrySim = UpgradeReadinessSimulator.SimulateToReachItemLevel(slots, twoHanded, duty.RequiredItemLevel, matchingVisiBiS);

                    if (learningShortfall > 0 && learningRec.RecommendedLearningItemLevel != duty.RequiredItemLevel)
                        learningSim = UpgradeReadinessSimulator.SimulateToReachItemLevel(slots, twoHanded, learningRec.RecommendedLearningItemLevel, matchingVisiBiS);
                    else
                        learningSim = entrySim;
                }

                DutyReadinessStatus readiness;
                if (jobLv < duty.RequiredJobLevel)
                {
                    readiness = DutyReadinessStatus.NeedsHigherJobLevel;
                }
                else if (entryShortfall == 0)
                {
                    readiness = isUnlocked ? DutyReadinessStatus.ReadyNow : DutyReadinessStatus.NeedsUnlockOnly;
                }
                else if (entrySim is { CanReachTarget: true })
                {
                    readiness = DutyReadinessStatus.ReachableWithUpgrades;
                }
                else
                {
                    readiness = DutyReadinessStatus.NeedsMoreItemLevel;
                }

                results.Add(new EvaluatedDuty(
                    Duty: duty,
                    IsUnlocked: isUnlocked,
                    IsCleared: isCleared,
                    PrerequisiteCleared: prereqCleared,
                    CurrentJobLevel: jobLv,
                    CurrentAverageItemLevel: avgIlvl,
                    ItemLevelShortfall: entryShortfall,
                    LearningRecommendation: learningRec,
                    LearningItemLevelShortfall: learningShortfall,
                    Readiness: readiness,
                    EntryUpgradeSimulation: entrySim,
                    LearningUpgradeSimulation: learningSim,
                    QuestChain: chain,
                    NextQuestToPickUp: nextQuest,
                    ActiveQuestInLog: activeInLog,
                    WikiInfo: wikiInfo,
                    QuestChainFromWiki: chainFromWiki));
            }

            // Build Roulette completion summaries
            var summaries = new List<RouletteProgressSummary>(TrackedRoulettes.Length);
            foreach (var (flag, name, desc) in TrackedRoulettes)
            {
                var inRoulette = results.Where(r => (r.Duty.Roulettes & flag) != 0).ToList();
                summaries.Add(new RouletteProgressSummary(
                    Flag: flag,
                    DisplayName: name,
                    ShortDescription: desc,
                    TotalDuties: inRoulette.Count,
                    UnlockedDuties: inRoulette.Count(r => r.IsUnlocked),
                    ClearedDuties: inRoulette.Count(r => r.IsCleared)));
            }

            equippedSlotIlvls = slots;
            weaponIsTwoHanded = twoHanded;
            averageItemLevel = avgIlvl;
            currentJobLevel = jobLv;
            currentJobAbbrev = jobAbbrev;
            lastVisiBiSSnapshot = visiBiSSnap;
            evaluatedDuties = results;
            rouletteSummaries = summaries;
            Interlocked.Increment(ref snapshotVersion);
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Failed to refresh VisiGate player progress snapshot");
        }
    }

    private unsafe List<EvaluatedQuestStep> EvaluateQuestChain(
        IReadOnlyList<QuestChainStep> steps,
        QuestManager* questMgr)
    {
        if (steps.Count == 0)
            return [];

        var evaluated = new List<EvaluatedQuestStep>(steps.Count);
        var foundFirstIncomplete = false;

        foreach (var step in steps)
        {
            if (questMgr == null)
            {
                evaluated.Add(new EvaluatedQuestStep(step, QuestStepState.Unknown));
                continue;
            }

            if (QuestManager.IsQuestComplete(step.QuestId))
            {
                evaluated.Add(new EvaluatedQuestStep(step, QuestStepState.Completed));
            }
            else if (questMgr->IsQuestAccepted(step.QuestId))
            {
                foundFirstIncomplete = true;
                var seq = QuestManager.GetQuestSequence(step.QuestId);
                var obj = dutyCatalog.GetActiveQuestObjective(step.QuestId, seq);
                evaluated.Add(new EvaluatedQuestStep(
                    Step: step,
                    State: QuestStepState.Accepted,
                    CurrentSequence: seq,
                    ActiveObjectiveText: obj?.ObjectiveText,
                    ActiveObjectiveLocation: obj?.ObjectiveLocation));
            }
            else if (!foundFirstIncomplete)
            {
                foundFirstIncomplete = true;
                evaluated.Add(new EvaluatedQuestStep(step, QuestStepState.AvailableNext));
            }
            else
            {
                evaluated.Add(new EvaluatedQuestStep(step, QuestStepState.Locked));
            }
        }

        return evaluated;
    }

    private static bool TryMapEquippedSlotName(uint invSlot, out string slotName)
    {
        switch (invSlot)
        {
            case 0: slotName = "Weapon"; return true;
            case 1: slotName = "OffHand"; return true;
            case 2: slotName = "Head"; return true;
            case 3: slotName = "Body"; return true;
            case 4: slotName = "Hands"; return true;
            case 6: slotName = "Legs"; return true;
            case 7: slotName = "Feet"; return true;
            case 8: slotName = "Ears"; return true;
            case 9: slotName = "Neck"; return true;
            case 10: slotName = "Wrists"; return true;
            case 11: slotName = "RingRight"; return true;
            case 12: slotName = "RingLeft"; return true;
            default: slotName = string.Empty; return false;
        }
    }

    public void Dispose()
    {
        gameInventory.InventoryChanged -= OnInventoryChanged;
        clientState.Login -= OnLogin;
        clientState.Logout -= OnLogout;
        wikiLookupService.CacheUpdated -= OnWikiCacheUpdated;
        framework.Update -= OnFrameworkUpdate;
    }
}
