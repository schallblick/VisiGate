using System.Net;
using System.Text;
using System.Text.Json;
using Dalamud.Plugin.Services;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Manages polite, cached (24h) online checks of XIVGear / The Balance community baseline
/// progression item levels to enrich high-end learning recommendations.
/// </summary>
public sealed class LearningIlvlService : IDisposable
{
    private const string StaticBisIndexUrl = "https://staticbis.xivgear.app/_index.json";

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly string cacheFilePath;
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource cts = new();

    private volatile bool fetchStarted;
    private volatile int onlineCommunityBaselineIlvl;
    private volatile string? onlineSourceNote;

    private sealed record CachedBaseline(DateTimeOffset SavedAtUtc, int BaselineIlvl, string SourceNote);

    public LearningIlvlService(string pluginConfigDirectory, Configuration config, IPluginLog log)
    {
        this.config = config;
        this.log = log;
        cacheFilePath = Path.Combine(pluginConfigDirectory, "cache", "community_baseline_ilvl.json");

        httpClient = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("VisiGate/1.0.0 (FFXIV Dalamud Plugin; +https://github.com/schallblick/VisiGate)");
    }

    public int? OnlineCommunityBaselineIlvl => onlineCommunityBaselineIlvl > 0 ? onlineCommunityBaselineIlvl : null;
    public string? OnlineSourceNote => onlineSourceNote;

    public void EnsureOnlineBaselineLoadedAsync()
    {
        if (!config.EnableOnlineLearningIlvlHints || fetchStarted)
            return;

        fetchStarted = true;
        _ = Task.Run(async () =>
        {
            try
            {
                if (TryReadCache(out var cached) && cached != null)
                {
                    onlineCommunityBaselineIlvl = cached.BaselineIlvl;
                    onlineSourceNote = cached.SourceNote;
                    if ((DateTimeOffset.UtcNow - cached.SavedAtUtc) < TimeSpan.FromHours(24))
                        return;
                }

                var json = await httpClient.GetStringAsync(StaticBisIndexUrl, cts.Token).ConfigureAwait(false);
                var parsed = LearningIlvlCalculator.ExtractHighestBaselineIlvl(json);
                if (parsed.HasValue)
                {
                    var note = $"XIVGear / The Balance community baseline (iLvl {parsed.Value})";
                    onlineCommunityBaselineIlvl = parsed.Value;
                    onlineSourceNote = note;
                    WriteCache(new CachedBaseline(DateTimeOffset.UtcNow, parsed.Value, note));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.Debug(ex, "Optional online learning iLvl lookup failed; using local Lumina heuristics");
            }
        }, cts.Token);
    }

    public LearningItemLevelRecommendation RecommendForDuty(DutyCatalogEntry duty, uint latestExpansionId) =>
        LearningIlvlCalculator.ComputeRecommendation(duty, latestExpansionId, OnlineCommunityBaselineIlvl, onlineSourceNote);

    private bool TryReadCache(out CachedBaseline? cached)
    {
        cached = null;
        try
        {
            if (!File.Exists(cacheFilePath))
                return false;
            cached = JsonSerializer.Deserialize<CachedBaseline>(File.ReadAllText(cacheFilePath, Encoding.UTF8));
            return cached != null && cached.BaselineIlvl > 0;
        }
        catch
        {
            return false;
        }
    }

    private void WriteCache(CachedBaseline data)
    {
        try
        {
            var dir = Path.GetDirectoryName(cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(cacheFilePath, JsonSerializer.Serialize(data), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Failed to write VisiGate baseline cache");
        }
    }

    public void Dispose()
    {
        cts.Cancel();
        cts.Dispose();
        httpClient.Dispose();
    }
}
