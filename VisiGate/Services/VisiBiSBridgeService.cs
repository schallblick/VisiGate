using System.Diagnostics;
using System.Text.Json;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Bidirectional IPC bridge between VisiGate and VisiBiS.
/// Caches availability checks (5s TTL) so UI rendering never fires per-frame IPC calls.
/// </summary>
public sealed class VisiBiSBridgeService : IDisposable
{
    private const int CurrentApiVersion = 1;
    private static readonly TimeSpan AvailabilityCacheTtl = TimeSpan.FromSeconds(5);

    private readonly IPluginLog log;

    // Subscribers to VisiBiS
    private readonly ICallGateSubscriber<int> visiBiSApiVersion;
    private readonly ICallGateSubscriber<string> visiBiSUpgradeSimulationJson;
    private readonly ICallGateSubscriber<object?> visiBiSOpenMainWindow;

    // Providers exposed by VisiGate
    private readonly ICallGateProvider<int> apiVersionProvider;
    private readonly ICallGateProvider<object?> openMainWindowProvider;
    private readonly ICallGateProvider<string> readinessHeadlineProvider;

    private Action? onOpenMainWindow;
    private Func<string>? getReadinessHeadline;

    private bool cachedAvailable;
    private long lastAvailabilityCheckTicks;

    public VisiBiSBridgeService(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.log = log;

        visiBiSApiVersion = pluginInterface.GetIpcSubscriber<int>("VisiBiS.ApiVersion");
        visiBiSUpgradeSimulationJson = pluginInterface.GetIpcSubscriber<string>("VisiBiS.GetUpgradeSimulationJson");
        visiBiSOpenMainWindow = pluginInterface.GetIpcSubscriber<object?>("VisiBiS.OpenMainWindow");

        apiVersionProvider = pluginInterface.GetIpcProvider<int>("VisiGate.ApiVersion");
        openMainWindowProvider = pluginInterface.GetIpcProvider<object?>("VisiGate.OpenMainWindow");
        readinessHeadlineProvider = pluginInterface.GetIpcProvider<string>("VisiGate.GetReadinessHeadline");

        apiVersionProvider.RegisterFunc(() => CurrentApiVersion);
        openMainWindowProvider.RegisterAction(() => onOpenMainWindow?.Invoke());
        readinessHeadlineProvider.RegisterFunc(() => getReadinessHeadline?.Invoke() ?? string.Empty);
    }

    public void RegisterHandlers(Action openMainWindow, Func<string> readinessHeadline)
    {
        onOpenMainWindow = openMainWindow;
        getReadinessHeadline = readinessHeadline;
    }

    public void InvalidateAvailabilityCache() => lastAvailabilityCheckTicks = 0;

    public bool IsVisiBiSAvailable()
    {
        var nowTicks = Stopwatch.GetTimestamp();
        if (lastAvailabilityCheckTicks != 0 &&
            Stopwatch.GetElapsedTime(lastAvailabilityCheckTicks, nowTicks) < AvailabilityCacheTtl)
        {
            return cachedAvailable;
        }

        lastAvailabilityCheckTicks = nowTicks;
        try
        {
            cachedAvailable = visiBiSApiVersion.InvokeFunc() >= 1;
        }
        catch
        {
            cachedAvailable = false;
        }

        return cachedAvailable;
    }

    public VisiBiSUpgradeSnapshot? GetUpgradeSimulationSnapshot()
    {
        if (!IsVisiBiSAvailable())
            return null;

        try
        {
            var json = visiBiSUpgradeSimulationJson.InvokeFunc();
            if (string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize<VisiBiSUpgradeSnapshot>(json);
        }
        catch (Exception ex)
        {
            cachedAvailable = false;
            log.Debug(ex, "VisiBiS upgrade simulation IPC not available");
            return null;
        }
    }

    public bool TryOpenVisiBiS()
    {
        try
        {
            visiBiSOpenMainWindow.InvokeAction();
            return true;
        }
        catch
        {
            cachedAvailable = false;
            return false;
        }
    }

    public void Dispose()
    {
        apiVersionProvider.UnregisterFunc();
        openMainWindowProvider.UnregisterAction();
        readinessHeadlineProvider.UnregisterFunc();
    }
}
