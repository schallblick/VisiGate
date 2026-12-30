using System.Collections.Concurrent;
using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Lazily indexes FFXIV dungeons, trials, raids, high-end duties, and official Duty Roulette
/// memberships directly from Lumina across all expansions (including 8.0+ future expansions) —
/// with deep quest-param unlock resolution, CustomTalk NPC unlock resolution, prerequisite quest
/// chains, and live questlog objective text/locations.
/// </summary>
public sealed class DutyCatalogService
{
    private const int MaxQuestChainDepth = 32;
    private const uint CustomTalkEventHandlerPrefix = 0x0B;

    private readonly IDataManager dataManager;
    private readonly IPluginLog log;
    private readonly Lock buildLock = new();

    private volatile bool isIndexed;
    private volatile bool isIndexing;
    private List<DutyCatalogEntry> duties = [];
    private List<(uint Id, string Name)> expansions = [];
    private Dictionary<uint, DutyCatalogEntry> dutyByInstanceId = [];
    private Dictionary<string, uint> questNameToId = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<uint, List<AetherytePoint>> aetherytesByTerritory = [];

    private readonly ConcurrentDictionary<uint, IReadOnlyList<QuestChainStep>> resolvedQuestChainsById = new();
    private readonly ConcurrentDictionary<uint, QuestObjectiveData?> questObjectiveCache = new();

    private sealed record QuestTodoStep(byte CompleteSeq, string? Text, QuestLocationInfo? Location);
    private sealed record QuestObjectiveData(IReadOnlyList<QuestTodoStep> Steps);

    public DutyCatalogService(IDataManager dataManager, IPluginLog log)
    {
        this.dataManager = dataManager;
        this.log = log;
    }

    public bool IsReady => isIndexed;
    public IReadOnlyList<DutyCatalogEntry> Duties => duties;
    public IReadOnlyList<(uint Id, string Name)> Expansions => expansions;

    public bool TryGetDutyByInstanceId(uint instanceContentId, out DutyCatalogEntry? duty) =>
        dutyByInstanceId.TryGetValue(instanceContentId, out duty);

    public void EnsureIndexedAsync()
    {
        if (isIndexed || isIndexing)
            return;

        lock (buildLock)
        {
            if (isIndexed || isIndexing)
                return;
            isIndexing = true;
        }

        _ = Task.Run(() =>
        {
            try
            {
                BuildIndex();
            }
            catch (Exception ex)
            {
                log.Warning(ex, "Failed to build VisiGate duty & quest-chain index");
            }
            finally
            {
                isIndexed = true;
                isIndexing = false;
            }
        });
    }

    /// <summary>
    /// Resolves a quest title (e.g. from ConsoleGamesWiki <c>req-quest</c> or <c>req-other</c>)
    /// back into its full Lumina prerequisite quest chain so VisiGate can check the player's
    /// live questlog and offer 1-click Teleport/Flag.
    /// </summary>
    public IReadOnlyList<QuestChainStep> TryResolveQuestChainByName(string? questName)
    {
        if (!isIndexed || string.IsNullOrWhiteSpace(questName))
            return [];

        var trimmed = questName.Trim();
        if (!questNameToId.TryGetValue(trimmed, out var questId))
            return [];

        return resolvedQuestChainsById.GetOrAdd(questId, id =>
        {
            var questSheet = dataManager.GetExcelSheet<Quest>();
            var enpcResidents = dataManager.GetExcelSheet<ENpcResident>();
            if (questSheet == null)
                return [];

            return BuildQuestChain(id, questSheet, enpcResidents, aetherytesByTerritory);
        });
    }

    /// <summary>
    /// Reads the active journal objective text and map location for a quest currently in the
    /// player's questlog based on its live <c>QuestManager.GetQuestSequence</c> byte.
    /// Lazily cached per quest ID so only accepted quests incur any sheet lookup.
    /// </summary>
    public ActiveQuestObjectiveInfo? GetActiveQuestObjective(uint questId, byte sequence)
    {
        if (!isIndexed || questId == 0 || sequence == 0)
            return null;

        var data = questObjectiveCache.GetOrAdd(questId, LoadQuestObjectiveData);
        if (data == null || data.Steps.Count == 0)
        {
            return new ActiveQuestObjectiveInfo(
                Sequence: sequence,
                ObjectiveText: sequence == 255 ? "Ready to turn in." : null,
                ObjectiveLocation: null,
                IsReadyToTurnIn: sequence == 255);
        }

        QuestTodoStep? active = null;
        if (sequence == 255)
        {
            active = data.Steps.LastOrDefault(s => s.CompleteSeq == 255) ?? data.Steps[^1];
        }
        else
        {
            // FFXIV TodoParams are ordered by CompleteSeq; the first step with CompleteSeq >= sequence is active.
            foreach (var step in data.Steps)
            {
                if (step.CompleteSeq >= sequence)
                {
                    active = step;
                    break;
                }
            }

            active ??= data.Steps[^1];
        }

        return new ActiveQuestObjectiveInfo(
            Sequence: sequence,
            ObjectiveText: active.Text,
            ObjectiveLocation: active.Location,
            IsReadyToTurnIn: sequence == 255);
    }

    /// <summary>
    /// Future-proof expansion level-cap check (covers Lv. 50, 60, 70, 80, 90, 100, 110, 120+,
    /// as well as any dynamically discovered max level per expansion).
    /// </summary>
    public static bool IsExpansionLevelCap(byte requiredJobLevel, byte? expansionMaxJobLevel = null)
    {
        if (requiredJobLevel >= 50 && requiredJobLevel % 10 == 0)
            return true;

        return expansionMaxJobLevel.HasValue &&
               expansionMaxJobLevel.Value >= 50 &&
               requiredJobLevel == expansionMaxJobLevel.Value;
    }

