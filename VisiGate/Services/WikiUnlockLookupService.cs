using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Dalamud.Plugin.Services;
using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Polite, locally cached lookup service against FFXIV ConsoleGamesWiki's MediaWiki API
/// to resolve unlock quests, NPC notes, and wiki links for duties across all expansions.
/// Uses a 7-day TTL for resolved entries and a short 4-hour TTL for misses so patch/expansion
/// launch-week wiki edits are picked up promptly.
/// </summary>
public sealed class WikiUnlockLookupService : IDisposable
{
    private const string ApiEndpoint = "https://ffxiv.consolegameswiki.com/mediawiki/api.php";
    private const int CacheSchemaVersion = 3;
    private static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromHours(4);
    private const int BatchSize = 15;

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly string cacheFilePath;
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource cts = new();
    private readonly ConcurrentDictionary<string, WikiUnlockInfo> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock diskLock = new();
    private readonly Task diskLoadTask;

    private volatile int cachedCatalogDutyCount;

    private sealed record WikiCacheEnvelope(int SchemaVersion, int CatalogDutyCount, List<WikiUnlockInfo> Entries);

    public event Action? CacheUpdated;

    public WikiUnlockLookupService(string pluginConfigDirectory, Configuration config, IPluginLog log)
    {
        this.config = config;
        this.log = log;
        cacheFilePath = Path.Combine(pluginConfigDirectory, "cache", "wiki_unlock_cache.json");

        httpClient = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("VisiGate/1.0.0 (FFXIV Dalamud Plugin; +https://github.com/schallblick/VisiGate)");

        // Load disk cache asynchronously so plugin startup never blocks on filesystem I/O
        diskLoadTask = Task.Run(LoadDiskCache, cts.Token);
    }

    public int CachedEntryCount => cache.Count;

    public bool IsLookupInFlight(string dutyName) =>
        !string.IsNullOrWhiteSpace(dutyName) && inFlight.ContainsKey(dutyName);

    public WikiUnlockInfo? TryGetCached(string dutyName)
    {
        if (string.IsNullOrWhiteSpace(dutyName))
            return null;

        return cache.TryGetValue(dutyName, out var info) ? info : null;
    }

    public static bool IsEntryFresh(WikiUnlockInfo entry, DateTimeOffset nowUtc)
    {
        var ttl = entry.HasUsefulData ? PositiveCacheTtl : NegativeCacheTtl;
        return (nowUtc - entry.FetchedAtUtc) < ttl;
    }

    public static string BuildWikiUrl(string dutyName) => WikiUnlockParser.BuildWikiUrl(dutyName);

