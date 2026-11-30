using System.Collections.Concurrent;
using System.Text.Json;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.Core.Services;
using Microsoft.JSInterop;

namespace FFXIV_Craft_Architect.Web.Services;

/// <summary>
/// IndexedDB implementation of IMarketCacheService for Blazor WebAssembly.
/// Uses Unix timestamps to avoid DateTime serialization issues.
/// Implements automatic cleanup and cache size limits.
/// </summary>
public class IndexedDbMarketCacheService : IMarketCacheService, IMarketCacheDiagnosticsProvider, IMarketCachePairRefresher
{
    private readonly IJSRuntime _jsRuntime;
    private readonly UniversalisService _universalisService;
    private readonly ILogger<IndexedDbMarketCacheService>? _logger;
    private readonly TimeSpan _defaultMaxAge = MarketEvidencePolicyDefaults.ReusableCacheMaxAge;
    private readonly SemaphoreSlim _populateSemaphore = new(1, 1);
    private const long MaxCacheSizeBytes = 500 * 1024 * 1024; // 500MB max
    private const int MaxCacheEntries = 10000; // Max 10k items
    private const int MarketFetchBatchSize = 50;
    private const int MaxConcurrentDataCenterFetches = 4;
    private static readonly TimeSpan WorldMetadataEnrichmentBudget = TimeSpan.FromSeconds(3);

    // Whole-cache maintenance (stale sweep + size limits) scans every stored entry.
    // It never runs on the interactive pricing path: it is deferred until after the
    // caller has read its evidence, and throttled so bursts of order creation pay
    // for it at most once per interval.
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaintenanceDeferral = TimeSpan.FromSeconds(30);

    // Entries are kept for RetainedCacheMaxAge so Margins can show stored prices with their
    // age. Before that, maintenance deleted entries older than the reuse window (1 h) within
    // one maintenance interval, so no other reader met an older retained entry in an active
    // session. Stale reads (appraisal fallback, world reconciliation) and the newest-world
    // merge on store keep that horizon; readers with a max age apply their own.
    private static readonly TimeSpan RetainedEvidenceHorizon =
        MarketEvidencePolicyDefaults.ReusableCacheMaxAge + MaintenanceInterval;
    private const int InteractiveFetchBatchSize = 50;

    /// <summary>How old a stored reading may be and still lend newer world evidence to a write.</summary>
    internal static TimeSpan RetainedEvidenceMergeHorizon => RetainedEvidenceHorizon;
    private DateTime _lastMaintenanceScheduledUtc = DateTime.MinValue;
    private int _maintenanceScheduled;

    // Interactive refreshes hand their answers back at once and persist them behind the
    // caller: entries wait here (newest per pair) until a single background flusher writes
    // them, merged next to the store. Reads overlay this queue so a pair is never read back
    // older than what this session already fetched.
    private readonly ConcurrentDictionary<(int itemId, string dataCenter), CachedMarketData> _pendingPersist = new();
    private static readonly TimeSpan PersistCoalesceWindow = TimeSpan.FromMilliseconds(150);
    private const int PersistChunkSize = 40;
    private int _persistFlushScheduled;

    public MarketCacheDecisionSnapshot? LastDecisionSnapshot { get; private set; }

    public IndexedDbMarketCacheService(
        IJSRuntime jsRuntime,
        UniversalisService universalisService,
        ILogger<IndexedDbMarketCacheService>? logger = null)
    {
        _jsRuntime = jsRuntime;
        _universalisService = universalisService;
        _logger = logger;

        _logger?.LogInformation("[IndexedDbMarketCache] Initialized with maxSize={MaxSize}MB, maxEntries={MaxEntries}",
            MaxCacheSizeBytes / 1024 / 1024, MaxCacheEntries);
    }

    private static string GetKey(int itemId, string dataCenter) => $"{itemId}@{dataCenter}";

    /// <summary>
    /// Converts Unix timestamp to DateTimeOffset safely.
    /// </summary>
    private static DateTimeOffset UnixToDateTimeOffset(long unixSeconds)
    {
        return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
    }

    /// <summary>
    /// Converts DateTime to Unix timestamp safely.
    /// </summary>
    private static long DateTimeToUnix(DateTime dateTime)
    {
        return new DateTimeOffset(dateTime).ToUnixTimeSeconds();
    }

