using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using VisiGate.Models;
using VisiGate.Services;

namespace VisiGate.Windows;

public sealed class MainWindow : Window
{
    private static readonly Vector4 ColorSuccess = new(0.38f, 0.86f, 0.48f, 1.0f);
    private static readonly Vector4 ColorInfo = new(0.45f, 0.78f, 0.98f, 1.0f);
    private static readonly Vector4 ColorWarning = new(0.96f, 0.78f, 0.34f, 1.0f);
    private static readonly Vector4 ColorError = new(0.95f, 0.42f, 0.42f, 1.0f);
    private static readonly Vector4 ColorMuted = new(0.68f, 0.70f, 0.74f, 1.0f);
    private static readonly Vector4 ColorAccent = new(0.95f, 0.82f, 0.46f, 1.0f);
    private static readonly Vector4 ColorUltimate = new(0.84f, 0.56f, 0.98f, 1.0f);

    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly Action openConfigWindow;
    private readonly DutyCatalogService dutyCatalog;
    private readonly LearningIlvlService learningIlvlService;
    private readonly WikiUnlockLookupService wikiLookupService;
    private readonly PlayerProgressService progressService;
    private readonly VisiBiSBridgeService visiBiSBridge;
    private readonly QuestNavigationService navigationService;
    private readonly IClientState clientState;

    // Tab 1: Roulette & Endgame Checklist filters
    private RouletteFlags activeRouletteFilter = RouletteFlags.None;
    private int checklistExpansionId = -2; // -2=All Expansions, -1=Latest, >=0 specific ExVersion
    private int checklistCategoryFilter = 0; // 0=All Endgame/Roulette, 1=Dungeons, 2=Trials, 3=Normal Raids, 4=Alliance Raids, 5=High-End (Sav/Ext/Ult)
    private bool checklistMissingOnly;
    private string checklistSearch = string.Empty;

    // Tab 2: High-End Readiness & Learning iLvl filters
    private int highEndExpansionId = -1; // -1=Latest, -2=All, >=0 specific
    private int highEndCategoryFilter = 0; // 0=All High-End, 1=Savage, 2=Extreme, 3=Ultimate, 4=Chaotic/Criterion
    private int highEndStatusFilter = 0;   // 0=All, 1=Ready Now, 2=Reachable w/ VisiBiS, 3=Needs Unlock
    private string highEndSearch = string.Empty;

    private uint selectedDutyInstanceId;
    private bool showCompletedChainSteps;
    private string? feedbackMessage;
    private bool feedbackIsError;
    private DateTimeOffset feedbackUntilUtc = DateTimeOffset.MinValue;

    // Memoized filtered duty tables (recomputed only when SnapshotVersion or filters/search change)
    private (int Version, RouletteFlags Roulette, int ExId, int Cat, bool MissingOnly, bool ShowCleared, string Search) cachedChecklistKey = (-1, RouletteFlags.None, 0, 0, false, false, string.Empty);
    private List<EvaluatedDuty> cachedChecklistDuties = [];

    private (int Version, int ExId, int Cat, int Status, bool ShowCleared, string Search) cachedHighEndKey = (-1, 0, 0, 0, false, string.Empty);
    private List<EvaluatedDuty> cachedHighEndDuties = [];

    public MainWindow(
        Configuration config,
        Action saveConfig,
        Action openConfigWindow,
        DutyCatalogService dutyCatalog,
        LearningIlvlService learningIlvlService,
        WikiUnlockLookupService wikiLookupService,
        PlayerProgressService progressService,
        VisiBiSBridgeService visiBiSBridge,
        QuestNavigationService navigationService,
        IClientState clientState)
        : base("VisiGate — Endgame Unlock Checklist & Raid Readiness###VisiGate_MainWindow", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.config = config;
        this.saveConfig = saveConfig;
        this.openConfigWindow = openConfigWindow;
        this.dutyCatalog = dutyCatalog;
        this.learningIlvlService = learningIlvlService;
        this.wikiLookupService = wikiLookupService;
        this.progressService = progressService;
        this.visiBiSBridge = visiBiSBridge;
        this.navigationService = navigationService;
        this.clientState = clientState;

        Size = new Vector2(1140, 740);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(840, 520),
            MaximumSize = new Vector2(2560, 1600),
        };