    public bool TryOpenWikiInBrowser(string dutyName, out string feedback)
    {
        try
        {
            var url = TryGetCached(dutyName)?.PageUrl ?? BuildWikiUrl(dutyName);
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            feedback = $"Opened ConsoleGamesWiki for '{dutyName}' in your browser.";
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Failed to open wiki page for {Duty}", dutyName);
            feedback = $"Could not open browser: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Enqueues a polite, batched background lookup for duties not yet fresh in cache.
    /// If <paramref name="currentCatalogDutyCount"/> changed since the last saved cache (e.g. a new game
    /// patch or expansion released), negative-cached misses are automatically dropped so new pages are fetched.
    /// </summary>
    public void EnsureBatchLookupAsync(IEnumerable<string> dutyNames, int currentCatalogDutyCount = 0)
    {
        if (!config.EnableWikiUnlockLookups)
            return;

        var requestedList = dutyNames
            .Select(n => n.Trim())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (requestedList.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await diskLoadTask.ConfigureAwait(false);
            }
            catch
            {
            }

            if (cts.IsCancellationRequested)
                return;

            // New patch / expansion detected -> drop any negative-cached misses so fresh wiki pages are picked up
            if (currentCatalogDutyCount > 0 && cachedCatalogDutyCount > 0 && cachedCatalogDutyCount != currentCatalogDutyCount)
            {
                foreach (var kv in cache)
                {
                    if (!kv.Value.HasUsefulData)
                        cache.TryRemove(kv.Key, out _);
                }

                cachedCatalogDutyCount = currentCatalogDutyCount;
            }
            else if (currentCatalogDutyCount > 0 && cachedCatalogDutyCount == 0)
            {
                cachedCatalogDutyCount = currentCatalogDutyCount;
            }

            var now = DateTimeOffset.UtcNow;
            var toFetch = new List<string>();
            foreach (var name in requestedList)
            {
                if (cache.TryGetValue(name, out var existing) && IsEntryFresh(existing, now))
                    continue;

                if (inFlight.TryAdd(name, 0))
                    toFetch.Add(name);
            }

            if (toFetch.Count == 0)
                return;

            var anyUpdated = false;
            try
            {
                for (var offset = 0; offset < toFetch.Count; offset += BatchSize)
                {
                    if (cts.IsCancellationRequested)
                        break;

                    var chunk = toFetch.Skip(offset).Take(BatchSize).ToList();
                    var updated = await FetchChunkAsync(chunk, cts.Token).ConfigureAwait(false);
                    if (updated)
                        anyUpdated = true;

                    if (offset + BatchSize < toFetch.Count)
                        await Task.Delay(350, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.Debug(ex, "Background ConsoleGamesWiki unlock batch lookup encountered an error");
            }
            finally
            {
                foreach (var name in toFetch)
                    inFlight.TryRemove(name, out _);

                if (anyUpdated)
                {
                    SaveDiskCache();
                    CacheUpdated?.Invoke();
                }
            }
        }, cts.Token);
    }

    public void RequestLookupAsync(string dutyName, bool forceRefresh = false)
    {
        if (!config.EnableWikiUnlockLookups || string.IsNullOrWhiteSpace(dutyName))
            return;

        var trimmed = dutyName.Trim();
        if (forceRefresh)
            cache.TryRemove(trimmed, out _);

        EnsureBatchLookupAsync([trimmed]);
    }

    public void ClearCache()
    {
        cache.Clear();
        lock (diskLock)
        {
            try
            {
                if (File.Exists(cacheFilePath))
                    File.Delete(cacheFilePath);
            }
            catch (Exception ex)
            {
                log.Debug(ex, "Failed to delete VisiGate wiki cache file");
            }
        }

        CacheUpdated?.Invoke();
    }

    private async Task<bool> FetchChunkAsync(List<string> titles, CancellationToken token)
    {
        var wikiTitles = titles.Select(WikiUnlockParser.NormalizeTitleForWiki);
        var joined = string.Join("|", wikiTitles);
        var url = $"{ApiEndpoint}?action=query&prop=revisions&rvprop=content&rvslots=main&redirects=1&format=json&titles={Uri.EscapeDataString(joined)}";

        using var response = await httpClient.GetAsync(url, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            log.Debug("ConsoleGamesWiki returned HTTP {Status} for batch of {Count} duties", (int)response.StatusCode, titles.Count);
            return false;
        }

        var json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var parsed = WikiUnlockParser.ParseMediaWikiBatchResponse(json, titles, now);

        var updated = false;
        foreach (var title in titles)
        {
            if (parsed.TryGetValue(title, out var info))
            {
                cache[title] = info;
                updated = true;
            }
            else
            {
                // Short negative-cache (4h) so launch-day pages are rechecked soon without hammering the wiki
                cache[title] = new WikiUnlockInfo(title, BuildWikiUrl(title), null, null, null, now);
                updated = true;
            }
        }

        return updated;
    }

    private void LoadDiskCache()
    {
        var loadedAny = false;
        lock (diskLock)
        {
            try
            {
                if (!File.Exists(cacheFilePath))
                    return;

                var raw = File.ReadAllText(cacheFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                    return;

                List<WikiUnlockInfo>? entries = null;
                if (raw.TrimStart().StartsWith('{'))
                {
                    var env = JsonSerializer.Deserialize<WikiCacheEnvelope>(raw);
                    if (env != null && env.SchemaVersion == CacheSchemaVersion)
                    {
                        cachedCatalogDutyCount = env.CatalogDutyCount;
                        entries = env.Entries;
                    }
                }

                if (entries == null)
                    return;

                var now = DateTimeOffset.UtcNow;
                foreach (var item in entries)
                {
                    if (!string.IsNullOrWhiteSpace(item.DutyName) && IsEntryFresh(item, now))
                    {
                        cache[item.DutyName] = item;
                        loadedAny = true;
                    }
                }
            }
            catch (Exception ex)
            {
                log.Debug(ex, "Failed to load VisiGate wiki unlock cache");
            }
        }

        if (loadedAny)
            CacheUpdated?.Invoke();
    }

    private void SaveDiskCache()
    {
        lock (diskLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(cacheFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var envelope = new WikiCacheEnvelope(CacheSchemaVersion, cachedCatalogDutyCount, cache.Values.ToList());
                File.WriteAllText(cacheFilePath, JsonSerializer.Serialize(envelope), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                log.Debug(ex, "Failed to persist VisiGate wiki unlock cache");
            }
        }
    }

    public void Dispose()
    {
        cts.Cancel();
        cts.Dispose();
        httpClient.Dispose();
    }
}