    public async Task<CachedMarketData?> GetAsync(int itemId, string dataCenter, TimeSpan? maxAge = null)
    {
        var maxAgeSeconds = (long)(maxAge ?? _defaultMaxAge).TotalSeconds;
        var cutoffUnix = DateTimeToUnix(DateTime.UtcNow) - maxAgeSeconds;
        var key = GetKey(itemId, dataCenter);
        if (TryGetPending(itemId, dataCenter, cutoffUnix, out var pending))
        {
            return pending;
        }

        try
        {
            var entry = await _jsRuntime.InvokeAsync<IndexedDbMarketCacheEntry?>("IndexedDB.loadMarketData", key);

            if (entry == null)
            {
                _logger?.LogDebug("[IndexedDbMarketCache] MISS for {ItemId}@{DataCenter}", itemId, dataCenter);
                return null;
            }

            // Check if stale using Unix timestamp comparison
            if (entry.FetchedAtUnix <= cutoffUnix)
            {
                var age = DateTime.UtcNow - UnixToDateTimeOffset(entry.FetchedAtUnix).DateTime;
                _logger?.LogDebug("[IndexedDbMarketCache] STALE for {ItemId}@{DataCenter} (age: {Age:F1}h)",
                    itemId, dataCenter, age.TotalHours);
                return null;
            }

            _logger?.LogDebug("[IndexedDbMarketCache] HIT for {ItemId}@{DataCenter}", itemId, dataCenter);

            return new CachedMarketData
            {
                ItemId = itemId,
                DataCenter = dataCenter,
                FetchedAtUnix = entry.FetchedAtUnix,
                LastUploadTimeUnixMilliseconds = entry.LastUploadTimeUnixMilliseconds,
                DCAveragePrice = entry.DcAvgPrice,
                HQAveragePrice = entry.HqAvgPrice,
                Worlds = entry.Worlds ?? new List<CachedWorldData>()
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error getting data for {ItemId}@{DataCenter}", itemId, dataCenter);
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<(int itemId, string dataCenter), CachedMarketData>> GetManyAsync(
        IReadOnlyCollection<(int itemId, string dataCenter)> requests,
        TimeSpan? maxAge = null)
    {
        if (requests.Count == 0)
        {
            return new Dictionary<(int itemId, string dataCenter), CachedMarketData>();
        }

        var maxAgeSeconds = (long)(maxAge ?? _defaultMaxAge).TotalSeconds;
        var cutoffUnix = DateTimeToUnix(DateTime.UtcNow) - maxAgeSeconds;
        var requestsByKey = new Dictionary<string, (int itemId, string dataCenter)>();
        var results = new Dictionary<(int itemId, string dataCenter), CachedMarketData>();

        foreach (var request in requests)
        {
            // Entries still queued for persistence are newer than anything stored.
            if (TryGetPending(request.itemId, request.dataCenter, cutoffUnix, out var pending))
            {
                results[request] = pending;
                continue;
            }

            requestsByKey.TryAdd(GetKey(request.itemId, request.dataCenter), request);
        }

        if (requestsByKey.Count == 0)
        {
            return results;
        }

        try
        {
            var entries = await _jsRuntime.InvokeAsync<List<IndexedDbMarketCacheEntry>>(
                "IndexedDB.loadMarketDataBulk",
                requestsByKey.Keys.ToArray(),
                cutoffUnix);

            foreach (var entry in entries ?? new List<IndexedDbMarketCacheEntry>())
            {
                if (entry.FetchedAtUnix <= cutoffUnix)
                {
                    continue;
                }

                var key = string.IsNullOrWhiteSpace(entry.Key)
                    ? GetKey(entry.ItemId, entry.DataCenter)
                    : entry.Key;

                if (!requestsByKey.TryGetValue(key, out var request))
                {
                    continue;
                }

                results[request] = new CachedMarketData
                {
                    ItemId = request.itemId,
                    DataCenter = request.dataCenter,
                    FetchedAtUnix = entry.FetchedAtUnix,
                    LastUploadTimeUnixMilliseconds = entry.LastUploadTimeUnixMilliseconds,
                    DCAveragePrice = entry.DcAvgPrice,
                    HQAveragePrice = entry.HqAvgPrice,
                    Worlds = entry.Worlds ?? new List<CachedWorldData>()
                };
            }

            _logger?.LogDebug(
                "[IndexedDbMarketCache] Bulk checked {Checked}, Hits {Hits}, Missing {Missing}",
                requests.Count,
                results.Count,
                requests.Count - results.Count);

            return results;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error getting bulk cached data");
            return results;
        }
    }

    public async Task<(CachedMarketData? Data, bool IsStale)> GetWithStaleAsync(int itemId, string dataCenter, TimeSpan? maxAge = null)
    {
        var maxAgeSeconds = (long)(maxAge ?? _defaultMaxAge).TotalSeconds;
        var cutoffUnix = DateTimeToUnix(DateTime.UtcNow) - maxAgeSeconds;
        var key = GetKey(itemId, dataCenter);
        var retainedCutoffUnix = DateTimeToUnix(DateTime.UtcNow) - (long)RetainedEvidenceHorizon.TotalSeconds;
        if (TryGetPending(itemId, dataCenter, retainedCutoffUnix, out var pending))
        {
            return (pending, pending.FetchedAtUnix <= cutoffUnix);
        }

        try
        {
            var entry = await _jsRuntime.InvokeAsync<IndexedDbMarketCacheEntry?>("IndexedDB.loadMarketData", key);

            if (entry == null)
            {
                _logger?.LogDebug("[IndexedDbMarketCache] NO DATA for {ItemId}@{DataCenter}", itemId, dataCenter);
                return (null, false);
            }

            if (entry.FetchedAtUnix <= DateTimeToUnix(DateTime.UtcNow) - (long)RetainedEvidenceHorizon.TotalSeconds)
            {
                _logger?.LogDebug("[IndexedDbMarketCache] RETAINED BEYOND STALE-READ HORIZON for {ItemId}@{DataCenter}", itemId, dataCenter);
                return (null, false);
            }

            var isStale = entry.FetchedAtUnix <= cutoffUnix;
            var age = DateTime.UtcNow - UnixToDateTimeOffset(entry.FetchedAtUnix).DateTime;

            _logger?.LogDebug("[IndexedDbMarketCache] {Status} for {ItemId}@{DataCenter} (age: {Age:F1}h)",
                isStale ? "STALE" : "FRESH", itemId, dataCenter, age.TotalHours);

            var data = new CachedMarketData
            {
                ItemId = itemId,
                DataCenter = dataCenter,
                FetchedAtUnix = entry.FetchedAtUnix,
                LastUploadTimeUnixMilliseconds = entry.LastUploadTimeUnixMilliseconds,
                DCAveragePrice = entry.DcAvgPrice,
                HQAveragePrice = entry.HqAvgPrice,
                Worlds = entry.Worlds ?? new List<CachedWorldData>()
            };

            return (data, isStale);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error getting data with stale for {ItemId}@{DataCenter}", itemId, dataCenter);
            return (null, false);
        }
    }

    public async Task SetAsync(int itemId, string dataCenter, CachedMarketData data)
    {
        var key = GetKey(itemId, dataCenter);
        var (retained, _) = await GetWithStaleAsync(itemId, dataCenter);
        data = MarketEvidenceCacheMerger.PreferNewestWorldEvidence(retained, data);
        // A queued write of an older fetch would land after this one and roll it back; the
        // merge above already folded its newer worlds in.
        _pendingPersist.TryRemove((itemId, dataCenter), out _);
        var age = data.Age;

        _logger?.LogDebug("[IndexedDbMarketCache] Storing {ItemId}@{DataCenter} with FetchedAtUnix={FetchedAt} (age={Age:F1}min)",
            itemId, dataCenter, data.FetchedAtUnix, age.TotalMinutes);

        try
        {
            var entry = new IndexedDbMarketCacheEntry
            {
                Key = key,
                ItemId = itemId,
                DataCenter = dataCenter,
                FetchedAtUnix = data.FetchedAtUnix,
                LastUploadTimeUnixMilliseconds = data.LastUploadTimeUnixMilliseconds,
                DcAvgPrice = data.DCAveragePrice,
                HqAvgPrice = data.HQAveragePrice,
                Worlds = data.Worlds
            };

            await _jsRuntime.InvokeVoidAsync("IndexedDB.saveMarketData", key, entry);
            _logger?.LogDebug("[IndexedDbMarketCache] Stored {ItemId}@{DataCenter}", itemId, dataCenter);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error storing data for {ItemId}@{DataCenter}", itemId, dataCenter);
        }
    }

    public async Task<bool> HasValidCacheAsync(int itemId, string dataCenter, TimeSpan? maxAge = null)
    {
        return await GetAsync(itemId, dataCenter, maxAge) != null;
    }

    public async Task<List<(int itemId, string dataCenter)>> GetMissingAsync(
        List<(int itemId, string dataCenter)> requests,
        TimeSpan? maxAge = null)
    {
        var missing = new List<(int, string)>();

        if (requests.Count == 0)
        {
            return missing;
        }

        var maxAgeSeconds = (long)(maxAge ?? _defaultMaxAge).TotalSeconds;
        var cutoffUnix = DateTimeToUnix(DateTime.UtcNow) - maxAgeSeconds;
        var requestsByKey = new Dictionary<string, (int itemId, string dataCenter)>();

        var freshKeys = new HashSet<string>();
        foreach (var request in requests)
        {
            if (IsPendingFresh(request, cutoffUnix))
            {
                freshKeys.Add(GetKey(request.itemId, request.dataCenter));
                continue;
            }

            requestsByKey.TryAdd(GetKey(request.itemId, request.dataCenter), request);
        }

        try
        {
            List<IndexedDbMarketCacheFreshness>? entries = requestsByKey.Count == 0 ? [] : await _jsRuntime.InvokeAsync<List<IndexedDbMarketCacheFreshness>>(
                "IndexedDB.getMarketDataFreshness",
                // Cast to object so the keys are passed as one argument; a bare
                // string[] would covariantly bind as the params array itself.
                (object)requestsByKey.Keys.ToArray());

            foreach (var entry in entries ?? new List<IndexedDbMarketCacheFreshness>())
            {
                if (entry.FetchedAtUnix <= cutoffUnix)
                {
                    continue;
                }

                if (requestsByKey.ContainsKey(entry.Key))
                {
                    freshKeys.Add(entry.Key);
                }
            }

            foreach (var request in requests)
            {
                if (!freshKeys.Contains(GetKey(request.itemId, request.dataCenter)))
                {
                    missing.Add(request);
                }
            }

            _logger?.LogInformation(
                "[IndexedDbMarketCache] Bulk checked {Checked}, Hits {Hits}, MissingOrStale {Missing}",
                requests.Count,
                requests.Count - missing.Count,
                missing.Count);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error checking bulk cache state");
            missing.Clear();
            missing.AddRange(requests.Where(request => !freshKeys.Contains(GetKey(request.itemId, request.dataCenter))));
        }

        return missing;
    }

    public async Task<int> EnsurePopulatedAsync(
        List<(int itemId, string dataCenter)> requests,
        TimeSpan? maxAge = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (maxAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxAge),
                maxAge,
                "Use RefreshRequestedAsync when fresh data is required for specific pairs.");
        }

        await _populateSemaphore.WaitAsync(ct);
        try
        {
            return await PopulateAsync(
                requests,
                maxAge,
                refreshRequestedPairs: false,
                progress,
                ct);
        }
        finally
        {
            _populateSemaphore.Release();
        }
    }

    public async Task<int> RefreshRequestedAsync(
        List<(int itemId, string dataCenter)> requests,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await _populateSemaphore.WaitAsync(ct);
        try
        {
            return await PopulateAsync(
                requests,
                maxAge: null,
                refreshRequestedPairs: true,
                progress,
                ct);
        }
        finally
        {
            _populateSemaphore.Release();
        }
    }

    private async Task<int> PopulateAsync(
        List<(int itemId, string dataCenter)> requests,
        TimeSpan? maxAge,
        bool refreshRequestedPairs,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var effectiveMaxAge = maxAge ?? _defaultMaxAge;
        var requestedItemCount = requests.Select(request => request.itemId).Distinct().Count();

        _logger?.LogInformation(
            "[IndexedDbMarketCache] {Mode} START - {Count} requests, maxAge={MaxAge}",
            refreshRequestedPairs ? "RefreshRequestedAsync" : "EnsurePopulatedAsync",
            requests.Count,
            effectiveMaxAge);

        if (requests.Count == 0)
        {
            LastDecisionSnapshot = new MarketCacheDecisionSnapshot
            {
                MaxAge = maxAge,
                RefreshRequestedPairs = refreshRequestedPairs,
                Trigger = refreshRequestedPairs ? "refresh-requested-pairs" : "ensure-populated"
            };
            return 0;
        }

        progress?.Report("Checking local market cache...");
        var preCleanupState = await AnalyzeRequestedCacheAsync(requests, effectiveMaxAge);

        // A fully warm request must not pay for unrelated global maintenance. This is
        // the common analysis path and only needs targeted key/timestamp probes.
        if (!refreshRequestedPairs &&
            preCleanupState.StaleEntryCount == 0 &&
            preCleanupState.MissingEntryCount == 0)
        {
            progress?.Report("Local market cache is ready.");
            LastDecisionSnapshot = CreateDecisionSnapshot(
                requests,
                requestedItemCount,
                preCleanupState,
                fetchedCount: 0,
                verifiedCount: 0,
                cleanedCount: 0,
                cacheSizeEvictionCount: 0,
                dataCenterFetchCallCount: 0,
                maxAge,
                refreshRequestedPairs);
            return 0;
        }

        // The freshness probe above already identified every missing or stale pair, so
        // a second IndexedDB freshness scan here would only repeat the same answer.
        // Whole-cache maintenance is deferred off this path (see ScheduleMaintenance).
        var missing = refreshRequestedPairs
            ? requests
            : preCleanupState.MissingOrStaleRequests;
        var dataCenterFetchCallCount = missing
            .Select(request => request.dataCenter)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        if (missing.Count == 0)
        {
            _logger?.LogInformation("[IndexedDbMarketCache] All {Count} items already in cache", requests.Count);
            LastDecisionSnapshot = CreateDecisionSnapshot(
                requests,
                requestedItemCount,
                preCleanupState,
                fetchedCount: 0,
                verifiedCount: 0,
                cleanedCount: 0,
                cacheSizeEvictionCount: 0,
                dataCenterFetchCallCount: 0,
                maxAge,
                refreshRequestedPairs);
            return 0;
        }

        _logger?.LogInformation("[IndexedDbMarketCache] Fetching {MissingCount}/{TotalCount} items from Universalis",
            missing.Count, requests.Count);
        progress?.Report($"Fetching market data for {missing.Count} items...");

        var byDataCenter = missing
            .GroupBy(x => x.dataCenter, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var fetchedCount = 0;
        var storedCount = 0;

        // World metadata enriches upload timestamps, but the listings already carry
        // world names. Keep it off the critical path so a slow metadata endpoint
        // cannot hold a usable price refresh hostage.
        var worldData = await GetWorldDataForCachingAsync(ct);

        // Data centers are fetched concurrently (bounded); the Universalis client keeps
        // its own global request gate and spacing, so this only removes the serial wait
        // between data centers rather than raising the request rate past its limits.
        using var dataCenterGate = new SemaphoreSlim(MaxConcurrentDataCenterFetches);
        await Task.WhenAll(byDataCenter.Select(async dataCenterGroup =>
        {
            await dataCenterGate.WaitAsync(ct);
            try
            {
                var dataCenter = dataCenterGroup.Key;
                var requestedItemIds = dataCenterGroup
                    .Select(request => request.itemId)
                    .Distinct()
                    .ToArray();
                foreach (var itemIdBatch in requestedItemIds.Chunk(MarketFetchBatchSize))
                {
                    ct.ThrowIfCancellationRequested();
                    Dictionary<int, UniversalisResponse> fetchedData;
                    try
                    {
                        // Keep a small sale-history window (entries=5) because Universalis
                        // computes averagePrice / averagePriceNQ / averagePriceHQ from history
                        // and returns 0s when entries=0, while still keeping payloads small.
                        fetchedData = await _universalisService.GetMarketDataBulkAsync(
                            dataCenter,
                            itemIdBatch,
                            useParallel: true,
                            ct: ct,
                            historyEntriesPerItem: 5);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(
                            ex,
                            "[IndexedDbMarketCache] Failed to fetch batch from {DataCenter}",
                            dataCenter);
                        continue;
                    }

                    var entriesToCache = fetchedData
                        .Select(entry => (
                            entry.Key,
                            dataCenter,
                            ConvertUniversalisResponseToCachedData(
                                entry.Key,
                                dataCenter,
                                entry.Value,
                                worldData)))
                        .ToList();
                    if (entriesToCache.Count == 0)
                    {
                        continue;
                    }

                    var stored = await SetManyAsync(entriesToCache);
                    var fetchedTotal = Interlocked.Add(ref fetchedCount, entriesToCache.Count);
                    if (stored)
                    {
                        Interlocked.Add(ref storedCount, entriesToCache.Count);
                    }
                    progress?.Report(
                        $"Fetched {Math.Min(fetchedTotal, missing.Count)}/{missing.Count} market entries...");
                    _logger?.LogInformation(
                        "[IndexedDbMarketCache] Fetched and cached {FetchedCount}/{RequestedCount} items from {DataCenter} (stored={Stored})",
                        fetchedData.Count,
                        itemIdBatch.Length,
                        dataCenter,
                        stored);
                }
            }
            finally
            {
                dataCenterGate.Release();
            }
        }));

        _logger?.LogInformation("[IndexedDbMarketCache] Populate COMPLETE - Fetched: {Fetched}, Stored: {Stored}",
            fetchedCount, storedCount);

        LastDecisionSnapshot = CreateDecisionSnapshot(
            requests,
            requestedItemCount,
            preCleanupState,
            fetchedCount,
            storedCount,
            cleanedCount: 0,
            cacheSizeEvictionCount: 0,
            dataCenterFetchCallCount,
            maxAge,
            refreshRequestedPairs);

        ScheduleMaintenance(refreshRequestedPairs);
        return fetchedCount;
    }

    /// <summary>
    /// Queues whole-cache maintenance (stale sweep and size limits) to run after the
    /// interactive caller has consumed its evidence. Throttled to one run per
    /// <see cref="MaintenanceInterval"/>; it shares the populate gate so it never
    /// interleaves with a fetch/store pass.
    /// </summary>
    private void ScheduleMaintenance(bool refreshRequestedPairs)
    {
        var now = DateTime.UtcNow;
        if (now - _lastMaintenanceScheduledUtc < MaintenanceInterval ||
            Interlocked.CompareExchange(ref _maintenanceScheduled, 1, 0) != 0)
        {
            return;
        }

        _lastMaintenanceScheduledUtc = now;
        _ = RunDeferredMaintenanceAsync(refreshRequestedPairs);
    }

    private async Task RunDeferredMaintenanceAsync(bool refreshRequestedPairs)
    {
        try
        {
            await Task.Delay(MaintenanceDeferral);
            await _populateSemaphore.WaitAsync();
            try
            {
                await RunMaintenanceAsync(refreshRequestedPairs);
            }
            finally
            {
                _populateSemaphore.Release();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[IndexedDbMarketCache] Deferred cache maintenance failed");
        }
        finally
        {
            Interlocked.Exchange(ref _maintenanceScheduled, 0);
        }
    }

    private async Task RunMaintenanceAsync(bool refreshRequestedPairs)
    {
        // Runs under the populate gate: persist queued entries first so the sweep and size
        // limits see them, and a sweep never races a queued write of the same pair.
        await FlushPendingPersistCoreAsync();
        if (!refreshRequestedPairs)
        {
            var cleaned = await CleanupStaleAsync(MarketEvidencePolicyDefaults.RetainedCacheMaxAge);
            if (cleaned > 0)
            {
                _logger?.LogInformation("[IndexedDbMarketCache] Maintenance cleaned {Count} stale entries", cleaned);
            }
        }

        var stats = await GetStatsAsync();
        if (stats.ApproximateSizeBytes <= MaxCacheSizeBytes && stats.TotalEntries <= MaxCacheEntries)
        {
            return;
        }

        _logger?.LogWarning("[IndexedDbMarketCache] Cache size exceeded (size={Size}MB, entries={Entries}). Running emergency cleanup...",
            stats.ApproximateSizeBytes / 1024 / 1024, stats.TotalEntries);
        await CleanupStaleAsync(TimeSpan.FromMinutes(30));
        var newStats = await GetStatsAsync();
        var entriesOverLimit = Math.Max(0, newStats.TotalEntries - MaxCacheEntries);
        var sizeTargetEntries = newStats.ApproximateSizeBytes > MaxCacheSizeBytes * 0.8
            ? Math.Max(1, newStats.TotalEntries / 2)
            : 0;
        var entriesToEvict = Math.Max(entriesOverLimit, sizeTargetEntries);
        if (entriesToEvict <= 0)
        {
            return;
        }

        var legacyCleanupCount = await ClearUnindexedEntriesAsync(
            Math.Min(entriesToEvict, newStats.LegacyUnindexedEntries));
        if (legacyCleanupCount < entriesToEvict)
        {
            await ClearOldestEntriesAsync(entriesToEvict - legacyCleanupCount);
        }
    }

    /// <summary>
    /// Stores a batch, each entry merged with its retained reading (newest evidence per world)
    /// inside the same IndexedDB transaction that writes it, so nothing is read back across interop.
    /// </summary>
    private async Task<bool> SetManyAsync(IReadOnlyCollection<(int itemId, string dataCenter, CachedMarketData data)> entries)
    {
        if (entries.Count == 0)
        {
            return true;
        }

        var batchEntries = new List<IndexedDbMarketCacheBatchEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var key = GetKey(entry.itemId, entry.dataCenter);
            var data = WithOwnWorlds(entry.data);
            // A queued, not yet written fetch of this pair is newer than the stored reading:
            // fold its newer worlds in here, and this write supersedes the queued one.
            if (_pendingPersist.TryRemove((entry.itemId, entry.dataCenter), out var pending))
            {
                data = MarketEvidenceCacheMerger.PreferNewestWorldEvidence(pending, data);
            }

            batchEntries.Add(new IndexedDbMarketCacheBatchEntry
            {
                Key = key,
                Data = new IndexedDbMarketCacheEntry
                {
                    Key = key,
                    ItemId = entry.itemId,
                    DataCenter = entry.dataCenter,
                    FetchedAtUnix = data.FetchedAtUnix,
                    LastUploadTimeUnixMilliseconds = data.LastUploadTimeUnixMilliseconds,
                    DcAvgPrice = data.DCAveragePrice,
                    HqAvgPrice = data.HQAveragePrice,
                    Worlds = data.Worlds
                }
            });
        }

        try
        {
            await _jsRuntime.InvokeVoidAsync(
                "IndexedDB.mergeAndSaveMarketDataBatch",
                batchEntries,
                DateTimeToUnix(DateTime.UtcNow) - (long)RetainedEvidenceHorizon.TotalSeconds);
            _logger?.LogDebug("[IndexedDbMarketCache] Stored market data batch with {Count} entries", entries.Count);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error storing market data batch with {Count} entries", entries.Count);
            return false;
        }
    }

    /// <summary>
    /// Refetches exactly <paramref name="pairs"/> through the interactive Universalis client and
    /// returns the answers as soon as they land. Persisting them (with the same newest-world
    /// merge as <see cref="RefreshRequestedAsync"/>, done next to the store) is queued behind the
    /// caller, so the page never waits on IndexedDB; reads overlay the queue until it is written.
    /// </summary>
    public async Task<MarketPairRefreshResult> RefreshPairsAsync(
        IReadOnlyCollection<(int itemId, string dataCenter)> pairs,
        CancellationToken ct = default)
    {
        var stored = new ConcurrentDictionary<(int itemId, string dataCenter), CachedMarketData>();
        var failed = new ConcurrentBag<(int itemId, string dataCenter)>();
        var failures = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (pairs.Count == 0)
        {
            return new(stored, [], failures);
        }

        var worldData = await GetWorldDataForCachingAsync(ct);
        var batches = pairs
            .GroupBy(pair => pair.dataCenter, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => group.Select(pair => pair.itemId).Distinct().Chunk(InteractiveFetchBatchSize)
                .Select(itemIds => (dataCenter: group.Key, itemIds)))
            .ToArray();
        await Task.WhenAll(batches.Select(async batch =>
        {
            Dictionary<int, UniversalisResponse> fetched;
            try
            {
                var result = await _universalisService.GetInteractiveMarketDataAsync(batch.dataCenter, batch.itemIds, ct);
                fetched = result.Items;
                if (result.Failure != null)
                {
                    failures.AddOrUpdate(batch.dataCenter, result.Failure, (_, prior) => prior + "; " + result.Failure);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                fetched = [];
                failures.AddOrUpdate(batch.dataCenter, ex.Message, (_, prior) => prior + "; " + ex.Message);
            }

            foreach (var itemId in batch.itemIds.Where(itemId => !fetched.ContainsKey(itemId)))
            {
                failed.Add((itemId, batch.dataCenter));
            }

            if (fetched.Count == 0)
            {
                return;
            }

            foreach (var (itemId, response) in fetched)
            {
                var data = ConvertUniversalisResponseToCachedData(itemId, batch.dataCenter, response, worldData);
                stored[(itemId, batch.dataCenter)] = data;
                EnqueuePersist(itemId, batch.dataCenter, data);
            }
        }));

        ScheduleMaintenance(refreshRequestedPairs: false);
        return new(stored, failed.ToArray(), failures);
    }

    /// <summary>A copy whose world list is its own, so merging into it never touches a list someone else holds.</summary>
    private static CachedMarketData WithOwnWorlds(CachedMarketData data) => new()
    {
        ItemId = data.ItemId,
        DataCenter = data.DataCenter,
        FetchedAtUnix = data.FetchedAtUnix,
        LastUploadTimeUnixMilliseconds = data.LastUploadTimeUnixMilliseconds,
        DCAveragePrice = data.DCAveragePrice,
        HQAveragePrice = data.HQAveragePrice,
        Worlds = new List<CachedWorldData>(data.Worlds)
    };

    private bool TryGetPending(int itemId, string dataCenter, long cutoffUnix, out CachedMarketData data)
    {
        if (_pendingPersist.TryGetValue((itemId, dataCenter), out var pending) && pending.FetchedAtUnix > cutoffUnix)
        {
            data = WithOwnWorlds(pending);
            return true;
        }

        data = null!;
        return false;
    }

    private bool IsPendingFresh((int itemId, string dataCenter) pair, long cutoffUnix) =>
        _pendingPersist.TryGetValue(pair, out var pending) && pending.FetchedAtUnix > cutoffUnix;

    /// <summary>
    /// Queues one fetched entry for persistence. A pair already queued is replaced by the newer
    /// fetch, keeping any newer world evidence the queued one carried.
    /// </summary>
    private void EnqueuePersist(int itemId, string dataCenter, CachedMarketData data)
    {
        var copy = WithOwnWorlds(data);
        _pendingPersist.AddOrUpdate((itemId, dataCenter), copy,
            (_, queued) => MarketEvidenceCacheMerger.PreferNewestWorldEvidence(queued, copy));
        SchedulePersistFlush();
    }

    private void SchedulePersistFlush()
    {
        if (Interlocked.CompareExchange(ref _persistFlushScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = RunPersistFlushAsync();
    }

    /// <summary>
    /// The single background flusher: waits a short coalescing window (skipped once a full
    /// chunk is queued), then writes everything queued under the populate gate.
    /// </summary>
    private async Task RunPersistFlushAsync()
    {
        try
        {
            if (_pendingPersist.Count < PersistChunkSize)
            {
                await Task.Delay(PersistCoalesceWindow);
            }

            await _populateSemaphore.WaitAsync();
            try
            {
                await FlushPendingPersistCoreAsync();
            }
            finally
            {
                _populateSemaphore.Release();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[IndexedDbMarketCache] Background market cache write failed");
        }
        finally
        {
            Interlocked.Exchange(ref _persistFlushScheduled, 0);
        }

        // Entries queued after the last chunk was taken get their own flush.
        if (!_pendingPersist.IsEmpty)
        {
            SchedulePersistFlush();
        }
    }

    /// <summary>
    /// Writes every queued entry in chunks, merged with the stored reading inside one IndexedDB
    /// transaction per chunk. Runs under the populate gate. An entry leaves the queue only once
    /// written (or once its write failed), and only if no newer fetch replaced it meanwhile.
    /// </summary>
    private async Task FlushPendingPersistCoreAsync()
    {
        while (!_pendingPersist.IsEmpty)
        {
            var chunk = _pendingPersist.Take(PersistChunkSize).ToArray();
            if (chunk.Length == 0)
            {
                return;
            }

            var batchEntries = chunk.Select(pair =>
            {
                var key = GetKey(pair.Key.itemId, pair.Key.dataCenter);
                return new IndexedDbMarketCacheBatchEntry
                {
                    Key = key,
                    Data = new IndexedDbMarketCacheEntry
                    {
                        Key = key,
                        ItemId = pair.Key.itemId,
                        DataCenter = pair.Key.dataCenter,
                        FetchedAtUnix = pair.Value.FetchedAtUnix,
                        LastUploadTimeUnixMilliseconds = pair.Value.LastUploadTimeUnixMilliseconds,
                        DcAvgPrice = pair.Value.DCAveragePrice,
                        HqAvgPrice = pair.Value.HQAveragePrice,
                        Worlds = pair.Value.Worlds
                    }
                };
            }).ToList();

            try
            {
                await _jsRuntime.InvokeVoidAsync(
                    "IndexedDB.mergeAndSaveMarketDataBatch",
                    batchEntries,
                    DateTimeToUnix(DateTime.UtcNow) - (long)RetainedEvidenceHorizon.TotalSeconds);
                _logger?.LogDebug("[IndexedDbMarketCache] Persisted {Count} queued market entries", chunk.Length);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "[IndexedDbMarketCache] Could not persist {Count} fetched market entries; they price this session only",
                    chunk.Length);
            }

            foreach (var pair in chunk)
            {
                // Only the exact entry written leaves; a newer fetch queued meanwhile stays.
                _pendingPersist.TryRemove(pair);
            }

            await MainThreadYield.Async();
        }
    }

    private async Task<RequestedCacheState> AnalyzeRequestedCacheAsync(
        IReadOnlyCollection<(int itemId, string dataCenter)> requests,
        TimeSpan maxAge)
    {
        var cutoffUnix = DateTimeToUnix(DateTime.UtcNow) - (long)maxAge.TotalSeconds;
        var requestsByKey = new Dictionary<string, (int itemId, string dataCenter)>();

        foreach (var request in requests)
        {
            requestsByKey.TryAdd(GetKey(request.itemId, request.dataCenter), request);
        }

        try
        {
            var entries = await _jsRuntime.InvokeAsync<List<IndexedDbMarketCacheFreshness>>(
                "IndexedDB.getMarketDataFreshness",
                // Cast to object so the keys are passed as one argument; a bare
                // string[] would covariantly bind as the params array itself.
                (object)requestsByKey.Keys.ToArray());

            var presentKeys = new HashSet<string>(StringComparer.Ordinal);
            var freshKeys = new HashSet<string>(StringComparer.Ordinal);
            var staleKeys = new HashSet<string>(StringComparer.Ordinal);

            // Entries still queued for persistence count as stored, with their own fetch time.
            foreach (var (key, request) in requestsByKey)
            {
                if (!_pendingPersist.TryGetValue(request, out var pending))
                {
                    continue;
                }

                presentKeys.Add(key);
                (pending.FetchedAtUnix > cutoffUnix ? freshKeys : staleKeys).Add(key);
            }

            foreach (var entry in entries ?? new List<IndexedDbMarketCacheFreshness>())
            {
                if (!requestsByKey.ContainsKey(entry.Key))
                {
                    continue;
                }

                if (!presentKeys.Add(entry.Key))
                {
                    continue;
                }

                if (entry.FetchedAtUnix <= cutoffUnix)
                {
                    staleKeys.Add(entry.Key);
                }
                else
                {
                    freshKeys.Add(entry.Key);
                }
            }

            var missingOrStale = new List<(int itemId, string dataCenter)>();
            foreach (var request in requests)
            {
                if (!freshKeys.Contains(GetKey(request.itemId, request.dataCenter)))
                {
                    missingOrStale.Add(request);
                }
            }

            return new RequestedCacheState(
                freshKeys.Count,
                staleKeys.Count,
                requestsByKey.Count - presentKeys.Count,
                missingOrStale);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error analyzing requested cache state");
            return new RequestedCacheState(0, 0, requestsByKey.Count, requests.ToList());
        }
    }

    private static MarketCacheDecisionSnapshot CreateDecisionSnapshot(
        IReadOnlyCollection<(int itemId, string dataCenter)> requests,
        int requestedItemCount,
        RequestedCacheState preCleanupState,
        int fetchedCount,
        int verifiedCount,
        int cleanedCount,
        int cacheSizeEvictionCount,
        int dataCenterFetchCallCount,
        TimeSpan? maxAge,
        bool refreshRequestedPairs)
    {
        return new MarketCacheDecisionSnapshot
        {
            RequestedItemCount = requestedItemCount,
            RequestedPairCount = requests.Count,
            FreshHitCount = preCleanupState.FreshHitCount,
            StaleExistingEntryCount = preCleanupState.StaleEntryCount,
            MissingEntryCount = preCleanupState.MissingEntryCount,
            OrdinaryFetchedPairCount = refreshRequestedPairs ? 0 : fetchedCount,
            ForcedRefreshPairCount = refreshRequestedPairs ? fetchedCount : 0,
            DataCenterFetchCallCount = dataCenterFetchCallCount,
            CleanupStaleDeletionCount = cleanedCount,
            CacheSizeEvictionCount = cacheSizeEvictionCount,
            VerificationFailureCount = Math.Max(0, fetchedCount - verifiedCount),
            MaxAge = maxAge,
            RefreshRequestedPairs = refreshRequestedPairs,
            Trigger = refreshRequestedPairs ? "refresh-requested-pairs" : "ensure-populated"
        };
    }

    private async Task<WorldData?> GetWorldDataForCachingAsync(CancellationToken ct)
    {
        if (_universalisService.GetCachedWorldData() is { } cached)
        {
            return cached;
        }

        using var enrichmentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        enrichmentCts.CancelAfter(WorldMetadataEnrichmentBudget);
        try
        {
            return await _universalisService.GetWorldDataAsync(enrichmentCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger?.LogInformation(
                "[IndexedDbMarketCache] World metadata exceeded the {BudgetMs}ms enrichment budget; continuing with listing world names",
                WorldMetadataEnrichmentBudget.TotalMilliseconds);
            return null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[IndexedDbMarketCache] World metadata unavailable; caching data without per-world upload mapping");
            return null;
        }
    }

    private sealed record RequestedCacheState(
        int FreshHitCount,
        int StaleEntryCount,
        int MissingEntryCount,
        List<(int itemId, string dataCenter)> MissingOrStaleRequests);

    public async Task<int> CleanupStaleAsync(TimeSpan maxAge)
    {
        var cutoffUnix = DateTimeToUnix(DateTime.UtcNow) - (long)maxAge.TotalSeconds;

        try
        {
            var deleted = await _jsRuntime.InvokeAsync<int>("IndexedDB.deleteStaleMarketData", cutoffUnix);
            if (deleted > 0)
            {
                _logger?.LogInformation("[IndexedDbMarketCache] Cleaned up {Count} stale entries (older than {MaxAge})", deleted, maxAge);
            }
            return deleted;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error cleaning up stale entries");
            return 0;
        }
    }

    private async Task<int> ClearUnindexedEntriesAsync(int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        try
        {
            return await _jsRuntime.InvokeAsync<int>("IndexedDB.deleteUnindexedMarketData", count);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error clearing legacy unindexed entries");
            return 0;
        }
    }

    /// <summary>
    /// Clears the oldest N timestamp-indexed entries from the cache.
    /// </summary>
    public async Task<int> ClearOldestEntriesAsync(int count)
    {
        try
        {
            var deleted = await _jsRuntime.InvokeAsync<int>("IndexedDB.deleteOldestEntries", count);
            _logger?.LogWarning("[IndexedDbMarketCache] Emergency cleanup: removed {Deleted} oldest entries", deleted);
            return deleted;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error clearing oldest entries");
            return 0;
        }
    }

    public async Task<CacheStats> GetStatsAsync()
    {
        var cutoffUnix = DateTimeToUnix(DateTime.UtcNow.AddHours(-1));

        try
        {
            var stats = await _jsRuntime.InvokeAsync<IndexedDbCacheStats>("IndexedDB.getMarketCacheStats", cutoffUnix);

            return new CacheStats
            {
                TotalEntries = stats.Total,
                ValidEntries = stats.Valid,
                StaleEntries = stats.Stale,
                LegacyUnindexedEntries = stats.LegacyUnindexed,
                OldestEntry = stats.OldestUnix > 0 ? UnixToDateTimeOffset(stats.OldestUnix).DateTime : null,
                NewestEntry = stats.NewestUnix > 0 ? UnixToDateTimeOffset(stats.NewestUnix).DateTime : null,
                ApproximateSizeBytes = stats.SizeBytes
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[IndexedDbMarketCache] Error getting stats");
            return new CacheStats();
        }
    }

    private CachedMarketData ConvertUniversalisResponseToCachedData(
        int itemId,
        string dataCenter,
        UniversalisResponse response,
        WorldData? worldData)
    {
        _logger?.LogDebug("[IndexedDbMarketCache] Converting response for {ItemId}@{DC} with {ListingCount} listings",
            itemId, dataCenter, response.Listings.Count);

        var now = DateTime.UtcNow;
        var nowUnix = DateTimeToUnix(now);
        _logger?.LogDebug("[IndexedDbMarketCache] Setting FetchedAtUnix={Now} for {ItemId}@{DC}", nowUnix, itemId, dataCenter);

        return UniversalisMarketDataMapper.ToCachedMarketData(itemId, dataCenter, response, worldData, now);
    }
}

/// <summary>
/// Data structure for IndexedDB market cache entries.
/// Uses Unix timestamp (long) instead of DateTime to avoid serialization issues.
/// </summary>
public class IndexedDbMarketCacheEntry
{
    public string Key { get; set; } = string.Empty;
    public int ItemId { get; set; }
    public string DataCenter { get; set; } = string.Empty;
    public long FetchedAtUnix { get; set; }  // Unix timestamp in seconds
    public long? LastUploadTimeUnixMilliseconds { get; set; }
    public decimal DcAvgPrice { get; set; }
    public decimal? HqAvgPrice { get; set; }
    public List<CachedWorldData> Worlds { get; set; } = new();
}

public class IndexedDbMarketCacheBatchEntry
{
    public string Key { get; set; } = string.Empty;
    public IndexedDbMarketCacheEntry Data { get; set; } = new();
}

/// <summary>
/// Freshness metadata for a market cache entry, without world/listing payloads.
/// Used by cache-state probes that only need timestamps.
/// </summary>
public class IndexedDbMarketCacheFreshness
{
    public string Key { get; set; } = string.Empty;
    public long FetchedAtUnix { get; set; }
}

/// <summary>
/// Statistics returned from IndexedDB.
/// </summary>
public class IndexedDbCacheStats
{
    public int Total { get; set; }
    public int Valid { get; set; }
    public int Stale { get; set; }
    public int LegacyUnindexed { get; set; }
    public long OldestUnix { get; set; }  // Unix timestamp
    public long NewestUnix { get; set; }  // Unix timestamp
    public long SizeBytes { get; set; }
}
