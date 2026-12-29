using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using VisiGate.Services;

namespace VisiGate.Windows;

public sealed class ConfigWindow : Window
{
    private readonly Configuration config;
    private readonly Action saveConfig;
    private readonly VisiBiSBridgeService visiBiSBridge;
    private readonly QuestNavigationService navigationService;
    private readonly LearningIlvlService learningIlvlService;
    private readonly WikiUnlockLookupService wikiLookupService;

    public ConfigWindow(
        Configuration config,
        Action saveConfig,
        VisiBiSBridgeService visiBiSBridge,
        QuestNavigationService navigationService,
        LearningIlvlService learningIlvlService,
        WikiUnlockLookupService wikiLookupService)
        : base("VisiGate Settings###VisiGate_ConfigWindow")
    {
        this.config = config;
        this.saveConfig = saveConfig;
        this.visiBiSBridge = visiBiSBridge;
        this.navigationService = navigationService;
        this.learningIlvlService = learningIlvlService;
        this.wikiLookupService = wikiLookupService;

        Size = new Vector2(540, 410);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var changed = false;

        ImGui.TextUnformatted("Checklist & Display");
        ImGui.Separator();

        var showCleared = config.ShowClearedDuties;
        if (ImGui.Checkbox("Show already-cleared duties in checklists", ref showCleared))
        {
            config.ShowClearedDuties = showCleared;
            changed = true;
        }

        var missingOnly = config.ChecklistMissingOnlyByDefault;
        if (ImGui.Checkbox("Default Roulette & Endgame Checklist to 'Missing / Locked Only'", ref missingOnly))
        {
            config.ChecklistMissingOnlyByDefault = missingOnly;
            changed = true;
        }

        var showNotice = !config.DismissVisiBiSNotice;
        if (ImGui.Checkbox("Show VisiBiS companion notice when VisiBiS is not installed", ref showNotice))
        {
            config.DismissVisiBiSNotice = !showNotice;
            changed = true;
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Online Lookups (Optional & Cached)");
        ImGui.Separator();

        var wikiLookups = config.EnableWikiUnlockLookups;
        if (ImGui.Checkbox("Look up unlock quests & notes on ConsoleGamesWiki (cached 7 days)", ref wikiLookups))
        {
            config.EnableWikiUnlockLookups = wikiLookups;
            changed = true;
        }

        ImGui.TextDisabled($"Cached wiki entries: {wikiLookupService.CachedEntryCount}");
        ImGui.SameLine();
        if (ImGui.SmallButton("Clear Wiki Cache"))
            wikiLookupService.ClearCache();

        var onlineHints = config.EnableOnlineLearningIlvlHints;
        if (ImGui.Checkbox("Check XIVGear/Balance online (cached 24h) for community learning iLvl baselines", ref onlineHints))
        {
            config.EnableOnlineLearningIlvlHints = onlineHints;
            if (onlineHints)
                learningIlvlService.EnsureOnlineBaselineLoadedAsync();
            changed = true;
        }

        if (learningIlvlService.OnlineCommunityBaselineIlvl.HasValue)
        {
            ImGui.TextDisabled($"Cached online baseline: {learningIlvlService.OnlineSourceNote}");
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Plugin Integrations");
        ImGui.Separator();

        if (visiBiSBridge.IsVisiBiSAvailable())
        {
            ImGui.TextColored(new Vector4(0.38f, 0.86f, 0.48f, 1.0f), "VisiBiS: Connected via Dalamud IPC");
            ImGui.SameLine();
            if (ImGui.SmallButton("Open VisiBiS"))
                visiBiSBridge.TryOpenVisiBiS();
        }
        else
        {
            ImGui.TextColored(new Vector4(0.96f, 0.78f, 0.34f, 1.0f), "VisiBiS: Not detected (optional companion for upgrade iLvl simulation)");
        }

        if (navigationService.IsLifestreamAvailable())
            ImGui.TextColored(new Vector4(0.38f, 0.86f, 0.48f, 1.0f), "Lifestream: Detected (Teleport buttons will route through Lifestream IPC)");
        else
            ImGui.TextDisabled("Lifestream: Not detected (Teleport buttons use standalone native teleport)");

        if (changed)
            saveConfig();
    }
}