    private QuestObjectiveData? LoadQuestObjectiveData(uint questId)
    {
        try
        {
            var questSheet = dataManager.GetExcelSheet<Quest>();
            var enpcResidents = dataManager.GetExcelSheet<ENpcResident>();
            if (questSheet == null || !questSheet.TryGetRow(questId, out var q))
                return null;

            var idStr = q.Id.ExtractText().Trim();
            var todoTexts = LoadQuestTodoTexts(idStr);

            var steps = new List<QuestTodoStep>();
            var textIndex = 0;

            for (var i = 0; i < q.TodoParams.Count; i++)
            {
                var tp = q.TodoParams[i];
                var hasLoc = false;
                Level? firstLevel = null;
                foreach (var locRef in tp.ToDoLocation)
                {
                    if (locRef.RowId > 0)
                    {
                        hasLoc = true;
                        firstLevel ??= locRef.ValueNullable;
                    }
                }

                if (tp.ToDoCompleteSeq == 0 && !hasLoc)
                    continue;

                var text = textIndex < todoTexts.Count ? todoTexts[textIndex] : null;
                textIndex++;

                var location = firstLevel.HasValue
                    ? ResolveLevelLocation(firstLevel.Value, 0, q.PlaceName.ValueNullable?.Name.ExtractText(), enpcResidents, aetherytesByTerritory)
                    : null;

                steps.Add(new QuestTodoStep(tp.ToDoCompleteSeq, text, location));
            }

            return new QuestObjectiveData(steps);
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Failed to load active TODO objective data for quest {QuestId}", questId);
            return null;
        }
    }

    private List<string> LoadQuestTodoTexts(string questInternalId)
    {
        var results = new List<string>();
        var underscore = questInternalId.IndexOf('_');
        if (underscore < 0 || underscore + 4 > questInternalId.Length)
            return results;

        var folder = questInternalId.Substring(underscore + 1, 3);
        var sheetPath = $"quest/{folder}/{questInternalId}";

        try
        {
            var sheet = dataManager.GetExcelSheet<RawRow>(name: sheetPath);
            if (sheet == null)
                return results;

            foreach (var row in sheet)
            {
                var key = row.ReadStringColumn(0).ExtractText();
                if (!key.Contains("_TODO_", StringComparison.OrdinalIgnoreCase))
                    continue;

                var val = row.ReadStringColumn(1).ExtractText().Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    results.Add(val);
            }
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Could not read quest text sheet {SheetPath}", sheetPath);
        }

        return results;
    }

    private void BuildIndex()
    {
        var cfcSheet = dataManager.GetExcelSheet<ContentFinderCondition>();
        var instanceSheet = dataManager.GetExcelSheet<InstanceContent>();
        var questSheet = dataManager.GetExcelSheet<Quest>();
        var customTalkSheet = dataManager.GetExcelSheet<CustomTalk>();
        var enpcBaseSheet = dataManager.GetExcelSheet<ENpcBase>();
        var enpcResidents = dataManager.GetExcelSheet<ENpcResident>();
        var levelSheet = dataManager.GetExcelSheet<Level>();
        var aetherytes = dataManager.GetExcelSheet<Aetheryte>();
        var exVersions = dataManager.GetExcelSheet<ExVersion>();

        if (cfcSheet == null || instanceSheet == null || questSheet == null)
            return;

        // 1. Index main Aetherytes by TerritoryId, with world positions from their map markers
        var zoneAetherytes = new Dictionary<uint, List<AetherytePoint>>();
        if (aetherytes != null)
        {
            var mapMarkers = dataManager.GetSubrowExcelSheet<MapMarker>();
            foreach (var aeth in aetherytes)
            {
                if (!aeth.IsAetheryte || aeth.Territory.RowId == 0)
                    continue;

                var placeName = aeth.PlaceName.ValueNullable?.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(placeName))
                    continue;

                if (!zoneAetherytes.TryGetValue(aeth.Territory.RowId, out var inZone))
                {
                    inZone = [];
                    zoneAetherytes[aeth.Territory.RowId] = inZone;
                }

                var position = FindAetherytePosition(aeth, mapMarkers);
                inZone.Add(new AetherytePoint(aeth.RowId, placeName, position?.X, position?.Z));
            }
        }

        // 2. Collect candidate PvE ContentFinderCondition entries first so quest/CustomTalk scoring can match expansion & level
        var pveCfcs = new List<(ContentFinderCondition Cfc, DutyCategory Category, RouletteFlags Roulettes)>();
        var cfcByInstanceId = new Dictionary<uint, ContentFinderCondition>();
        var cfcToInstanceId = new Dictionary<uint, uint>();
        var instanceNames = new Dictionary<uint, string>();
        var maxLevelByExpansion = new Dictionary<uint, byte>();
        var seenInstances = new HashSet<uint>();

