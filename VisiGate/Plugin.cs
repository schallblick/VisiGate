using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using VisiGate.Services;
using VisiGate.Windows;

namespace VisiGate;

public sealed class Plugin : IDalamudPlugin
{
    public string Name => "VisiGate";

    private const string PrimaryCommand = "/visigate";
    private const string AliasCommand = "/gate";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly WindowSystem windowSystem = new("VisiGate");

    private readonly Configuration configuration;
    private readonly DutyCatalogService dutyCatalog;
    private readonly LearningIlvlService learningIlvlService;
    private readonly WikiUnlockLookupService wikiLookupService;
    private readonly VisiBiSBridgeService visiBiSBridge;
    private readonly PlayerProgressService progressService;
    private readonly QuestNavigationService navigationService;

    private readonly MainWindow mainWindow;
    private readonly ConfigWindow configWindow;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IPlayerState playerState,
        IDataManager dataManager,
        IGameInventory gameInventory,
        IGameGui gameGui,
        IAetheryteList aetheryteList,
        ICondition condition,
        IChatGui chatGui,
        IFramework framework,
        IPluginLog pluginLog)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;

        configuration = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        dutyCatalog = new DutyCatalogService(dataManager, pluginLog);
        learningIlvlService = new LearningIlvlService(pluginInterface.GetPluginConfigDirectory(), configuration, pluginLog);
        wikiLookupService = new WikiUnlockLookupService(pluginInterface.GetPluginConfigDirectory(), configuration, pluginLog);
        visiBiSBridge = new VisiBiSBridgeService(pluginInterface, pluginLog);
        progressService = new PlayerProgressService(
            gameInventory,
            clientState,
            playerState,
            dataManager,
            framework,
            dutyCatalog,
            learningIlvlService,
            wikiLookupService,
            visiBiSBridge,
            pluginLog);
        navigationService = new QuestNavigationService(pluginInterface, gameGui, aetheryteList, condition, clientState, chatGui, pluginLog);

        configWindow = new ConfigWindow(configuration, SaveConfiguration, visiBiSBridge, navigationService, learningIlvlService, wikiLookupService);
        mainWindow = new MainWindow(
            configuration,
            SaveConfiguration,
            OpenConfigUi,
            dutyCatalog,
            learningIlvlService,
            wikiLookupService,
            progressService,
            visiBiSBridge,
            navigationService,
            clientState);

        windowSystem.AddWindow(mainWindow);
        windowSystem.AddWindow(configWindow);

        visiBiSBridge.RegisterHandlers(OpenMainUi, progressService.BuildReadinessHeadline);
        dutyCatalog.EnsureIndexedAsync();
        learningIlvlService.EnsureOnlineBaselineLoadedAsync();

        commandManager.AddHandler(PrimaryCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open VisiGate — Endgame Dungeon/Trial/Raid Unlock Checklist, Roulettes & High-End Readiness.",
        });

        commandManager.AddHandler(AliasCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /visigate — open the VisiGate window.",
        });

        pluginInterface.UiBuilder.Draw += DrawUi;
        pluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
    }

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim();
        if (trimmed.Equals("config", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("settings", StringComparison.OrdinalIgnoreCase))
        {
            configWindow.Toggle();
            return;
        }

        mainWindow.Toggle();
    }

    private void DrawUi() => windowSystem.Draw();
    private void OpenMainUi() => mainWindow.IsOpen = true;
    private void OpenConfigUi() => configWindow.IsOpen = true;
    private void SaveConfiguration() => pluginInterface.SavePluginConfig(configuration);

    public void Dispose()
    {
        pluginInterface.UiBuilder.Draw -= DrawUi;
        pluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;

        commandManager.RemoveHandler(PrimaryCommand);
        commandManager.RemoveHandler(AliasCommand);

        windowSystem.RemoveAllWindows();
        progressService.Dispose();
        navigationService.Dispose();
        wikiLookupService.Dispose();
        learningIlvlService.Dispose();
        visiBiSBridge.Dispose();
    }
}