        checklistMissingOnly = config.ChecklistMissingOnlyByDefault;
        highEndExpansionId = config.DefaultExpansionFilter switch
        {
            0 => -2,
            > 0 => config.DefaultExpansionFilter - 1,
            _ => -1,
        };
    }

    public override void OnOpen()
    {
        dutyCatalog.EnsureIndexedAsync();
        learningIlvlService.EnsureOnlineBaselineLoadedAsync();
        navigationService.InvalidateCaches();
        visiBiSBridge.InvalidateAvailabilityCache();
        progressService.SetMainWindowOpen(true);
    }

    public override void OnClose()
    {
        progressService.SetMainWindowOpen(false);
    }

    public override void Draw()
    {
        DrawHeaderBar();
        DrawVisiBiSCompanionStrip();
        DrawFeedbackBanner();
        ImGui.Separator();

        if (!clientState.IsLoggedIn)
        {
            ImGui.Spacing();
            ImGui.TextColored(ColorMuted, "Log in to check your unlocked roulettes, endgame dungeons/trials/raids, and item level readiness.");
            return;
        }

        if (!dutyCatalog.IsReady)
        {
            ImGui.Spacing();
            ImGui.TextColored(ColorMuted, "Indexing FFXIV dungeons, trials, raids, roulettes, and unlock quest chains from Lumina...");
            return;
        }

        using var tabs = ImRaii.TabBar("VisiGate_MainTabs");
        if (!tabs.Success)
            return;

        if (ImGui.BeginTabItem("Roulette & Endgame Checklist###Tab_Checklist"))
        {
            DrawChecklistTab();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("High-End Readiness & Learning iLvl###Tab_HighEnd"))
        {
            DrawHighEndReadinessTab();
            ImGui.EndTabItem();
        }
    }

    private void DrawHeaderBar()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.AlignTextToFramePadding();

        if (clientState.IsLoggedIn)
        {
            ImGui.TextColored(ColorAccent, $"{progressService.CurrentJobAbbreviation} Lv.{progressService.CurrentJobLevel}");
            ImGui.SameLine(0, 10f * scale);
            ImGui.TextUnformatted($"Equipped Avg iLvl: {progressService.AverageItemLevel}");

            if (navigationService.IsLifestreamAvailable())
            {
                ImGui.SameLine(0, 12f * scale);
                ImGui.TextColored(ColorSuccess, "[Lifestream TP]");
            }
        }
        else
        {
            ImGui.TextColored(ColorMuted, "Not logged in");
        }

        var rightWidth = 152f * scale;
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > rightWidth)
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - rightWidth);
        else
            ImGui.SameLine();

        if (ImGui.Button("Refresh", new Vector2(70f * scale, 0)))
            progressService.RequestRefresh();

        ImGui.SameLine();
        if (ImGui.Button("Settings", new Vector2(74f * scale, 0)))
            openConfigWindow();
    }

    private void DrawVisiBiSCompanionStrip()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var hasVisiBiS = visiBiSBridge.IsVisiBiSAvailable();

        if (hasVisiBiS)
        {
            var snap = progressService.LastVisiBiSSnapshot;
            using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.12f, 0.22f, 0.20f, 0.65f));
            using var bar = ImRaii.Child("VisiGate_VisiBiSConnected", new Vector2(0, 32f * scale), true, ImGuiWindowFlags.NoScrollbar);
            if (!bar.Success)
                return;

            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(ColorSuccess, "VisiBiS Linked:");
            ImGui.SameLine(0, 6f * scale);
            if (snap != null && !string.IsNullOrWhiteSpace(snap.SetName))
            {
                var jobMatch = string.IsNullOrEmpty(progressService.CurrentJobAbbreviation) ||
                               snap.JobAbbreviation.Equals(progressService.CurrentJobAbbreviation, StringComparison.OrdinalIgnoreCase);
                if (jobMatch)
                    ImGui.TextUnformatted($"Simulating iLvl upgrades from [{snap.JobAbbreviation}] {snap.SetName} ({snap.Upgrades.Count} upgrades left)");
                else
                    ImGui.TextColored(ColorWarning, $"VisiBiS is viewing {snap.JobAbbreviation} (you're on {progressService.CurrentJobAbbreviation}) — switch VisiBiS to {progressService.CurrentJobAbbreviation} to simulate upgrades.");
            }
            else
            {
                ImGui.TextColored(ColorMuted, "Open a BiS set in VisiBiS to simulate exact upgrades needed for high-end learning iLvl.");
            }

            var btnW = 104f * scale;
            var avail = ImGui.GetContentRegionAvail().X;
            if (avail > btnW)
                ImGui.SameLine(ImGui.GetCursorPosX() + avail - btnW);
            else
                ImGui.SameLine();

            if (ImGui.SmallButton("Open VisiBiS"))
                visiBiSBridge.TryOpenVisiBiS();
        }
        else if (!config.DismissVisiBiSNotice)
        {
            using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.18f, 0.16f, 0.22f, 0.68f));
            using var bar = ImRaii.Child("VisiGate_VisiBiSNotice", new Vector2(0, 32f * scale), true, ImGuiWindowFlags.NoScrollbar);
            if (!bar.Success)
                return;

            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(ColorAccent, "Companion Plugin:");
            ImGui.SameLine(0, 6f * scale);
            ImGui.TextColored(ColorMuted, "Install VisiBiS to simulate exact gear upgrades ('after buying these 2 items you'll meet iLvl for Savage')!");

            var btnW = 68f * scale;
            var avail = ImGui.GetContentRegionAvail().X;
            if (avail > btnW)
                ImGui.SameLine(ImGui.GetCursorPosX() + avail - btnW);
            else
                ImGui.SameLine();

            if (ImGui.SmallButton("Dismiss##VisiBiSDismiss"))
            {
                config.DismissVisiBiSNotice = true;
                saveConfig();
            }
        }
    }

    // =========================================================================
    // TAB 1: ROULETTE & ENDGAME CONTENT CHECKLIST
    // =========================================================================

    private void DrawChecklistTab()
    {
        var scale = ImGuiHelpers.GlobalScale;

        DrawRouletteOverviewCards();
        ImGui.Spacing();
        DrawChecklistFilterBar();
        ImGui.Spacing();

        var filtered = GetFilteredChecklistDuties();
        var detailHeight = 230f * scale;
        var tableHeight = Math.Max(180f * scale, ImGui.GetContentRegionAvail().Y - detailHeight - 10f * scale);

        DrawChecklistTable(filtered, tableHeight);

        ImGui.Spacing();
        var selected = filtered.FirstOrDefault(d => d.Duty.InstanceContentId == selectedDutyInstanceId)
                       ?? filtered.FirstOrDefault();
        if (selected != null)
        {
            selectedDutyInstanceId = selected.Duty.InstanceContentId;
            DrawUnlockGuideDrawer(selected);
        }
    }

    private void DrawRouletteOverviewCards()
    {
        var summaries = progressService.RouletteSummaries;
        if (summaries.Count == 0)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        ImGui.TextColored(ColorMuted, "DUTY ROULETTE UNLOCK OVERVIEW (click any card to filter duties for that roulette):");

        const int cardsPerRow = 4;
        var spacing = 6f * scale;
        var availW = ImGui.GetContentRegionAvail().X;
        var cardW = Math.Max(160f * scale, (availW - spacing * (cardsPerRow - 1)) / cardsPerRow);
        var cardH = 54f * scale;

        for (var i = 0; i < summaries.Count; i++)
        {
            var r = summaries[i];
            if (i % cardsPerRow != 0)
                ImGui.SameLine(0, spacing);

            var isSelected = activeRouletteFilter == r.Flag;
            var bgColor = isSelected
                ? new Vector4(0.20f, 0.34f, 0.50f, 0.90f)
                : (r.IsComplete
                    ? new Vector4(0.11f, 0.22f, 0.16f, 0.72f)
                    : new Vector4(0.22f, 0.17f, 0.13f, 0.72f));

            using var id = ImRaii.PushId($"RouletteCard_{r.Flag}");
            using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, bgColor);
            using var card = ImRaii.Child($"Card_{i}", new Vector2(cardW, cardH), true, ImGuiWindowFlags.NoScrollbar);
            if (card.Success)
            {
                ImGui.TextUnformatted(r.DisplayName);
                var statusColor = r.IsComplete ? ColorSuccess : ColorWarning;
                var statusText = r.IsComplete
                    ? $"Complete ({r.UnlockedDuties}/{r.TotalDuties})"
                    : $"Missing {r.MissingCount} ({r.UnlockedDuties}/{r.TotalDuties})";
                ImGui.TextColored(statusColor, statusText);
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                activeRouletteFilter = isSelected ? RouletteFlags.None : r.Flag;
                if (activeRouletteFilter != RouletteFlags.None)
                    checklistExpansionId = -2; // Show all expansions so nothing in that roulette is hidden!
            }

            if (ImGui.IsItemHovered())
            {
                using var tip = ImRaii.Tooltip();
                ImGui.TextUnformatted($"{r.DisplayName} Roulette");
                ImGui.TextColored(ColorMuted, r.ShortDescription);
                ImGui.TextUnformatted($"Unlocked: {r.UnlockedDuties} / {r.TotalDuties} · Cleared: {r.ClearedDuties}");
                ImGui.TextColored(ColorAccent, isSelected ? "Click to clear roulette filter." : "Click to view duties in this roulette.");
            }
        }
    }

    private void DrawChecklistFilterBar()
    {
        var scale = ImGuiHelpers.GlobalScale;

        if (ImGui.Checkbox("Missing / Locked Only", ref checklistMissingOnly))
        {
            config.ChecklistMissingOnlyByDefault = checklistMissingOnly;
            saveConfig();
        }

        ImGui.SameLine(0, 10f * scale);
        DrawExpansionCombo("##ChecklistEx", ref checklistExpansionId, 155f * scale);

        ImGui.SameLine(0, 8f * scale);
        var catNames = new[] { "All Endgame & Roulettes", "Dungeons", "Trials", "Normal Raids", "Alliance Raids", "High-End (Sav/Ext/Ult)" };
        ImGui.SetNextItemWidth(170f * scale);
        ImGui.Combo("##ChecklistCat", ref checklistCategoryFilter, catNames, catNames.Length);

        if (activeRouletteFilter != RouletteFlags.None)
        {
            ImGui.SameLine(0, 8f * scale);
            using var col = ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.24f, 0.42f, 0.62f, 0.90f));
            if (ImGui.Button($"Roulette: {activeRouletteFilter}  x"))
                activeRouletteFilter = RouletteFlags.None;
        }

        ImGui.SameLine(0, 8f * scale);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##ChecklistSearch", "Search dungeon, trial, or raid...", ref checklistSearch, 64);
    }

    private List<EvaluatedDuty> GetFilteredChecklistDuties()
    {
        var search = checklistSearch.Trim();
        var key = (
            progressService.SnapshotVersion,
            activeRouletteFilter,
            checklistExpansionId,
            checklistCategoryFilter,
            checklistMissingOnly,
            config.ShowClearedDuties,
            search);

        if (key == cachedChecklistKey)
            return cachedChecklistDuties;

        var latestExId = dutyCatalog.Expansions.FirstOrDefault().Id;

        cachedChecklistDuties = progressService.EvaluatedDuties
            .Where(d =>
            {
                if (checklistMissingOnly && d.IsUnlocked)
                    return false;
                if (!config.ShowClearedDuties && d.IsCleared && !checklistMissingOnly)
                    return false;

                if (activeRouletteFilter != RouletteFlags.None && (d.Duty.Roulettes & activeRouletteFilter) == 0)
                    return false;

                // When no specific roulette is active, keep the checklist focused on Endgame/Level-Cap + High-End content
                if (activeRouletteFilter == RouletteFlags.None && checklistCategoryFilter == 0 && !d.Duty.IsLevelCapContent)
                    return false;

                if (checklistExpansionId == -1 && d.Duty.ExpansionId != latestExId)
                    return false;
                if (checklistExpansionId >= 0 && d.Duty.ExpansionId != (uint)checklistExpansionId)
                    return false;

                var catOk = checklistCategoryFilter switch
                {
                    1 => d.Duty.Category == DutyCategory.Dungeon,
                    2 => d.Duty.Category == DutyCategory.Trial,
                    3 => d.Duty.Category == DutyCategory.NormalRaid,
                    4 => d.Duty.Category == DutyCategory.AllianceRaid,
                    5 => d.Duty.IsHighEnd,
                    _ => true,
                };
                if (!catOk)
                    return false;

                if (!string.IsNullOrEmpty(search) &&
                    !d.Duty.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
                    return false;

                return true;
            })
            // Put locked/missing items right at the top when viewing mixed status so gaps stand out immediately!
            .OrderBy(d => d.IsUnlocked ? 1 : 0)
            .ThenByDescending(d => d.Duty.ExpansionId)
            .ThenByDescending(d => d.Duty.RequiredJobLevel)
            .ThenBy(d => d.Duty.Category)
            .ThenBy(d => d.Duty.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        cachedChecklistKey = key;
        return cachedChecklistDuties;
    }

    private void DrawChecklistTable(List<EvaluatedDuty> duties, float height)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var rowHeight = 26f * scale;
        const ImGuiTableFlags flags =
            ImGuiTableFlags.RowBg |
            ImGuiTableFlags.BordersInnerH |
            ImGuiTableFlags.Resizable |
            ImGuiTableFlags.ScrollY |
            ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("VisiGate_ChecklistTable", 7, flags, new Vector2(0, height));
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Duty", ImGuiTableColumnFlags.WidthStretch, 2.0f);
        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 86f * scale);
        ImGui.TableSetupColumn("Lv / iLvl", ImGuiTableColumnFlags.WidthFixed, 76f * scale);
        ImGui.TableSetupColumn("Roulettes", ImGuiTableColumnFlags.WidthStretch, 1.15f);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 92f * scale);
        ImGui.TableSetupColumn("How to Unlock / Quest Log", ImGuiTableColumnFlags.WidthStretch, 2.3f);
        ImGui.TableSetupColumn("Go", ImGuiTableColumnFlags.WidthFixed, 102f * scale);
        ImGui.TableHeadersRow();

        var clipper = new ImGuiListClipper();
        clipper.Begin(duties.Count, rowHeight);
        try
        {
            while (clipper.Step())
            {
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                {
                    var item = duties[i];
                    var isSelected = item.Duty.InstanceContentId == selectedDutyInstanceId;
                    ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                    using var rowId = ImRaii.PushId($"Chk_{item.Duty.InstanceContentId}");

                    ImGui.TableSetColumnIndex(0);
                    if (ImGui.Selectable(item.Duty.Name, isSelected))
                        SelectDuty(item);

                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextColored(GetCategoryColor(item.Duty.Category), GetCategoryLabel(item.Duty.Category));

                    ImGui.TableSetColumnIndex(2);
                    var lvStr = item.Duty.RequiredItemLevel > 0
                        ? $"Lv.{item.Duty.RequiredJobLevel} / {item.Duty.RequiredItemLevel}"
                        : $"Lv.{item.Duty.RequiredJobLevel}";
                    ImGui.TextColored(item.ItemLevelShortfall == 0 ? ColorMuted : ColorWarning, lvStr);

                    ImGui.TableSetColumnIndex(3);
                    ImGui.TextColored(ColorMuted, FormatRouletteTags(item.Duty.Roulettes));

                    ImGui.TableSetColumnIndex(4);
                    DrawDutyStatusBadge(item);

                    ImGui.TableSetColumnIndex(5);
                    DrawHowToUnlockCell(item);

                    ImGui.TableSetColumnIndex(6);
                    if (item.GetActionableNavigationTarget() is { } nav)
                    {
                        DrawQuestNavButtons(nav.Location, nav.Label, $"Chk_{item.Duty.InstanceContentId}", compact: true);
                    }
                    else if (!item.IsUnlocked)
                    {
                        if (ImGui.SmallButton($"Wiki##ChkWiki_{item.Duty.InstanceContentId}"))
                        {
                            var ok = wikiLookupService.TryOpenWikiInBrowser(item.Duty.Name, out var msg);
                            ShowFeedback(msg, !ok);
                        }
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip($"Open ConsoleGamesWiki page for {item.Duty.Name}.");
                    }
                    else
                    {
                        ImGui.TextColored(ColorMuted, "—");
                    }
                }
            }
        }
        finally
        {
            clipper.End();
        }
    }

    private void SelectDuty(EvaluatedDuty item)
    {
        if (selectedDutyInstanceId != item.Duty.InstanceContentId)
        {
            selectedDutyInstanceId = item.Duty.InstanceContentId;
            showCompletedChainSteps = false;
            if (item.WikiInfo == null && config.EnableWikiUnlockLookups && item.QuestChain.Count == 0)
                wikiLookupService.RequestLookupAsync(item.Duty.Name);
        }
    }

    private static void DrawDutyStatusBadge(EvaluatedDuty item)
    {
        if (item.ActiveQuestInLog is { IsReadyToTurnIn: true })
        {
            ImGui.TextColored(ColorSuccess, "Turn In Quest");
        }
        else if (item.ActiveQuestInLog != null && !item.IsCleared)
        {
            ImGui.TextColored(ColorInfo, "In Quest Log");
        }
        else if (item.IsCleared)
        {
            ImGui.TextColored(ColorSuccess, "Cleared");
        }
        else if (item.IsUnlocked)
        {
            ImGui.TextColored(ColorInfo, "Unlocked");
        }
        else
        {
            ImGui.TextColored(ColorError, "Missing");
        }
    }

    private void DrawHowToUnlockCell(EvaluatedDuty item)
    {
        string text;
        Vector4 color;
        string? tooltip = null;

        if (item.ActiveQuestInLog is { } active)
        {
            if (active.IsReadyToTurnIn)
            {
                text = string.IsNullOrWhiteSpace(active.ActiveObjectiveText)
                    ? $"Turn in: {active.Step.QuestName}"
                    : $"Turn in: {active.Step.QuestName} — {active.ActiveObjectiveText}";
                color = ColorSuccess;
            }
            else
            {
                text = string.IsNullOrWhiteSpace(active.ActiveObjectiveText)
                    ? $"In Log: {active.Step.QuestName}"
                    : $"In Log: {active.Step.QuestName} — {active.ActiveObjectiveText}";
                color = ColorInfo;
            }

            tooltip = active.BestLocation != null
                ? $"{text}\nLocation: {active.BestLocation.ShortLocation}"
                : text;
        }
        else if (item.IsUnlocked)
        {
            text = item.IsCleared ? "Cleared" : "Unlocked (Ready to queue)";
            color = item.IsCleared ? ColorSuccess : ColorInfo;
        }
        else if (item.NextQuestToPickUp is { } next)
        {
            var q = next.Step;
            var locStr = q.IssuerLocation != null ? $" ({q.IssuerLocation.ZoneName})" : string.Empty;
            text = $"Pick Up: {q.QuestName}{locStr}";
            color = ColorAccent;
            tooltip = q.IssuerLocation != null
                ? $"Next unlock quest: {q.QuestName}\nQuestgiver: {q.IssuerLocation.ShortLocation}"
                : $"Next unlock quest: {q.QuestName}";
        }
        else if (item.Duty.UnlockNpcLocation is { } npcLoc)
        {
            if (!item.PrerequisiteCleared && !string.IsNullOrWhiteSpace(item.Duty.PrerequisiteInstanceName))
            {
                text = $"Clear {item.Duty.PrerequisiteInstanceName}, then talk to {npcLoc.NpcName}";
                color = ColorWarning;
            }
            else
            {
                text = $"Talk to {npcLoc.NpcName} ({npcLoc.ZoneName})";
                color = ColorAccent;
            }

            tooltip = $"{text}\nNPC: {npcLoc.ShortLocation}";
            if (!string.IsNullOrWhiteSpace(item.WikiInfo?.UnlockRequirementText))
                tooltip += $"\nWiki: {item.WikiInfo.UnlockRequirementText}";
        }
        else if (!string.IsNullOrWhiteSpace(item.WikiInfo?.UnlockRequirementText))
        {
            text = $"Wiki: {item.WikiInfo.UnlockRequirementText}";
            color = ColorAccent;
            tooltip = text;
        }
        else if (!item.PrerequisiteCleared && !string.IsNullOrWhiteSpace(item.Duty.PrerequisiteInstanceName))
        {
            text = $"Clear: {item.Duty.PrerequisiteInstanceName}";
            color = ColorWarning;
        }
        else if (wikiLookupService.IsLookupInFlight(item.Duty.Name))
        {
            text = "Looking up unlock on Wiki...";
            color = ColorMuted;
        }
        else
        {
            text = "Open Wiki guide for unlock details";
            color = ColorMuted;
        }

        ImGui.TextColored(color, text);
        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered())
        {
            using var tip = ImRaii.Tooltip();
            ImGui.PushTextWrapPos(380f * ImGuiHelpers.GlobalScale);
            ImGui.TextWrapped(tooltip);
            ImGui.PopTextWrapPos();
        }
    }

    private void DrawUnlockGuideDrawer(EvaluatedDuty selected)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using var drawer = ImRaii.Child("VisiGate_UnlockDrawer", Vector2.Zero, true);
        if (!drawer.Success)
            return;

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(ColorAccent, selected.Duty.Name);
        ImGui.SameLine(0, 10f * scale);
        ImGui.TextColored(ColorMuted, $"{selected.Duty.ExpansionName} · {GetCategoryLabel(selected.Duty.Category)} · Lv.{selected.Duty.RequiredJobLevel} / Min iLvl {selected.Duty.RequiredItemLevel}");
        ImGui.SameLine(0, 10f * scale);
        if (selected.ActiveQuestInLog is { IsReadyToTurnIn: true })
            ImGui.TextColored(ColorSuccess, "[Quest Ready to Turn In]");
        else if (selected.ActiveQuestInLog != null)
            ImGui.TextColored(ColorInfo, "[In Quest Log]");
        else if (selected.IsCleared)
            ImGui.TextColored(ColorSuccess, "[Cleared]");
        else if (selected.IsUnlocked)
            ImGui.TextColored(ColorInfo, "[Unlocked]");
        else
            ImGui.TextColored(ColorError, "[Not Unlocked Yet]");

        DrawWikiActionButtonsRight(selected, "Drawer");
        ImGui.Separator();
        DrawQuestChainBody(selected);
    }

    // =========================================================================
    // TAB 2: HIGH-END READINESS & RECOMMENDED LEARNING iLVL
    // =========================================================================

    private void DrawHighEndReadinessTab()
    {
        var scale = ImGuiHelpers.GlobalScale;

        DrawHighEndFilterBar();
        ImGui.Spacing();

        var filtered = GetFilteredHighEndDuties();
        var detailHeight = 235f * scale;
        var tableHeight = Math.Max(180f * scale, ImGui.GetContentRegionAvail().Y - detailHeight - 10f * scale);

        DrawHighEndTable(filtered, tableHeight);

        ImGui.Spacing();
        var selected = filtered.FirstOrDefault(d => d.Duty.InstanceContentId == selectedDutyInstanceId)
                       ?? filtered.FirstOrDefault();
        if (selected != null)
        {
            selectedDutyInstanceId = selected.Duty.InstanceContentId;
            DrawHighEndDetailPanel(selected);
        }
    }

    private void DrawHighEndFilterBar()
    {
        var scale = ImGuiHelpers.GlobalScale;

        DrawExpansionCombo("##HighEndEx", ref highEndExpansionId, 165f * scale);

        ImGui.SameLine(0, 8f * scale);
        var catLabels = new[] { "All High-End", "Savage", "Extreme", "Ultimate", "Chaotic / Criterion" };
        ImGui.SetNextItemWidth(145f * scale);
        ImGui.Combo("##HighEndCat", ref highEndCategoryFilter, catLabels, catLabels.Length);

        ImGui.SameLine(0, 8f * scale);
        var statusLabels = new[] { "All Statuses", "Ready Now", "Reachable w/ VisiBiS", "Needs Unlock" };
        ImGui.SetNextItemWidth(155f * scale);
        ImGui.Combo("##HighEndStatus", ref highEndStatusFilter, statusLabels, statusLabels.Length);

        ImGui.SameLine(0, 8f * scale);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##HighEndSearch", "Search Savage, Extreme, or Ultimate...", ref highEndSearch, 64);
    }

    private List<EvaluatedDuty> GetFilteredHighEndDuties()
    {
        var search = highEndSearch.Trim();
        var key = (
            progressService.SnapshotVersion,
            highEndExpansionId,
            highEndCategoryFilter,
            highEndStatusFilter,
            config.ShowClearedDuties,
            search);

        if (key == cachedHighEndKey)
            return cachedHighEndDuties;

        var latestExId = dutyCatalog.Expansions.FirstOrDefault().Id;

        cachedHighEndDuties = progressService.EvaluatedDuties
            .Where(d =>
            {
                if (!d.Duty.IsHighEnd)
                    return false;
                if (!config.ShowClearedDuties && d.IsCleared)
                    return false;
                if (highEndExpansionId == -1 && d.Duty.ExpansionId != latestExId)
                    return false;
                if (highEndExpansionId >= 0 && d.Duty.ExpansionId != (uint)highEndExpansionId)
                    return false;

                var catOk = highEndCategoryFilter switch
                {
                    1 => d.Duty.Category == DutyCategory.Savage,
                    2 => d.Duty.Category == DutyCategory.Extreme,
                    3 => d.Duty.Category == DutyCategory.Ultimate,
                    4 => d.Duty.Category == DutyCategory.ChaoticOrCriterion,
                    _ => true,
                };
                if (!catOk)
                    return false;

                var statusOk = highEndStatusFilter switch
                {
                    1 => d.Readiness == DutyReadinessStatus.ReadyNow,
                    2 => d.Readiness == DutyReadinessStatus.ReachableWithUpgrades ||
                         (d.LearningItemLevelShortfall > 0 && d.LearningUpgradeSimulation is { CanReachTarget: true }),
                    3 => !d.IsUnlocked,
                    _ => true,
                };
                if (!statusOk)
                    return false;

                if (!string.IsNullOrEmpty(search) &&
                    !d.Duty.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
                    return false;

                return true;
            })
            .ToList();

        cachedHighEndKey = key;
        return cachedHighEndDuties;
    }

    private void DrawHighEndTable(List<EvaluatedDuty> duties, float height)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var rowHeight = 26f * scale;
        const ImGuiTableFlags flags =
            ImGuiTableFlags.RowBg |
            ImGuiTableFlags.BordersInnerH |
            ImGuiTableFlags.Resizable |
            ImGuiTableFlags.ScrollY |
            ImGuiTableFlags.SizingStretchProp;

        using var table = ImRaii.Table("VisiGate_HighEndTable", 7, flags, new Vector2(0, height));
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Duty", ImGuiTableColumnFlags.WidthStretch, 2.1f);
        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 86f * scale);
        ImGui.TableSetupColumn("Min iLvl", ImGuiTableColumnFlags.WidthFixed, 62f * scale);
        ImGui.TableSetupColumn("Rec. Learn", ImGuiTableColumnFlags.WidthFixed, 76f * scale);
        ImGui.TableSetupColumn("Unlock", ImGuiTableColumnFlags.WidthFixed, 86f * scale);
        ImGui.TableSetupColumn("Readiness & VisiBiS Upgrade Path", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("Unlock TP", ImGuiTableColumnFlags.WidthFixed, 102f * scale);
        ImGui.TableHeadersRow();

        var clipper = new ImGuiListClipper();
        clipper.Begin(duties.Count, rowHeight);
        try
        {
            while (clipper.Step())
            {
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                {
                    var item = duties[i];
                    var isSelected = item.Duty.InstanceContentId == selectedDutyInstanceId;
                    ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                    using var rowId = ImRaii.PushId($"HE_{item.Duty.InstanceContentId}");

                    ImGui.TableSetColumnIndex(0);
                    if (ImGui.Selectable(item.Duty.Name, isSelected))
                        SelectDuty(item);

                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextColored(GetCategoryColor(item.Duty.Category), GetCategoryLabel(item.Duty.Category));

                    ImGui.TableSetColumnIndex(2);
                    ImGui.TextColored(
                        item.ItemLevelShortfall == 0 ? ColorSuccess : ColorWarning,
                        item.Duty.RequiredItemLevel > 0 ? $"iLvl {item.Duty.RequiredItemLevel}" : $"Lv.{item.Duty.RequiredJobLevel}");

                    ImGui.TableSetColumnIndex(3);
                    var recIlvl = item.LearningRecommendation.RecommendedLearningItemLevel;
                    ImGui.TextColored(
                        item.LearningItemLevelShortfall == 0 ? ColorSuccess : ColorInfo,
                        recIlvl > 0 ? $"iLvl {recIlvl}" : "—");
                    if (ImGui.IsItemHovered())
                    {
                        using var tip = ImRaii.Tooltip();
                        ImGui.TextColored(ColorAccent, $"Recommended Learning iLvl: {recIlvl}");
                        ImGui.TextColored(ColorMuted, $"Source: {item.LearningRecommendation.SourceLabel}");
                        ImGui.PushTextWrapPos(320f * scale);
                        ImGui.TextWrapped(item.LearningRecommendation.AdviceNote);
                        ImGui.PopTextWrapPos();
                    }

                    ImGui.TableSetColumnIndex(4);
                    DrawDutyStatusBadge(item);

                    ImGui.TableSetColumnIndex(5);
                    DrawHighEndReadinessCell(item);

                    ImGui.TableSetColumnIndex(6);
                    if (item.GetActionableNavigationTarget() is { } nav)
                    {
                        DrawQuestNavButtons(nav.Location, nav.Label, $"HE_{item.Duty.InstanceContentId}", compact: true);
                    }
                    else if (!item.IsUnlocked)
                    {
                        if (ImGui.SmallButton($"Wiki##HEWiki_{item.Duty.InstanceContentId}"))
                        {
                            var ok = wikiLookupService.TryOpenWikiInBrowser(item.Duty.Name, out var msg);
                            ShowFeedback(msg, !ok);
                        }
                    }
                    else
                    {
                        ImGui.TextColored(ColorMuted, "—");
                    }
                }
            }
        }
        finally
        {
            clipper.End();
        }
    }

    private static void DrawHighEndReadinessCell(EvaluatedDuty item)
    {
        if (item.CurrentJobLevel < item.Duty.RequiredJobLevel)
        {
            ImGui.TextColored(ColorError, $"Need Lv.{item.Duty.RequiredJobLevel}");
            return;
        }

        if (item.ItemLevelShortfall == 0 && item.LearningItemLevelShortfall == 0)
        {
            ImGui.TextColored(item.IsUnlocked ? ColorSuccess : ColorWarning,
                item.IsUnlocked ? "Ready to learn & prog!" : "iLvl ready — needs unlock");
            return;
        }

        if (item.ItemLevelShortfall == 0 && item.LearningItemLevelShortfall > 0)
        {
            if (item.LearningUpgradeSimulation is { CanReachTarget: true } lsim)
            {
                var c = lsim.RequiredUpgrades.Count;
                ImGui.TextColored(ColorInfo, $"Can enter now · +{c} upgrade{(c == 1 ? "" : "s")} for rec. learning iLvl {lsim.TargetItemLevel}");
            }
            else
            {
                ImGui.TextColored(ColorInfo, $"Can enter now (+{item.LearningItemLevelShortfall} iLvl for rec. learning)");
            }

            return;
        }

        if (item.EntryUpgradeSimulation is { CanReachTarget: true } esim)
        {
            var c = esim.RequiredUpgrades.Count;
            var slots = string.Join(" + ", esim.RequiredUpgrades.Take(2).Select(u => u.Slot));
            if (c > 2)
                slots += $" +{c - 2}";
            ImGui.TextColored(ColorInfo, $"After {c} VisiBiS upgrade{(c == 1 ? "" : "s")} ({slots}) -> iLvl {esim.ProjectedAverageItemLevel}");
            return;
        }

        ImGui.TextColored(ColorWarning, $"Need +{item.ItemLevelShortfall} avg iLvl to enter");
    }

    private void DrawHighEndDetailPanel(EvaluatedDuty selected)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var halfWidth = (ImGui.GetContentRegionAvail().X - 8f * scale) * 0.5f;

        using (var left = ImRaii.Child("VisiGate_HEDetailLeft", new Vector2(halfWidth, 0), true))
        {
            if (left.Success)
            {
                var rec = selected.LearningRecommendation;
                ImGui.TextColored(ColorAccent, selected.Duty.Name);
                ImGui.TextColored(ColorMuted, $"{selected.Duty.ExpansionName} · Min Entry: iLvl {rec.MinEntryItemLevel} · Rec. Learning: iLvl {rec.RecommendedLearningItemLevel} ({rec.SourceLabel})");
                ImGui.Separator();

                ImGui.TextWrapped(rec.AdviceNote);
                ImGui.Spacing();

                if (selected.ItemLevelShortfall == 0 && selected.LearningItemLevelShortfall == 0)
                {
                    ImGui.TextColored(ColorSuccess, $"Your avg iLvl ({selected.CurrentAverageItemLevel}) meets both Min Entry ({rec.MinEntryItemLevel}) and Recommended Learning ({rec.RecommendedLearningItemLevel})!");
                }
                else
                {
                    var activeSim = selected.LearningUpgradeSimulation ?? selected.EntryUpgradeSimulation;
                    if (activeSim != null)
                    {
                        ImGui.TextColored(activeSim.CanReachTarget ? ColorInfo : ColorWarning, activeSim.SummaryText);
                        foreach (var upg in activeSim.RequiredUpgrades)
                        {
                            var relicTag = upg.IsLongTermRelic ? " [Relic]" : string.Empty;
                            ImGui.BulletText($"{upg.Slot}: {upg.BisItemName} (iLvl {upg.CurrentItemLevel} -> {upg.BisItemLevel}, +{upg.ItemLevelDelta}){relicTag}");
                        }

                        ImGui.Spacing();
                        if (ImGui.SmallButton("Open Upgrade & Meld Plan in VisiBiS"))
                            visiBiSBridge.TryOpenVisiBiS();
                    }
                    else if (visiBiSBridge.IsVisiBiSAvailable())
                    {
                        ImGui.TextWrapped($"Open a {progressService.CurrentJobAbbreviation} BiS set in VisiBiS to see the exact upgrades needed to reach iLvl {rec.RecommendedLearningItemLevel}.");
                        if (ImGui.SmallButton("Open VisiBiS"))
                            visiBiSBridge.TryOpenVisiBiS();
                    }
                    else
                    {
                        ImGui.TextWrapped($"Install the VisiBiS companion plugin to simulate which BiS upgrades & melds will bring you from iLvl {selected.CurrentAverageItemLevel} to iLvl {rec.RecommendedLearningItemLevel}.");
                    }
                }
            }
        }

        ImGui.SameLine(0, 8f * scale);

        using (var right = ImRaii.Child("VisiGate_HEDetailRight", Vector2.Zero, true))
        {
            if (right.Success)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(ColorAccent, "UNLOCK GUIDE & QUEST LOG");
                ImGui.SameLine(0, 10f * scale);
                if (selected.ActiveQuestInLog is { IsReadyToTurnIn: true })
                    ImGui.TextColored(ColorSuccess, "[Turn In Quest]");
                else if (selected.ActiveQuestInLog != null)
                    ImGui.TextColored(ColorInfo, "[In Quest Log]");
                else if (selected.IsCleared)
                    ImGui.TextColored(ColorSuccess, "[Cleared]");
                else if (selected.IsUnlocked)
                    ImGui.TextColored(ColorInfo, "[Unlocked]");
                else
                    ImGui.TextColored(ColorError, "[Locked]");

                DrawWikiActionButtonsRight(selected, "HE");
                ImGui.Separator();
                DrawQuestChainBody(selected);
            }
        }
    }

    private void DrawWikiActionButtonsRight(EvaluatedDuty selected, string idScope)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var showLookupBtn = config.EnableWikiUnlockLookups &&
                            (selected.WikiInfo == null || !selected.WikiInfo.HasUsefulData);
        var btnWidth = showLookupBtn ? 168f * scale : 80f * scale;
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > btnWidth)
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - btnWidth);
        else
            ImGui.SameLine();

        if (showLookupBtn)
        {
            var busy = wikiLookupService.IsLookupInFlight(selected.Duty.Name);
            using (ImRaii.Disabled(busy))
            {
                if (ImGui.SmallButton(busy ? $"Checking...##WikiChk_{idScope}" : $"Check Wiki##WikiChk_{idScope}"))
                    wikiLookupService.RequestLookupAsync(selected.Duty.Name, forceRefresh: true);
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Query ConsoleGamesWiki for unlock quest & prerequisite details.");
            ImGui.SameLine(0, 4f * scale);
        }

        if (ImGui.SmallButton($"Open Wiki##WikiOpen_{idScope}"))
        {
            var ok = wikiLookupService.TryOpenWikiInBrowser(selected.Duty.Name, out var msg);
            ShowFeedback(msg, !ok);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Open {selected.Duty.Name} on FFXIV ConsoleGamesWiki in your browser.");
    }

    private void DrawQuestChainBody(EvaluatedDuty selected)
    {
        var scale = ImGuiHelpers.GlobalScale;

        // 1. Live Quest Log Banner (highlights if the player already accepted this unlock/prereq quest!)
        if (selected.ActiveQuestInLog is { } active)
        {
            var bannerBg = active.IsReadyToTurnIn
                ? new Vector4(0.12f, 0.27f, 0.17f, 0.80f)
                : new Vector4(0.12f, 0.22f, 0.32f, 0.80f);

            using (ImRaii.PushColor(ImGuiCol.ChildBg, bannerBg))
            using (var box = ImRaii.Child($"VisiGate_QuestLogBanner_{selected.Duty.InstanceContentId}", new Vector2(0, 0), true, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar))
            {
                if (box.Success)
                {
                    if (active.IsReadyToTurnIn)
                    {
                        ImGui.TextColored(ColorSuccess, $"IN YOUR QUEST LOG (Ready to Turn In): {active.Step.QuestName}");
                    }
                    else
                    {
                        ImGui.TextColored(ColorInfo, $"IN YOUR QUEST LOG: {active.Step.QuestName}");
                    }

                    if (!string.IsNullOrWhiteSpace(active.ActiveObjectiveText))
                        ImGui.TextWrapped($"Current Objective: {active.ActiveObjectiveText}");
                    else if (selected.IsUnlocked && !selected.IsCleared)
                        ImGui.TextWrapped("This duty is already unlocked in Duty Finder — clear it to finish this quest!");

                    if (active.BestLocation is { } activeLoc)
                    {
                        ImGui.TextColored(ColorMuted, $"Location: {activeLoc.ShortLocation}");
                        ImGui.SameLine(0, 8f * scale);
                        DrawQuestNavButtons(activeLoc, active.Step.QuestName, $"Active_{selected.Duty.InstanceContentId}", compact: false);
                    }
                }
            }

            ImGui.Spacing();
        }

        // 2. Prerequisite Duty status (if applicable)
        if (selected.Duty.PrerequisiteInstanceId.HasValue && !string.IsNullOrWhiteSpace(selected.Duty.PrerequisiteInstanceName))
        {
            var pColor = selected.PrerequisiteCleared ? ColorSuccess : ColorWarning;
            var pState = selected.PrerequisiteCleared ? "Cleared" : "Must clear first";
            ImGui.TextColored(pColor, $"Prerequisite Duty: {selected.Duty.PrerequisiteInstanceName} ({pState})");
            ImGui.Spacing();
        }

        // 3. Quest Chain steps (with collapsible earlier completed quests for long multi-tier raid chains!)
        if (selected.QuestChain.Count > 0)
        {
            if (selected.QuestChainFromWiki)
                ImGui.TextColored(ColorMuted, "Prerequisite quest chain matched via ConsoleGamesWiki -> Lumina:");

            var firstIncompleteIdx = -1;
            for (var i = 0; i < selected.QuestChain.Count; i++)
            {
                if (selected.QuestChain[i].State != QuestStepState.Completed)
                {
                    firstIncompleteIdx = i;
                    break;
                }
            }

            var startIdx = 0;
            if (!showCompletedChainSteps && firstIncompleteIdx > 3)
            {
                var hiddenCount = firstIncompleteIdx - 1;
                if (ImGui.SmallButton($"Show {hiddenCount} completed earlier quests##ShowPrev_{selected.Duty.InstanceContentId}"))
                    showCompletedChainSteps = true;
                startIdx = hiddenCount;
            }
            else if (showCompletedChainSteps && firstIncompleteIdx > 3)
            {
                if (ImGui.SmallButton($"Hide completed earlier quests##HidePrev_{selected.Duty.InstanceContentId}"))
                    showCompletedChainSteps = false;
            }

            for (var i = startIdx; i < selected.QuestChain.Count; i++)
            {
                var step = selected.QuestChain[i];
                var (stateColor, stateTag) = step.State switch
                {
                    QuestStepState.Completed => (ColorSuccess, "Done"),
                    QuestStepState.Accepted when step.IsReadyToTurnIn => (ColorSuccess, "Turn In"),
                    QuestStepState.Accepted => (ColorInfo, "In Quest Log"),
                    QuestStepState.AvailableNext => (ColorAccent, "Pick Up Next"),
                    QuestStepState.Locked => (ColorMuted, "Locked"),
                    _ => (ColorMuted, "?"),
                };

                ImGui.TextColored(stateColor, $"{i + 1}. [{stateTag}] {step.Step.QuestName}");
                if (step.Step.IsMainScenario)
                {
                    ImGui.SameLine(0, 6f * scale);
                    ImGui.TextColored(ColorMuted, "(MSQ)");
                }

                if (step.State == QuestStepState.Accepted && !string.IsNullOrWhiteSpace(step.ActiveObjectiveText))
                {
                    ImGui.Indent(16f * scale);
                    ImGui.TextColored(ColorInfo, $"Objective: {step.ActiveObjectiveText}");
                    ImGui.Unindent(16f * scale);
                }

                if (step.BestLocation is { } loc && step.State is QuestStepState.AvailableNext or QuestStepState.Accepted)
                {
                    ImGui.Indent(16f * scale);
                    var locPrefix = step.State == QuestStepState.Accepted ? "Target" : "Questgiver";
                    ImGui.TextColored(ColorInfo, $"{locPrefix}: {loc.ShortLocation}");
                    ImGui.SameLine(0, 8f * scale);
                    DrawQuestNavButtons(loc, step.Step.QuestName, $"Chain_{selected.Duty.InstanceContentId}_{i}", compact: false);
                    ImGui.Unindent(16f * scale);
                }
            }
        }

        // 4. CustomTalk Unlock NPC (e.g. Gabbro, Wandering Minstrel, Nemjiji, Lewrey, Osmon, Warmachina Fanatic)
        if (selected.Duty.UnlockNpcLocation is { } npcLoc)
        {
            if (selected.QuestChain.Count > 0)
                ImGui.Spacing();

            var npcHeader = selected.QuestChain.Count > 0
                ? $"Final Step — Unlock NPC: Speak with {npcLoc.NpcName} ({npcLoc.ZoneName} {npcLoc.FormattedCoordinates})"
                : $"Unlock NPC: Speak with {npcLoc.NpcName} — {npcLoc.ZoneName} ({npcLoc.FormattedCoordinates})";

            ImGui.TextColored(selected.IsUnlocked ? ColorSuccess : ColorAccent, npcHeader);
            if (!selected.IsUnlocked)
            {
                ImGui.Indent(16f * scale);
                DrawQuestNavButtons(npcLoc, $"Unlock {selected.Duty.Name}", $"Npc_{selected.Duty.InstanceContentId}", compact: false);
                ImGui.Unindent(16f * scale);
            }
        }

        // 5. Wiki Unlock Requirement Note (adds human-readable requirements from ConsoleGamesWiki)
        if (!string.IsNullOrWhiteSpace(selected.WikiInfo?.UnlockRequirementText))
        {
            if (selected.QuestChain.Count > 0 || selected.Duty.UnlockNpcLocation != null)
                ImGui.Spacing();

            ImGui.TextColored(ColorMuted, "ConsoleGamesWiki Unlock Note:");
            ImGui.SameLine(0, 6f * scale);
            ImGui.TextWrapped(selected.WikiInfo.UnlockRequirementText);
        }

        // 6. Fallback only when truly nothing was found in Lumina OR Wiki
        if (selected.QuestChain.Count == 0 &&
            selected.Duty.UnlockNpcLocation == null &&
            string.IsNullOrWhiteSpace(selected.WikiInfo?.UnlockRequirementText))
        {
            if (selected.IsUnlocked)
            {
                ImGui.TextColored(ColorSuccess, "This duty is unlocked and available in your Duty Finder.");
            }
            else if (wikiLookupService.IsLookupInFlight(selected.Duty.Name))
            {
                ImGui.TextColored(ColorInfo, "Checking ConsoleGamesWiki for unlock requirements...");
            }
            else
            {
                ImGui.TextWrapped("No unlock quest was returned by Lumina or the wiki cache for this duty (it may be a special event or unlock automatically with its raid tier). Use 'Open Wiki' above for the full guide.");
            }
        }
    }

    private void DrawExpansionCombo(string id, ref int selectedExId, float width)
    {
        var exList = dutyCatalog.Expansions;
        var current = selectedExId;
        var label = current switch
        {
            -1 => exList.Count > 0 ? $"Latest ({exList[0].Name})" : "Latest Expansion",
            -2 => "All Expansions",
            _ => exList.FirstOrDefault(e => e.Id == (uint)current).Name ?? "Expansion",
        };

        ImGui.SetNextItemWidth(width);
        using var combo = ImRaii.Combo(id, label);
        if (!combo.Success)
            return;

        if (ImGui.Selectable("All Expansions", selectedExId == -2))
            selectedExId = -2;
        if (ImGui.Selectable(exList.Count > 0 ? $"Latest ({exList[0].Name})" : "Latest Expansion", selectedExId == -1))
            selectedExId = -1;
        ImGui.Separator();
        foreach (var (exId, name) in exList)
        {
            if (ImGui.Selectable(name, selectedExId == (int)exId))
                selectedExId = (int)exId;
        }
    }

    private void DrawQuestNavButtons(QuestLocationInfo location, string questName, string idSuffix, bool compact)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var canTp = navigationService.CanTeleportTo(location, out var destination, out var reason);
        var via = navigationService.IsLifestreamAvailable() ? " (via Lifestream)" : " (standalone)";

        using (ImRaii.Disabled(!canTp))
        {
            var label = compact ? $"TP##QTP_{idSuffix}" : $"Teleport & Flag##QTP_{idSuffix}";
            if (ImGui.SmallButton(label))
            {
                var ok = navigationService.TeleportAndFlagQuestgiver(location, questName, out var msg);
                ShowFeedback(msg, !ok);
            }
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            var nearby = location.AetherytesOutsideZone ? $"\n{location.ZoneName} has no Aetheryte, so this is a nearby one." : string.Empty;
            ImGui.SetTooltip(destination != null
                ? $"Teleport to {destination.Name}{via} and flag {location.NpcName} ({location.FormattedCoordinates}).{nearby}"
                : reason);
        }

        ImGui.SameLine(0, 4f * scale);
        var flagLabel = compact ? $"Flag##QFlag_{idSuffix}" : $"Flag on Map##QFlag_{idSuffix}";
        if (ImGui.SmallButton(flagLabel))
        {
            var ok = navigationService.FlagQuestgiver(location, questName, out var msg);
            ShowFeedback(msg, !ok);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Flag {location.ShortLocation} on your map.");
    }

    private void DrawFeedbackBanner()
    {
        if (string.IsNullOrEmpty(feedbackMessage) || DateTimeOffset.UtcNow > feedbackUntilUtc)
            return;

        ImGui.TextColored(feedbackIsError ? ColorError : ColorSuccess, feedbackMessage);
    }

    private void ShowFeedback(string msg, bool isError)
    {
        feedbackMessage = msg;
        feedbackIsError = isError;
        feedbackUntilUtc = DateTimeOffset.UtcNow.AddSeconds(6);
    }

    private static string FormatRouletteTags(RouletteFlags flags)
    {
        if (flags == RouletteFlags.None)
            return "—";

        var tags = new List<string>();
        if ((flags & RouletteFlags.Expert) != 0) tags.Add("Expert");
        if ((flags & RouletteFlags.LevelCapDungeons) != 0) tags.Add("Lv.Cap");
        if ((flags & RouletteFlags.HighLevelDungeons) != 0) tags.Add("High-Lv");
        if ((flags & RouletteFlags.Trials) != 0) tags.Add("Trials");
        if ((flags & RouletteFlags.NormalRaids) != 0) tags.Add("Normal Raid");
        if ((flags & RouletteFlags.AllianceRaids) != 0) tags.Add("Alliance");
        if ((flags & RouletteFlags.Leveling) != 0) tags.Add("Leveling");
        if ((flags & RouletteFlags.MainScenario) != 0) tags.Add("MSQ");
        if ((flags & RouletteFlags.Mentor) != 0 && tags.Count < 2) tags.Add("Mentor");

        return tags.Count > 0 ? string.Join(", ", tags) : "—";
    }

    private static string GetCategoryLabel(DutyCategory category) => category switch
    {
        DutyCategory.Dungeon => "Dungeon",
        DutyCategory.Trial => "Trial",
        DutyCategory.NormalRaid => "Normal Raid",
        DutyCategory.AllianceRaid => "Alliance",
        DutyCategory.Extreme => "Extreme",
        DutyCategory.Savage => "Savage",
        DutyCategory.Ultimate => "Ultimate",
        DutyCategory.ChaoticOrCriterion => "Chaotic/Crit.",
        _ => "Duty",
    };

    private static Vector4 GetCategoryColor(DutyCategory category) => category switch
    {
        DutyCategory.Dungeon => new Vector4(0.56f, 0.80f, 0.96f, 1.0f),
        DutyCategory.Trial => new Vector4(0.60f, 0.86f, 0.72f, 1.0f),
        DutyCategory.NormalRaid => ColorInfo,
        DutyCategory.AllianceRaid => ColorSuccess,
        DutyCategory.Extreme => new Vector4(0.96f, 0.72f, 0.34f, 1.0f),
        DutyCategory.Savage => new Vector4(0.95f, 0.45f, 0.36f, 1.0f),
        DutyCategory.Ultimate => ColorUltimate,
        DutyCategory.ChaoticOrCriterion => new Vector4(0.92f, 0.52f, 0.72f, 1.0f),
        _ => ColorMuted,
    };
}