        foreach (var cfc in cfcSheet)
        {
            if (cfc.ContentLinkType != 1 || cfc.Content.RowId == 0)
                continue;

            var rawName = cfc.Name.ExtractText().Trim();
            if (string.IsNullOrWhiteSpace(rawName))
                continue;

            instanceNames.TryAdd(cfc.Content.RowId, CapitalizeFirst(rawName));

            if (cfc.PvP)
                continue;

            var roulettes = ExtractRouletteFlags(cfc);
            if (!cfc.IsInDutyFinder && !cfc.HighEndDuty && roulettes == RouletteFlags.None)
                continue;

            // Exclude uncategorized non-high-end test/FanFest stubs (e.g. Special Event I/II: UICat=0, HighEnd=false, Roulettes=None)
            var contentTypeId = cfc.ContentType.RowId;
            if (cfc.ContentUICategory.RowId == 0 && !cfc.HighEndDuty && roulettes == RouletteFlags.None && contentTypeId != 30 && contentTypeId != 37 && contentTypeId != 28)
                continue;

            var instanceId = cfc.Content.RowId;
            uint instanceContentTypeId = 0;
            if (instanceSheet.TryGetRow(instanceId, out var icForClassify))
                instanceContentTypeId = icForClassify.InstanceContentType.RowId;

            var category = ClassifyDuty(cfc, rawName, instanceContentTypeId);
            if (!category.HasValue)
                continue;

            if (!seenInstances.Add(instanceId))
                continue;

            pveCfcs.Add((cfc, category.Value, roulettes));
            cfcByInstanceId[instanceId] = cfc;
            cfcToInstanceId[cfc.RowId] = instanceId;

            var exKey = cfc.RequiredExVersion.RowId;
            if (!maxLevelByExpansion.TryGetValue(exKey, out var curMax) || cfc.ClassJobLevelRequired > curMax)
                maxLevelByExpansion[exKey] = cfc.ClassJobLevelRequired;
        }

        // 3. Index Quest name -> best QuestId AND InstanceContentId -> best unlock QuestId.
        //    Optimization: check ScriptArg against cfcByInstanceId/cfcToInstanceId BEFORE allocating ScriptInstruction strings!
        var nameCandidates = new Dictionary<string, (uint QuestId, int Score)>(StringComparer.OrdinalIgnoreCase);
        var instanceQuestCandidates = new Dictionary<uint, (uint QuestId, int Score)>();

