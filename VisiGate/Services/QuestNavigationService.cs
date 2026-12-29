using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// User-triggered in-game map pin and Aetheryte teleport helper for Questgivers and Unlock NPCs.
/// Caches Lifestream IPC availability and attuned Aetherytes (5s TTL + zone/login invalidation)
/// so drawing tables never triggers per-frame IPC calls or Aetheryte list scans.
/// </summary>
public sealed class QuestNavigationService : IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly IGameGui gameGui;
    private readonly IAetheryteList aetheryteList;
    private readonly ICondition condition;
    private readonly IClientState clientState;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;

    // Optional Lifestream IPC subscribers
    private readonly ICallGateSubscriber<bool> lifestreamIsBusy;
    private readonly ICallGateSubscriber<uint, byte, bool> lifestreamTeleport;

    private bool cachedLifestreamAvailable;
    private long lastLifestreamCheckTicks;

    private readonly Dictionary<uint, byte> attunedAetheryteSubIndices = [];
    private long lastAetheryteSyncTicks;

    public QuestNavigationService(
        IDalamudPluginInterface pluginInterface,
        IGameGui gameGui,
        IAetheryteList aetheryteList,
        ICondition condition,
        IClientState clientState,
        IChatGui chatGui,
        IPluginLog log)
    {
        this.gameGui = gameGui;
        this.aetheryteList = aetheryteList;
        this.condition = condition;
        this.clientState = clientState;
        this.chatGui = chatGui;
        this.log = log;

        lifestreamIsBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        lifestreamTeleport = pluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");

        this.clientState.Login += OnClientStateChanged;
        this.clientState.Logout += OnLogout;
        this.clientState.TerritoryChanged += OnTerritoryChanged;
    }

    public void InvalidateCaches()
    {
        lastLifestreamCheckTicks = 0;
        lastAetheryteSyncTicks = 0;
    }

    public bool IsLifestreamAvailable()
    {
        var nowTicks = Stopwatch.GetTimestamp();
        if (lastLifestreamCheckTicks != 0 &&
            Stopwatch.GetElapsedTime(lastLifestreamCheckTicks, nowTicks) < CacheTtl)
        {
            return cachedLifestreamAvailable;
        }

        lastLifestreamCheckTicks = nowTicks;
        try
        {
            _ = lifestreamIsBusy.InvokeFunc();
            cachedLifestreamAvailable = true;
        }
        catch
        {
            cachedLifestreamAvailable = false;
        }

        return cachedLifestreamAvailable;
    }

    public bool CanTeleportTo(QuestLocationInfo? location, out string reason)
    {
        reason = string.Empty;
        if (!clientState.IsLoggedIn)
        {
            reason = "Log in to teleport.";
            return false;
        }

        if (location?.NearestAetheryteId == null)
        {
            reason = "No direct Aetheryte in this zone — use Flag on Map.";
            return false;
        }

        if (condition[ConditionFlag.InCombat] ||
            condition[ConditionFlag.BoundByDuty] ||
            condition[ConditionFlag.BoundByDuty56] ||
            condition[ConditionFlag.Casting] ||
            condition[ConditionFlag.BetweenAreas] ||
            condition[ConditionFlag.OccupiedInCutSceneEvent])
        {
            reason = "Cannot teleport right now (in combat, duty, casting, or cutscene).";
            return false;
        }

        if (!TryFindAttunedAetheryte(location.NearestAetheryteId.Value, out _, out _))
        {
            reason = $"Aetheryte '{location.NearestAetheryteName ?? location.ZoneName}' is not attuned on this character.";
            return false;
        }

        return true;
    }

    public bool FlagQuestgiver(QuestLocationInfo location, string questName, out string feedback)
    {
        try
        {
            gameGui.OpenMapWithMapLink(location.TerritoryId, location.MapId, location.WorldPosition);
            var msg = new SeStringBuilder()
                .AddText($"[VisiGate] '{questName}': {location.NpcName} — ")
                .Append(SeString.CreateMapLink(location.TerritoryId, location.MapId, location.MapX, location.MapY))
                .BuiltString;
            chatGui.Print(msg);

            feedback = $"Flagged {location.NpcName} ({location.ZoneName} {location.FormattedCoordinates}) for '{questName}'.";
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Failed to flag questgiver {Npc}", location.NpcName);
            feedback = $"Could not open map pin: {ex.Message}";
            return false;
        }
    }

    public unsafe bool TeleportAndFlagQuestgiver(QuestLocationInfo location, string questName, out string feedback)
    {
        if (!CanTeleportTo(location, out var reason))
        {
            feedback = reason;
            return false;
        }

        if (!TryFindAttunedAetheryte(location.NearestAetheryteId!.Value, out var aethId, out var subIndex))
        {
            feedback = "Nearest Aetheryte is not attuned.";
            return false;
        }

        try
        {
            gameGui.OpenMapWithMapLink(location.TerritoryId, location.MapId, location.WorldPosition);

            var usedLifestream = false;
            var teleported = false;

            if (IsLifestreamAvailable() && TryTeleportViaLifestream(aethId, subIndex))
            {
                usedLifestream = true;
                teleported = true;
            }
            else
            {
                var telepo = Telepo.Instance();
                if (telepo != null)
                    teleported = telepo->Teleport(aethId, subIndex);
            }

            if (teleported)
            {
                var via = usedLifestream ? " via Lifestream" : string.Empty;
                var msg = new SeStringBuilder()
                    .AddText($"[VisiGate] Teleporting{via} to {location.NearestAetheryteName ?? location.ZoneName} for '{questName}' ({location.NpcName} at ")
                    .Append(SeString.CreateMapLink(location.TerritoryId, location.MapId, location.MapX, location.MapY))
                    .AddText(")")
                    .BuiltString;
                chatGui.Print(msg);

                feedback = $"Teleporting{via} to {location.NearestAetheryteName ?? location.ZoneName} and flagging {location.NpcName}.";
                return true;
            }

            feedback = "Teleport request was declined by the game client.";
            return false;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Teleport failed for questgiver {Npc}", location.NpcName);
            feedback = $"Teleport failed: {ex.Message}";
            return false;
        }
    }

    private bool TryTeleportViaLifestream(uint aetheryteId, byte subIndex)
    {
        try
        {
            if (lifestreamIsBusy.InvokeFunc())
                return false;

            return lifestreamTeleport.InvokeFunc(aetheryteId, subIndex);
        }
        catch
        {
            cachedLifestreamAvailable = false;
            return false;
        }
    }

    private bool TryFindAttunedAetheryte(uint targetId, out uint aetheryteId, out byte subIndex)
    {
        EnsureAetheryteCacheFresh();

        if (attunedAetheryteSubIndices.TryGetValue(targetId, out subIndex))
        {
            aetheryteId = targetId;
            return true;
        }

        aetheryteId = 0;
        subIndex = 0;
        return false;
    }

    private void EnsureAetheryteCacheFresh()
    {
        var nowTicks = Stopwatch.GetTimestamp();
        if (lastAetheryteSyncTicks != 0 &&
            Stopwatch.GetElapsedTime(lastAetheryteSyncTicks, nowTicks) < CacheTtl)
        {
            return;
        }

        lastAetheryteSyncTicks = nowTicks;
        attunedAetheryteSubIndices.Clear();

        for (var i = 0; i < aetheryteList.Length; i++)
        {
            var e = aetheryteList[i];
            if (e != null && e.AetheryteId != 0)
                attunedAetheryteSubIndices[e.AetheryteId] = e.SubIndex;
        }
    }

    private void OnClientStateChanged() => InvalidateCaches();

    private void OnTerritoryChanged(uint _) => lastAetheryteSyncTicks = 0;

    private void OnLogout(int type, int code)
    {
        attunedAetheryteSubIndices.Clear();
        lastAetheryteSyncTicks = 0;
    }

    public void Dispose()
    {
        clientState.Login -= OnClientStateChanged;
        clientState.Logout -= OnLogout;
        clientState.TerritoryChanged -= OnTerritoryChanged;
    }
}