        foreach (var q in questSheet)
        {
            if (q.RowId == 0)
                continue;

            var qName = q.Name.ExtractText().Trim();
            if (string.IsNullOrWhiteSpace(qName))
                continue;

            var nameScore = ScoreQuestForNameLookup(q);
            if (!nameCandidates.TryGetValue(qName, out var existingName) || nameScore > existingName.Score)
                nameCandidates[qName] = (q.RowId, nameScore);

            // 3a. Explicit Lumina unlock column (highest confidence)
            if (q.InstanceContentUnlock.RowId > 0 && cfcByInstanceId.TryGetValue(q.InstanceContentUnlock.RowId, out var unlockCfc))
            {
                var sc = ScoreQuestForDuty(unlockCfc, q, isExplicitUnlock: true, paramIndex: 0, totalInstanceParams: 1);
                if (!instanceQuestCandidates.TryGetValue(q.InstanceContentUnlock.RowId, out var cur) || sc > cur.Score)
                    instanceQuestCandidates[q.InstanceContentUnlock.RowId] = (q.RowId, sc);
            }

            // 3b. QuestParams (INSTANCEDUNGEON*, INSTANCE_CONTENT*, CONTENT_START, CONTENT_FINDER_CONDITION)
            List<(uint InstanceId, int Index)>? instParams = null;
            var pIdx = 0;
            foreach (var p in q.QuestParams)
            {
                var arg = p.ScriptArg;
                if (arg == 0)
                    continue;

                var isKnownIc = cfcByInstanceId.ContainsKey(arg);
                var isKnownCfc = !isKnownIc && cfcToInstanceId.ContainsKey(arg);
                if (!isKnownIc && !isKnownCfc)
                    continue;

                var ins = p.ScriptInstruction.ExtractText();
                if (string.IsNullOrWhiteSpace(ins))
                    continue;

                uint matchedIc = 0;
                if (isKnownIc &&
                    (ins.StartsWith("INSTANCEDUNGEON", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("INSTANCE_CONTENT", StringComparison.OrdinalIgnoreCase) ||
                     ins.Equals("CONTENT_START", StringComparison.OrdinalIgnoreCase)))
                {
                    matchedIc = arg;
                }
                else if (ins.Equals("CONTENT_FINDER_CONDITION", StringComparison.OrdinalIgnoreCase) &&
                         cfcToInstanceId.TryGetValue(arg, out var icFromCfc))
                {
                    matchedIc = icFromCfc;
                }

                if (matchedIc > 0)
                {
                    instParams ??= [];
                    instParams.Add((matchedIc, pIdx++));
                }
            }

            if (instParams != null)
            {
                foreach (var (icId, idx) in instParams)
                {
                    if (!cfcByInstanceId.TryGetValue(icId, out var targetCfc))
                        continue;

                    var sc = ScoreQuestForDuty(targetCfc, q, isExplicitUnlock: false, paramIndex: idx, totalInstanceParams: instParams.Count);
                    if (!instanceQuestCandidates.TryGetValue(icId, out var cur) || sc > cur.Score)
                        instanceQuestCandidates[icId] = (q.RowId, sc);
                }
            }
        }

        // 4. Index CustomTalk unlock NPCs (optimized: filter CustomTalk first -> only resolve those ~15-25 NPCs in ENpcBase & Level!)
        var instanceToNpcLocation = BuildCustomTalkUnlockNpcIndex(
            customTalkSheet,
            enpcBaseSheet,
            enpcResidents,
            levelSheet,
            zoneAetherytes,
            cfcByInstanceId,
            cfcToInstanceId);

        // 5. Build expansion map
        var exMap = new Dictionary<uint, string>();
        if (exVersions != null)
        {
            foreach (var ex in exVersions)
            {
                var exName = ex.Name.ExtractText();
                if (!string.IsNullOrWhiteSpace(exName))
                    exMap[ex.RowId] = exName;
            }
        }

        // 6. Build first pass of PvE Duty catalog
        var builtDuties = new List<DutyCatalogEntry>(pveCfcs.Count);
        var questChainCache = new Dictionary<uint, IReadOnlyList<QuestChainStep>>();

        IReadOnlyList<QuestChainStep> GetOrBuildChain(uint qId)
        {
            if (questChainCache.TryGetValue(qId, out var cached))
                return cached;
            var built = BuildQuestChain(qId, questSheet, enpcResidents, zoneAetherytes);
            questChainCache[qId] = built;
            return built;
        }

        foreach (var (cfc, category, roulettes) in pveCfcs)
        {
            var instanceId = cfc.Content.RowId;
            var displayName = CapitalizeFirst(cfc.Name.ExtractText().Trim());

            uint? prereqInstanceId = null;
            string? prereqInstanceName = null;
            if (instanceSheet.TryGetRow(instanceId, out var icRow) && icRow.ReqInstance.RowId > 0)
            {
                prereqInstanceId = icRow.ReqInstance.RowId;
                instanceNames.TryGetValue(prereqInstanceId.Value, out prereqInstanceName);
            }

            uint? unlockQuestId = null;
            if (instanceQuestCandidates.TryGetValue(instanceId, out var qCand))
                unlockQuestId = qCand.QuestId;
            else if (cfc.UnlockCriteria.RowId > 0 && questSheet.HasRow(cfc.UnlockCriteria.RowId))
                unlockQuestId = cfc.UnlockCriteria.RowId;

            IReadOnlyList<QuestChainStep> questChain = unlockQuestId.HasValue
                ? GetOrBuildChain(unlockQuestId.Value)
                : [];

            instanceToNpcLocation.TryGetValue(instanceId, out var unlockNpcLoc);

            var unlockSource = questChain.Count > 0
                ? UnlockSourceKind.LuminaQuest
                : (unlockNpcLoc != null ? UnlockSourceKind.LuminaCustomTalk : UnlockSourceKind.None);

            string? unlockHint = null;
            if (unlockNpcLoc != null && questChain.Count == 0)
                unlockHint = $"Speak with {unlockNpcLoc.NpcName} in {unlockNpcLoc.ZoneName} ({unlockNpcLoc.FormattedCoordinates})";

            var exId = cfc.RequiredExVersion.RowId;
            if (!exMap.TryGetValue(exId, out var exName))
                exName = $"Expansion {exId}";

            byte? exMaxLevel = maxLevelByExpansion.TryGetValue(exId, out var ml) ? ml : null;
            var isCapLevel = IsExpansionLevelCap(cfc.ClassJobLevelRequired, exMaxLevel) ||
                             cfc.HighEndDuty ||
                             (roulettes & (RouletteFlags.Expert | RouletteFlags.LevelCapDungeons | RouletteFlags.HighLevelDungeons | RouletteFlags.NormalRaids | RouletteFlags.AllianceRaids)) != 0;

            builtDuties.Add(new DutyCatalogEntry(
                ContentFinderConditionId: cfc.RowId,
                InstanceContentId: instanceId,
                Name: displayName,
                Category: category,
                Roulettes: roulettes,
                ExpansionId: exId,
                ExpansionName: exName,
                RequiredJobLevel: cfc.ClassJobLevelRequired,
                RequiredItemLevel: cfc.ItemLevelRequired,
                SyncItemLevel: cfc.ItemLevelSync,
                HighEndDuty: cfc.HighEndDuty,
                IsLevelCapContent: isCapLevel,
                PrerequisiteInstanceId: prereqInstanceId,
                PrerequisiteInstanceName: prereqInstanceName,
                DirectUnlockQuestId: unlockQuestId,
                UnlockQuestChain: questChain,
                UnlockNpcLocation: unlockNpcLoc,
                UnlockHint: unlockHint,
                UnlockSource: unlockSource));
        }

        // 7. Second pass: Tier inheritance & Extreme -> Normal counterpart linking
        var byInstance = builtDuties.ToDictionary(d => d.InstanceContentId);
        var byName = new Dictionary<string, DutyCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in builtDuties)
            byName.TryAdd(d.Name, d);

        for (var i = 0; i < builtDuties.Count; i++)
        {
            var d = builtDuties[i];
            var updated = d;

            if (updated.Category == DutyCategory.Extreme &&
                !updated.PrerequisiteInstanceId.HasValue &&
                updated.Name.EndsWith(" (Extreme)", StringComparison.OrdinalIgnoreCase))
            {
                var baseName = updated.Name[..^" (Extreme)".Length].Trim();
                if (byName.TryGetValue(baseName, out var normalTrial) && normalTrial.InstanceContentId != updated.InstanceContentId)
                {
                    updated = updated with
                    {
                        PrerequisiteInstanceId = normalTrial.InstanceContentId,
                        PrerequisiteInstanceName = normalTrial.Name,
                    };
                }
            }

            if (updated.UnlockQuestChain.Count == 0 && updated.UnlockNpcLocation == null && updated.PrerequisiteInstanceId.HasValue)
            {
                if (TryFindTierAnchor(updated.PrerequisiteInstanceId.Value, byInstance, out var anchor))
                {
                    updated = updated with
                    {
                        DirectUnlockQuestId = anchor.DirectUnlockQuestId,
                        UnlockQuestChain = anchor.UnlockQuestChain,
                        UnlockNpcLocation = anchor.UnlockNpcLocation,
                        UnlockHint = anchor.UnlockNpcLocation != null
                            ? $"Unlocks with {anchor.Name} via {anchor.UnlockNpcLocation.NpcName} ({anchor.UnlockNpcLocation.ZoneName})"
                            : $"Unlocks with {anchor.Name}",
                        UnlockSource = UnlockSourceKind.InheritedTier,
                    };
                }
            }

            if (updated.UnlockQuestChain.Count == 0 && updated.UnlockNpcLocation == null)
            {
                var siblingAnchor = FindLegacyMultiFloorAnchor(updated, byName);
                if (siblingAnchor != null)
                {
                    updated = updated with
                    {
                        PrerequisiteInstanceId = updated.PrerequisiteInstanceId ?? siblingAnchor.InstanceContentId,
                        PrerequisiteInstanceName = updated.PrerequisiteInstanceName ?? siblingAnchor.Name,
                        DirectUnlockQuestId = siblingAnchor.DirectUnlockQuestId,
                        UnlockQuestChain = siblingAnchor.UnlockQuestChain,
                        UnlockNpcLocation = siblingAnchor.UnlockNpcLocation,
                        UnlockHint = $"Part of the same raid tier as {siblingAnchor.Name}",
                        UnlockSource = UnlockSourceKind.InheritedTier,
                    };
                }
            }

            builtDuties[i] = updated;
            byInstance[updated.InstanceContentId] = updated;
        }

        duties = builtDuties
            .OrderByDescending(d => d.ExpansionId)
            .ThenByDescending(d => d.RequiredJobLevel)
            .ThenByDescending(d => d.RequiredItemLevel)
            .ThenBy(d => d.Category)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        dutyByInstanceId = duties.ToDictionary(d => d.InstanceContentId);
        questNameToId = nameCandidates.ToDictionary(kv => kv.Key, kv => kv.Value.QuestId, StringComparer.OrdinalIgnoreCase);
        aetherytesByTerritory = zoneAetherytes;

        expansions = duties
            .Select(d => (d.ExpansionId, d.ExpansionName))
            .Distinct()
            .OrderByDescending(x => x.ExpansionId)
            .ToList();

        var withQuest = duties.Count(d => d.UnlockQuestChain.Count > 0);
        var withNpc = duties.Count(d => d.UnlockQuestChain.Count == 0 && d.UnlockNpcLocation != null);
        log.Information(
            "VisiGate indexed {Total} duties across {Ex} expansions ({WithQuest} with Lumina quest chains, {WithNpc} with CustomTalk unlock NPCs).",
            duties.Count,
            expansions.Count,
            withQuest,
            withNpc);
    }

    private static (float X, float Z)? FindAetherytePosition(Aetheryte aetheryte, SubrowExcelSheet<MapMarker>? mapMarkers)
    {
        const byte aetheryteMarkerType = 3;

        var map = aetheryte.Territory.ValueNullable?.Map.ValueNullable;
        if (mapMarkers == null || !map.HasValue || !mapMarkers.TryGetRow(map.Value.MapMarkerRange, out var markers))
            return null;

        foreach (var marker in markers)
        {
            if (marker.DataType != aetheryteMarkerType || marker.DataKey.RowId != aetheryte.RowId)
                continue;

            return (
                AetheryteLocator.MarkerToWorld(marker.X, map.Value.SizeFactor, map.Value.OffsetX),
                AetheryteLocator.MarkerToWorld(marker.Y, map.Value.SizeFactor, map.Value.OffsetY));
        }

        return null;
    }

    private static bool TryFindTierAnchor(
        uint startInstanceId,
        Dictionary<uint, DutyCatalogEntry> byInstance,
        out DutyCatalogEntry anchor)
    {
        var curId = startInstanceId;
        var visited = new HashSet<uint>();
        for (var depth = 0; depth < 6 && visited.Add(curId); depth++)
        {
            if (!byInstance.TryGetValue(curId, out var cand))
                break;

            if (cand.UnlockQuestChain.Count > 0 || cand.UnlockNpcLocation != null)
            {
                anchor = cand;
                return true;
            }

            if (!cand.PrerequisiteInstanceId.HasValue)
                break;
            curId = cand.PrerequisiteInstanceId.Value;
        }

        anchor = null!;
        return false;
    }

    private static DutyCatalogEntry? FindLegacyMultiFloorAnchor(
        DutyCatalogEntry duty,
        Dictionary<string, DutyCatalogEntry> byName)
    {
        var turnIdx = duty.Name.IndexOf(" - Turn ", StringComparison.OrdinalIgnoreCase);
        if (turnIdx > 0)
        {
            var turn1Name = duty.Name[..turnIdx] + " - Turn 1";
            if (!duty.Name.Equals(turn1Name, StringComparison.OrdinalIgnoreCase) &&
                byName.TryGetValue(turn1Name, out var turn1) &&
                (turn1.UnlockQuestChain.Count > 0 || turn1.UnlockNpcLocation != null))
            {
                return turn1;
            }
        }

        if (duty.Name.StartsWith("Alexander - ", StringComparison.OrdinalIgnoreCase) &&
            duty.Name.EndsWith(" (Savage)", StringComparison.OrdinalIgnoreCase))
        {
            string? firstFloorName = null;
            if (duty.Name.Contains("of the Father (Savage)", StringComparison.OrdinalIgnoreCase))
                firstFloorName = "Alexander - The Fist of the Father (Savage)";
            else if (duty.Name.Contains("of the Son (Savage)", StringComparison.OrdinalIgnoreCase))
                firstFloorName = "Alexander - The Fist of the Son (Savage)";
            else if (duty.Name.Contains("of the Creator (Savage)", StringComparison.OrdinalIgnoreCase))
                firstFloorName = "Alexander - The Eyes of the Creator (Savage)";

            if (firstFloorName != null &&
                !duty.Name.Equals(firstFloorName, StringComparison.OrdinalIgnoreCase) &&
                byName.TryGetValue(firstFloorName, out var floor1) &&
                (floor1.UnlockQuestChain.Count > 0 || floor1.UnlockNpcLocation != null))
            {
                return floor1;
            }
        }

        return null;
    }

    private static Dictionary<uint, QuestLocationInfo> BuildCustomTalkUnlockNpcIndex(
        ExcelSheet<CustomTalk>? customTalkSheet,
        ExcelSheet<ENpcBase>? enpcBaseSheet,
        ExcelSheet<ENpcResident>? enpcResidents,
        ExcelSheet<Level>? levelSheet,
        Dictionary<uint, List<AetherytePoint>> zoneAetherytes,
        Dictionary<uint, ContentFinderCondition> cfcByInstanceId,
        Dictionary<uint, uint> cfcToInstanceId)
    {
        var result = new Dictionary<uint, QuestLocationInfo>();
        if (customTalkSheet == null || enpcBaseSheet == null || levelSheet == null)
            return result;

        // 1. Scan CustomTalk FIRST to collect only the ~15-25 CustomTalk RowIds that actually unlock PvE duties!
        var ctToInstances = new Dictionary<uint, List<uint>>();
        foreach (var ct in customTalkSheet)
        {
            if (ct.RowId == 0)
                continue;

            foreach (var p in ct.Script)
            {
                var arg = p.ScriptArg;
                if (arg == 0)
                    continue;

                var isKnownCfc = cfcToInstanceId.ContainsKey(arg);
                var isKnownIc = cfcByInstanceId.ContainsKey(arg);
                if (!isKnownCfc && !isKnownIc)
                    continue;

                var ins = p.ScriptInstruction.ExtractText();
                if (string.IsNullOrWhiteSpace(ins))
                    continue;

                uint matchedIc = 0;
                if (isKnownCfc &&
                    (ins.StartsWith("ID_BATTLE_", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("ID_RAID_", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("ID_VVD", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("ID_WEAPON_", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("ID_CHAOTIC_", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("ID_ULTIMATE_", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("ID_CRITERION_", StringComparison.OrdinalIgnoreCase) ||
                     ins.StartsWith("CFC", StringComparison.OrdinalIgnoreCase)))
                {
                    matchedIc = cfcToInstanceId[arg];
                }
                else if (isKnownIc &&
                         (ins.StartsWith("INSTANCE_CONTENT_ID", StringComparison.OrdinalIgnoreCase) ||
                          ins.StartsWith("INSTANCECONTENT", StringComparison.OrdinalIgnoreCase) ||
                          ins.StartsWith("CONTENT_CHECK_RAID", StringComparison.OrdinalIgnoreCase) ||
                          ins.StartsWith("IC_RAID_", StringComparison.OrdinalIgnoreCase) ||
                          ins.StartsWith("INSTANCEDUNGEON", StringComparison.OrdinalIgnoreCase)))
                {
                    matchedIc = arg;
                }

                if (matchedIc > 0)
                {
                    if (!ctToInstances.TryGetValue(ct.RowId, out var list))
                    {
                        list = [];
                        ctToInstances[ct.RowId] = list;
                    }

                    if (!list.Contains(matchedIc))
                        list.Add(matchedIc);
                }
            }
        }

        if (ctToInstances.Count == 0)
            return result;

        // 2. Scan ENpcBase ONLY for those relevant CustomTalk RowIds (using permanent 0x0B EventHandler prefix, no hardcoded upper bound)
        var npcToCustomTalks = new Dictionary<uint, List<uint>>();
        foreach (var npc in enpcBaseSheet)
        {
            if (npc.RowId == 0)
                continue;

            foreach (var dataRef in npc.ENpcData)
            {
                var rowId = dataRef.RowId;
                if ((rowId >> 16) != CustomTalkEventHandlerPrefix || !ctToInstances.ContainsKey(rowId))
                    continue;

                if (!npcToCustomTalks.TryGetValue(npc.RowId, out var ctList))
                {
                    ctList = [];
                    npcToCustomTalks[npc.RowId] = ctList;
                }

                ctList.Add(rowId);
            }
        }

        if (npcToCustomTalks.Count == 0)
            return result;

        // 3. Scan Level ONLY for those ~15-25 NPC IDs (avoids allocating a giant dictionary of every NPC in FFXIV!)
        var resolvedNpcCount = 0;
        var resolvedNpcs = new HashSet<uint>();
        foreach (var lvl in levelSheet)
        {
            if (lvl.Type != 8 || lvl.Territory.RowId == 0)
                continue;

            var npcId = lvl.Object.RowId;
            if (!npcToCustomTalks.TryGetValue(npcId, out var ctList) || !resolvedNpcs.Add(npcId))
                continue;

            var npcLoc = ResolveLevelLocation(lvl, npcId, null, enpcResidents, zoneAetherytes);
            if (npcLoc != null)
            {
                foreach (var ctId in ctList)
                {
                    foreach (var icId in ctToInstances[ctId])
                        result.TryAdd(icId, npcLoc);
                }
            }

            resolvedNpcCount++;
            if (resolvedNpcCount >= npcToCustomTalks.Count)
                break;
        }

        return result;
    }

    private static int ScoreQuestForNameLookup(Quest q)
    {
        var score = 0;
        if (!q.IsRepeatable) score += 300;
        var icon = q.EventIconType.RowId;
        if (icon is 8 or 3) score += 300;
        if (q.IssuerLocation.RowId > 0) score += 100;
        if (q.ClassJobRequired.RowId == 0) score += 40;
        if (q.GrandCompany.RowId == 0) score += 20;
        return score;
    }

    private static int ScoreQuestForDuty(
        ContentFinderCondition cfc,
        Quest q,
        bool isExplicitUnlock,
        int paramIndex,
        int totalInstanceParams)
    {
        var score = 0;
        if (isExplicitUnlock)
            score += 1000;

        score += q.IsRepeatable ? -500 : 300;

        // EventIconType: 8 = Blue Feature Unlock (+), 3 = Main Scenario Quest (MSQ)
        var iconType = q.EventIconType.RowId;
        if (iconType is 8 or 3)
            score += 400;
        else if (iconType == 1)
            score -= 50;

        if (q.Expansion.RowId == cfc.RequiredExVersion.RowId)
            score += 200;

        var qLevel = q.ClassJobLevel.Count > 0 ? (int)q.ClassJobLevel[0] : 0;
        var levelDiff = Math.Abs(qLevel - cfc.ClassJobLevelRequired);
        if (levelDiff == 0) score += 100;
        else if (levelDiff <= 2) score += 60;
        else if (levelDiff <= 5) score += 20;
        else if (levelDiff >= 15) score -= 150;

        if (totalInstanceParams <= 2) score += 120;
        else if (totalInstanceParams >= 4) score -= 250;

        if (q.IssuerLocation.RowId > 0) score += 80;
        score += q.ClassJobRequired.RowId == 0 ? 40 : -100;
        score += q.GrandCompany.RowId == 0 ? 20 : -80;

        score -= paramIndex * 5;
        return score;
    }

    private static RouletteFlags ExtractRouletteFlags(ContentFinderCondition cfc)
    {
        var flags = RouletteFlags.None;
        if (cfc.ExpertRoulette) flags |= RouletteFlags.Expert;
        if (cfc.LevelCapRoulette) flags |= RouletteFlags.LevelCapDungeons;
        if (cfc.HighLevelRoulette) flags |= RouletteFlags.HighLevelDungeons;
        if (cfc.LevelingRoulette) flags |= RouletteFlags.Leveling;
        if (cfc.TrialRoulette) flags |= RouletteFlags.Trials;
        if (cfc.NormalRaidRoulette) flags |= RouletteFlags.NormalRaids;
        if (cfc.AllianceRoulette) flags |= RouletteFlags.AllianceRaids;
        if (cfc.MSQRoulette) flags |= RouletteFlags.MainScenario;
        if (cfc.MentorRoulette) flags |= RouletteFlags.Mentor;
        return flags;
    }

    /// <summary>
    /// Classifies PvE duties structurally first (ContentType, ContentUICategory, AllianceRoulette,
    /// ContentMemberType, InstanceContentType, HighEndDuty) so future 8.0+ duties and non-English
    /// clients classify accurately, with English name tokens as secondary fallback.
    /// </summary>
    private static DutyCategory? ClassifyDuty(ContentFinderCondition cfc, string name, uint instanceContentTypeId)
    {
        var contentTypeId = cfc.ContentType.RowId;
        var uiCatName = cfc.ContentUICategory.ValueNullable?.Name.ExtractText() ?? string.Empty;
        var lower = name.ToLowerInvariant();

        // 1. Ultimate (ContentType 28 is dedicated to Ultimate raids)
        if (contentTypeId == 28 || lower.Contains("(ultimate)"))
            return DutyCategory.Ultimate;

        // 2. Chaotic / Criterion / V&C High-End (ContentType 37 = Chaotic, 30 = V&C Dungeons)
        if (contentTypeId == 37 || lower.Contains("(chaotic)"))
            return DutyCategory.ChaoticOrCriterion;

        if (contentTypeId == 30)
            return cfc.HighEndDuty || lower.Contains("another ") || lower.Contains("(savage)") || lower.Contains("(advanced)")
                ? DutyCategory.ChaoticOrCriterion
                : DutyCategory.Dungeon;

        // 3. Dungeons (ContentType 2)
        if (contentTypeId == 2)
            return DutyCategory.Dungeon;

        // 4. Trials (ContentType 4) — Unreal has InstanceContentType == 17; Extremes sit in "High-end Trials (...)" UICategory
        if (contentTypeId == 4)
        {
            if (cfc.HighEndDuty ||
                instanceContentTypeId == 17 ||
                uiCatName.Contains("High-end Trial", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("(extreme)") ||
                lower.Contains("minstrel's ballad") ||
                lower.Contains("(unreal)"))
            {
                return DutyCategory.Extreme;
            }

            return DutyCategory.Trial;
        }

        // 5. Raids (ContentType 5): distinguish Alliance (24-man), Savage (8-man high-end), and Normal (8-man)
        if (contentTypeId == 5)
        {
            var isAllianceByRole = cfc.ContentMemberType.ValueNullable is { TanksPerParty: 1 } mt &&
                                   (mt.TanksPerParty + mt.HealersPerParty + mt.MeleesPerParty + mt.RangedPerParty) >= 8;
            if (cfc.AllianceRoulette ||
                cfc.QueueMaxPlayers >= 24 ||
                isAllianceByRole ||
                uiCatName.Contains("Alliance", StringComparison.OrdinalIgnoreCase))
            {
                return DutyCategory.AllianceRaid;
            }

            if (cfc.HighEndDuty ||
                uiCatName.Contains("Savage", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("(savage)"))
            {
                return DutyCategory.Savage;
            }

            return DutyCategory.NormalRaid;
        }

        // 6. Any future 8.0+ HighEndDuty content type automatically lands in Chaotic/Criterion rather than being dropped
        if (cfc.HighEndDuty)
            return DutyCategory.ChaoticOrCriterion;

        return null;
    }

    private static List<QuestChainStep> BuildQuestChain(
        uint finalQuestId,
        ExcelSheet<Quest> questSheet,
        ExcelSheet<ENpcResident>? enpcResidents,
        Dictionary<uint, List<AetherytePoint>> zoneAetherytes)
    {
        var reversed = new List<QuestChainStep>();
        var visited = new HashSet<uint>();
        var currentId = finalQuestId;

        for (var depth = 0; depth < MaxQuestChainDepth && currentId > 0 && visited.Add(currentId); depth++)
        {
            if (!questSheet.TryGetRow(currentId, out var q))
                break;

            var qName = q.Name.ExtractText().Trim();
            if (string.IsNullOrWhiteSpace(qName))
                break;

            var isMsq = q.EventIconType.RowId == 3;
            var reqLevel = q.ClassJobLevel.Count > 0 ? q.ClassJobLevel[0] : (ushort)0;
            var location = ResolveQuestIssuerLocation(q, enpcResidents, zoneAetherytes);

            reversed.Add(new QuestChainStep(
                QuestId: q.RowId,
                QuestName: qName,
                RequiredLevel: reqLevel,
                IsMainScenario: isMsq,
                IssuerLocation: location));

            if (isMsq && depth > 0)
                break;

            uint nextPrev = 0;
            foreach (var prevRef in q.PreviousQuest)
            {
                if (prevRef.RowId > 0 && !visited.Contains(prevRef.RowId))
                {
                    nextPrev = prevRef.RowId;
                    break;
                }
            }

            currentId = nextPrev;
        }

        reversed.Reverse();
        return reversed;
    }

    private static QuestLocationInfo? ResolveQuestIssuerLocation(
        Quest quest,
        ExcelSheet<ENpcResident>? enpcResidents,
        Dictionary<uint, List<AetherytePoint>> zoneAetherytes)
    {
        var lvl = quest.IssuerLocation.ValueNullable;
        if (!lvl.HasValue || lvl.Value.Territory.RowId == 0)
            return null;

        return ResolveLevelLocation(
            lvl.Value,
            quest.IssuerStart.RowId,
            quest.PlaceName.ValueNullable?.Name.ExtractText(),
            enpcResidents,
            zoneAetherytes);
    }

    private static QuestLocationInfo? ResolveLevelLocation(
        Level lvl,
        uint npcId,
        string? fallbackZoneName,
        ExcelSheet<ENpcResident>? enpcResidents,
        Dictionary<uint, List<AetherytePoint>> zoneAetherytes)
    {
        if (lvl.Territory.RowId == 0)
            return null;

        var territory = lvl.Territory.ValueNullable;
        var map = lvl.Map.ValueNullable ?? territory?.Map.ValueNullable;
        if (!territory.HasValue || !map.HasValue)
            return null;

        var zoneName = territory.Value.PlaceName.ValueNullable?.Name.ExtractText();
        if (string.IsNullOrWhiteSpace(zoneName))
            zoneName = string.IsNullOrWhiteSpace(fallbackZoneName) ? "Unknown Zone" : fallbackZoneName;

        var effectiveNpcId = npcId > 0 ? npcId : (lvl.Type == 8 ? lvl.Object.RowId : 0u);
        var npcName = (enpcResidents != null && effectiveNpcId > 0 && enpcResidents.TryGetRow(effectiveNpcId, out var res))
            ? CapitalizeFirst(res.Singular.ExtractText())
            : "Objective";
        if (string.IsNullOrWhiteSpace(npcName))
            npcName = effectiveNpcId > 0 ? "Questgiver" : "Objective";

        var (mapX, mapY) = WorldToMapCoordinates(lvl.X, lvl.Z, map.Value.SizeFactor, map.Value.OffsetX, map.Value.OffsetY);
        var assignedAetheryte = territory.Value.Aetheryte;
        var (aetherytesByDistance, aetherytesOutsideZone) = AetheryteLocator.FindForTarget(
            zoneAetherytes,
            territory.Value.RowId,
            lvl.X,
            lvl.Z,
            assignedAetheryte.RowId,
            assignedAetheryte.ValueNullable?.Territory.RowId ?? 0);

        return new QuestLocationInfo(
            NpcId: effectiveNpcId,
            NpcName: npcName,
            ZoneName: zoneName,
            TerritoryId: territory.Value.RowId,
            MapId: map.Value.RowId,
            WorldPosition: new Vector3(lvl.X, lvl.Y, lvl.Z),
            MapX: mapX,
            MapY: mapY,
            AetherytesByDistance: aetherytesByDistance,
            AetherytesOutsideZone: aetherytesOutsideZone);
    }

    private static (float MapX, float MapY) WorldToMapCoordinates(
        float worldX,
        float worldZ,
        ushort sizeFactor,
        short offsetX,
        short offsetY)
    {
        var scale = sizeFactor / 100.0f;
        if (scale <= 0f)
            scale = 1.0f;

        var mapX = (41.0f / scale) * (((worldX + offsetX) * scale + 1024.0f) / 2048.0f) + 1.0f;
        var mapY = (41.0f / scale) * (((worldZ + offsetY) * scale + 1024.0f) / 2048.0f) + 1.0f;
        return (MathF.Round(mapX, 1), MathF.Round(mapY, 1));
    }

    private static string CapitalizeFirst(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
