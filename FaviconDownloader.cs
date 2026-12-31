using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using KeeFetch.FetchProfiles;
using KeeFetch.IconProviders;
using KeeFetch.IconSelection;

namespace KeeFetch
{
    /// <summary>
    /// Collects provider candidates, ranks by tier/score, and selects the best favicon result.
    /// </summary>
    internal sealed class FaviconDownloader
    {
        internal static readonly string[] DefaultProviderOrder = new[]
        {
            "Direct Site",
            "Twenty Icons",
            "DuckDuckGo",
            "Google",
            "Yandex",
            "Favicone",
            "Icon Horse"
        };

        private static readonly Dictionary<string, Func<IIconProvider>> ProviderFactories =
            new Dictionary<string, Func<IIconProvider>>(StringComparer.OrdinalIgnoreCase)
            {
                { "direct-site", () => new DirectSiteProvider() },
                { "twenty-icons", () => new TwentyIconsProvider() },
                { "duckduckgo", () => new DuckDuckGoProvider() },
                { "google", () => new GoogleProvider() },
                { "yandex", () => new YandexProvider() },
                { "favicone", () => new FaviconeProvider() },
                { "icon-horse", () => new IconHorseProvider() }
            };

        // HTTP origin keys already normalize scheme and host. Preserve the exact package ID sent to Play.
        private static readonly ConcurrentDictionary<string, CachedIconEntry> DownloadCache =
            new ConcurrentDictionary<string, CachedIconEntry>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, CachedNegativeEntry> NegativeDownloadCache =
            new ConcurrentDictionary<string, CachedNegativeEntry>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, Lazy<Task<FaviconResult>>> InFlightDownloads =
            new ConcurrentDictionary<string, Lazy<Task<FaviconResult>>>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProviderSemaphores =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        private readonly Configuration config;
        private readonly IconSelector selector = new IconSelector();
        private readonly FetchExecutionPolicy policy;
        private readonly string policyFingerprint;
        private readonly ConcurrentDictionary<string, ProviderHealthState> providerHealth =
            new ConcurrentDictionary<string, ProviderHealthState>(StringComparer.OrdinalIgnoreCase);

        // Instance-scoped third-party provider candidate cache and in-flight
        // coalescer: deduplicates resolver queries across http/https or
        // androidapp->domain lookups within a single run without leaking state
        // across policies, profiles (e.g. Privacy), or separate instances.
        private readonly ConcurrentDictionary<string, List<IconCandidate>> providerCandidateCache =
            new ConcurrentDictionary<string, List<IconCandidate>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Lazy<Task<ProviderLookupOutcome>>> inFlightProviderLookups =
            new ConcurrentDictionary<string, Lazy<Task<ProviderLookupOutcome>>>(StringComparer.OrdinalIgnoreCase);

        internal static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(2);
        private readonly bool retainProviderImages;
        private const int MinProviderSliceMs = 1000;

        /// <summary>Configured cap for a single Google Play store lookup.</summary>
        private const int AndroidStoreLookupMaxMs = 7000;

        public FaviconDownloader(Configuration config)
        {
            this.config = config;
            this.policy = FetchExecutionPolicy.Resolve(config);
            retainProviderImages = !config.ReviewFirst;
            this.policyFingerprint = this.policy.Fingerprint();
        }

        /// <summary>
        /// The single authoritative execution policy this instance runs with,
        /// resolved once from the managed catalog or the custom configuration.
        /// </summary>
        internal FetchExecutionPolicy ResolvedPolicy
        {
            get { return policy; }
        }

        /// <summary>
        /// Raises the per-host connection limit for concurrent icon downloads.
        /// TLS protocol selection lives on KeeFetch's own <see cref="SharedHttp"/>
        /// handler (TLS 1.2/1.3); assigning <c>ServicePointManager.SecurityProtocol</c>
        /// here would change every connection in the KeePass process.
        /// </summary>
        public static void SetupTls()
        {
            try
            {
                if (ServicePointManager.DefaultConnectionLimit < 24)
                    ServicePointManager.DefaultConnectionLimit = 24;
                ServicePointManager.MaxServicePointIdleTime = 10000;
            }
            catch (Exception ex)
            {
                Logger.Warn("SetupTls", ex);
            }
        }

        /// <summary>
        /// Enables or disables acceptance of self-signed certificates for KeeFetch's
        /// own HTTP client only. Calls must be balanced.
        /// </summary>
        public static void SetupSelfSignedCerts(bool allow)
        {
            SharedHttp.SetAllowSelfSignedCertificates(allow);
        }

        public static byte[] GetCachedIcon(string cacheKey)
        {
            if (string.IsNullOrWhiteSpace(cacheKey))
                return null;

            CachedIconEntry entry;
            DownloadCache.TryGetValue(cacheKey, out entry);
            return entry != null ? entry.IconData : null;
        }

        internal static CachedIconEntry GetCachedEntry(string cacheKey)
        {
            if (string.IsNullOrWhiteSpace(cacheKey))
                return null;

            CachedIconEntry entry;
            DownloadCache.TryGetValue(cacheKey, out entry);
            return entry;
        }

        public static void CacheIcon(string cacheKey, byte[] iconData)
        {
            CacheIcon(cacheKey, iconData, "Cache", IconTier.SiteCanonical, false, "cache-hit");
        }

        internal static void CacheIcon(string cacheKey, byte[] iconData, string provider,
            IconTier selectedTier, bool wasSyntheticFallback, string diagnosticsSummary)
        {
            CacheIcon(cacheKey, iconData, provider, selectedTier, wasSyntheticFallback,
                diagnosticsSummary, null);
        }

        internal static void CacheIcon(string cacheKey, byte[] iconData, string provider,
            IconTier selectedTier, bool wasSyntheticFallback, string diagnosticsSummary,
            string policyFingerprint)
        {
            if (string.IsNullOrWhiteSpace(cacheKey) || iconData == null)
                return;

            DownloadCache[cacheKey] = new CachedIconEntry
            {
                IconData = iconData,
                Provider = string.IsNullOrWhiteSpace(provider) ? "Cache" : provider,
                SelectedTier = selectedTier,
                WasSyntheticFallback = wasSyntheticFallback,
                DiagnosticsSummary = string.IsNullOrWhiteSpace(diagnosticsSummary) ? "cache-hit" : diagnosticsSummary,
                PolicyFingerprint = policyFingerprint
            };
        }

        // Keep strict results separate from legacy and unscoped positive hits.
        // In-flight requests and negative entries already include the fingerprint.
        private string PositiveCacheKey(string cacheKey)
        {
            return policy.StrictSameOrigin ? policyFingerprint + "|" + cacheKey : cacheKey;
        }

        private CachedIconEntry GetCachedEntryForPolicy(string cacheKey)
        {
            var entry = GetCachedEntry(PositiveCacheKey(cacheKey));
            if (entry == null)
                return null;
            if (entry.PolicyFingerprint != null &&
                !string.Equals(entry.PolicyFingerprint, policyFingerprint, StringComparison.Ordinal))
            {
                return null;
            }
            return entry;
        }

        private static bool TryGetFreshNegativeEntry(string key, out CachedNegativeEntry entry)
        {
            if (NegativeDownloadCache.TryGetValue(key, out entry))
            {
                if (entry != null && entry.ExpiresAtUtc > DateTime.UtcNow)
                    return true;

                CachedNegativeEntry expired;
                NegativeDownloadCache.TryRemove(key, out expired);
            }
            entry = null;
            return false;
        }

        public static void ClearCache()
        {
            DownloadCache.Clear();
            NegativeDownloadCache.Clear();
            InFlightDownloads.Clear();
        }

        internal const string ScopedIpv6Diagnostic =
            "Scoped IPv6 address blocked by policy. Use a host name for this site.";

        public async Task<FaviconResult> DownloadAsync(string url, CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            var stopwatch = Stopwatch.StartNew();

            int timeoutMs = policy.CumulativeTimeoutMs;
            int maxSize = config.MaxIconSize;

            if (AndroidAppMapper.IsAndroidUrl(url))
            {
                if (policy.StrictSameOrigin)
                    return new FaviconResult
                    {
                        Status = FaviconStatus.BlockedByPolicy,
                        DiagnosticsSummary = "Android lookup blocked by policy. A web address is required."
                    };

                var androidResult = await DownloadAndroidWithCoalescingAsync(url, maxSize, timeoutMs,
                    stopwatch, token).ConfigureAwait(false);
                androidResult.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
                return androidResult;
            }

            Uri normalizedUri;
            if (!Util.TryParseHttpUri(url, config.PrefixUrls, out normalizedUri))
            {
                return new FaviconResult
                {
                    Status = FaviconStatus.NotFound,
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
                };
            }

            string cacheKey = Util.GetNormalizedOriginKey(normalizedUri);
            if (cacheKey == null)
                return new FaviconResult
                {
                    Status = FaviconStatus.BlockedByPolicy,
                    DiagnosticsSummary = ScopedIpv6Diagnostic
                };

            string host = normalizedUri.Host;
            bool isPrivate = Util.IsPrivateHost(host);

            var cached = GetCachedEntryForPolicy(cacheKey);
            if (cached != null)
            {
                var cachedResult = BuildCachedResult(cached, host, cacheKey);
                cachedResult.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
                return cachedResult;
            }

            string inFlightKey = BuildInFlightKey(cacheKey, maxSize);
            CachedNegativeEntry negativeEntry;
            if (TryGetFreshNegativeEntry(inFlightKey, out negativeEntry))
            {
                var negativeResult = BuildNegativeCachedResult(negativeEntry, host, cacheKey);
                negativeResult.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
                return negativeResult;
            }

            var lazyDownload = new Lazy<Task<FaviconResult>>(
                () => DownloadParsedHttpAsync(url, normalizedUri, host, cacheKey, isPrivate,
                    maxSize, timeoutMs, token),
                LazyThreadSafetyMode.ExecutionAndPublication);
            var activeDownload = InFlightDownloads.GetOrAdd(inFlightKey, lazyDownload);
            bool isOwner = ReferenceEquals(activeDownload, lazyDownload);

            FaviconResult result;
            try
            {
                // Non-owners must be able to abort their own await without
                // depending on the owner's cancellation token.
                result = isOwner
                    ? await activeDownload.Value.ConfigureAwait(false)
                    : await AwaitWithCancellationAsync(activeDownload.Value, token).ConfigureAwait(false);
            }
            finally
            {
                if (isOwner)
                {
                    Lazy<Task<FaviconResult>> ignored;
                    InFlightDownloads.TryRemove(inFlightKey, out ignored);
                }
            }

            result.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            // Transient failures (timeouts and provider errors) must not poison
            // later entries in the same batch; only definitive misses are negative-cached.
            if (isOwner && result.Status == FaviconStatus.NotFound && !HasTransientFailureMetric(result))
                CacheNegativeResult(inFlightKey, result);

            return isOwner
                ? result
                : BuildCoalescedResult(result, stopwatch.ElapsedMilliseconds);
        }

        private static async Task<T> AwaitWithCancellationAsync<T>(Task<T> task, CancellationToken token)
        {
            var cancelled = new TaskCompletionSource<bool>();
            using (token.Register(delegate { cancelled.TrySetResult(true); }))
            {
                Task completed = await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
                if (ReferenceEquals(completed, cancelled.Task))
                    throw new OperationCanceledException(token);
                return await task.ConfigureAwait(false);
            }
        }

        private static bool HasTransientFailureMetric(FaviconResult result)
        {
            if (result == null || result.ProviderMetrics == null)
                return false;
            foreach (ProviderAttemptMetric metric in result.ProviderMetrics)
            {
                if (metric != null && (metric.Outcome == "timeout" || metric.Outcome == "error"))
                    return true;
            }
            return false;
        }

        private async Task<FaviconResult> DownloadParsedHttpAsync(string originalUrl, Uri normalizedUri,
            string host, string cacheKey, bool isPrivate, int maxSize, int timeoutMs, CancellationToken token)
        {
            var request = new IconRequest
            {
                OriginalUrl = originalUrl,
                TargetHost = host,
                TargetOrigin = policy.StrictSameOrigin
                    ? normalizedUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
                    : normalizedUri.GetLeftPart(UriPartial.Authority),
                CacheKey = cacheKey,
                MaxIconSize = maxSize,
                TimeoutMs = timeoutMs,
                AllowPrivateResponse = isPrivate,
                OriginPolicy = policy.StrictSameOrigin ? new SameOriginPolicy(normalizedUri) : null
            };

            var collection = await CollectCandidatesAsync(request, isPrivate, token).ConfigureAwait(false);
            var selection = selector.Select(collection.Candidates, collection.AttemptedProviders,
                policy.AllowSyntheticFallbacks);
            bool blocked = request.OriginPolicy != null && request.OriginPolicy.Blocked;
            if (blocked)
                selection.DiagnosticsSummary = "Cross-origin request blocked by policy. " +
                    selection.DiagnosticsSummary;
            var result = BuildResultFromSelection(selection, host, cacheKey, maxSize);
            if (blocked && result.Status == FaviconStatus.NotFound)
                result.Status = FaviconStatus.BlockedByPolicy;
            result.ProviderMetrics = collection.ProviderMetrics;
            if (collection.CumulativeBudgetExhausted)
            {
                result.DiagnosticsSummary = string.IsNullOrWhiteSpace(result.DiagnosticsSummary)
                    ? "cumulative-budget-exhausted"
                    : result.DiagnosticsSummary + "; cumulative-budget-exhausted";
            }
            return result;
        }

        private async Task<FaviconResult> DownloadAndroidWithCoalescingAsync(string url, int maxSize,
            int timeoutMs, Stopwatch stopwatch, CancellationToken token)
        {
            string packageName = AndroidAppMapper.GetPackageName(url);
            if (string.IsNullOrWhiteSpace(packageName))
                return await DownloadAndroidIconAsync(url, null, maxSize, timeoutMs, token).ConfigureAwait(false);

            string androidCacheKey = "androidapp://" + packageName;
            var cached = GetCachedEntryForPolicy(androidCacheKey);
            if (cached != null)
            {
                var cachedResult = BuildCachedResult(cached, packageName, androidCacheKey);
                cachedResult.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
                return cachedResult;
            }

            string inFlightKey = BuildInFlightKey(androidCacheKey, maxSize);
            CachedNegativeEntry negativeEntry;
            if (TryGetFreshNegativeEntry(inFlightKey, out negativeEntry))
            {
                var negativeResult = BuildNegativeCachedResult(negativeEntry, packageName, androidCacheKey);
                negativeResult.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
                return negativeResult;
            }

            var lazyDownload = new Lazy<Task<FaviconResult>>(
                () => DownloadAndroidIconAsync(url, androidCacheKey, maxSize, timeoutMs, token),
                LazyThreadSafetyMode.ExecutionAndPublication);
            var activeDownload = InFlightDownloads.GetOrAdd(inFlightKey, lazyDownload);
            bool isOwner = ReferenceEquals(activeDownload, lazyDownload);

            FaviconResult result;
            try
            {
                result = isOwner
                    ? await activeDownload.Value.ConfigureAwait(false)
                    : await AwaitWithCancellationAsync(activeDownload.Value, token).ConfigureAwait(false);
            }
            finally
            {
                if (isOwner)
                {
                    Lazy<Task<FaviconResult>> ignored;
                    InFlightDownloads.TryRemove(inFlightKey, out ignored);
                }
            }

            if (isOwner && result.Status == FaviconStatus.NotFound && !HasTransientFailureMetric(result))
            {
                CacheNegativeResult(inFlightKey, result);
            }

            return isOwner
                ? result
                : BuildCoalescedResult(result, stopwatch.ElapsedMilliseconds);
        }

        private async Task<FaviconResult> DownloadAndroidIconAsync(string url, string androidCacheKey,
            int maxSize, int timeoutMs, CancellationToken token)
        {
            // One outer clock bounds the complete Android request: the domain
            // resolver phase and any Google Play phase share the policy's single
            // cumulative budget instead of each receiving an independent budget.
            var requestStopwatch = Stopwatch.StartNew();

            var providerMetrics = new List<ProviderAttemptMetric>();
            string packageName = AndroidAppMapper.GetPackageName(url);
            string mappedDomain = AndroidAppMapper.MapToWebDomain(url);
            string guessedDomain = string.IsNullOrWhiteSpace(mappedDomain)
                ? AndroidAppMapper.TryGuessFromPackage(packageName)
                : null;

            string resolvedDomain = !string.IsNullOrWhiteSpace(mappedDomain)
                ? mappedDomain
                : guessedDomain;

            var combinedCandidates = new List<IconCandidate>();
            var attemptedProviders = new List<string>();
            bool androidStoreSkipped = false;

            string hostForResult = resolvedDomain ?? packageName;

            if (!string.IsNullOrWhiteSpace(resolvedDomain))
            {
                Uri domainUri;
                if (Util.TryParseHttpUri("https://" + resolvedDomain, true, out domainUri))
                {
                    // Several packages can share a domain. Only resolver candidates
                    // are reusable across them; each package needs its own selection.
                    var domainRequest = new IconRequest
                    {
                        OriginalUrl = url,
                        TargetHost = resolvedDomain,
                        TargetOrigin = domainUri.GetLeftPart(UriPartial.Authority),
                        CacheKey = Util.GetNormalizedOriginKey(domainUri),
                        TargetPackageName = packageName,
                        MaxIconSize = maxSize,
                        TimeoutMs = timeoutMs,
                        AllowPrivateResponse = Util.IsPrivateHost(resolvedDomain)
                    };

                    var collected = await CollectCandidatesAsync(domainRequest,
                        Util.IsPrivateHost(resolvedDomain), token,
                        requestStopwatch.ElapsedMilliseconds).ConfigureAwait(false);
                    combinedCandidates.AddRange(collected.Candidates);
                    attemptedProviders.AddRange(collected.AttemptedProviders);
                    providerMetrics.AddRange(collected.ProviderMetrics);
                }
            }

            // The Google Play store lookup is a third-party network path and is
            // therefore gated by the explicit policy flag (Privacy: denied).
            if (!string.IsNullOrWhiteSpace(packageName) && policy.AllowAndroidStoreLookup)
            {
                token.ThrowIfCancellationRequested();

                long remainingMs = policy.CumulativeTimeoutMs - requestStopwatch.ElapsedMilliseconds;
                if (remainingMs >= MinProviderSliceMs)
                {
                    attemptedProviders.Add("Google Play");
                    var playStopwatch = Stopwatch.StartNew();
                    int playBudgetMs = (int)Math.Min(AndroidStoreLookupMaxMs, remainingMs);
                    var playCandidate = await AndroidAppMapper.FetchGooglePlayIconCandidateAsync(
                        packageName, playBudgetMs, token).ConfigureAwait(false);
                    providerMetrics.Add(new ProviderAttemptMetric("Google Play",
                        playStopwatch.ElapsedMilliseconds, playCandidate != null ? 1 : 0,
                        playCandidate != null ? "candidate" : "empty"));
                    if (playCandidate != null)
                    {
                        if (string.IsNullOrWhiteSpace(playCandidate.TargetHost))
                            playCandidate.TargetHost = hostForResult;
                        combinedCandidates.Add(playCandidate);
                    }
                }
                else
                {
                    androidStoreSkipped = true;
                    providerMetrics.Add(new ProviderAttemptMetric("Google Play", 0, 0,
                        "skipped-budget-exhausted"));
                }
            }

            var selection = selector.Select(combinedCandidates, attemptedProviders,
                policy.AllowSyntheticFallbacks);
            if (androidStoreSkipped)
            {
                selection.DiagnosticsSummary = string.IsNullOrWhiteSpace(selection.DiagnosticsSummary)
                    ? "android-store-skipped-budget-exhausted"
                    : selection.DiagnosticsSummary + "; android-store-skipped-budget-exhausted";
            }
            var result = BuildResultFromSelection(selection, hostForResult, androidCacheKey, maxSize);
            result.ProviderMetrics = providerMetrics;
            result.ElapsedMilliseconds = requestStopwatch.ElapsedMilliseconds;
            return result;
        }

        /// <param name="preElapsedMs">
        /// Milliseconds of the policy cumulative budget already consumed by an
        /// outer phase (e.g. Android package resolution) before this chain runs.
        /// </param>
        private async Task<CandidateCollectionResult> CollectCandidatesAsync(IconRequest request,
            bool isPrivateTarget, CancellationToken token, long preElapsedMs = 0)
        {
            var result = new CandidateCollectionResult();
            var providers = BuildProviderPipeline(isPrivateTarget);
            if (providers.Count == 0)
                return result;

            var stopwatch = Stopwatch.StartNew();

            foreach (var provider in providers)
            {
                token.ThrowIfCancellationRequested();
                result.AttemptedProviders.Add(provider.Name);

                // The cumulative budget is a hard wall-clock ceiling over the
                // whole pipeline; exhaustion is surfaced explicitly instead of
                // silently degrading to not-found.
                int remaining = (int)Math.Max(0, policy.CumulativeTimeoutMs - preElapsedMs - stopwatch.ElapsedMilliseconds);
                if (remaining < MinProviderSliceMs)
                {
                    result.CumulativeBudgetExhausted = true;
                    break;
                }

                int budgetMs = IsPrimaryProvider(provider)
                    ? policy.PrimaryTimeoutMs
                    : policy.FallbackTimeoutMs;
                int deadlineMs = Math.Min(budgetMs, remaining);

                var providerRequest = CloneRequest(request, deadlineMs);

                // Third-party resolvers depend strictly on (provider, host, maxSize),
                // not on scheme/port. Deduplicate within this downloader instance so
                // http:// + https:// or androidapp->domain lookups share one call.
                bool useProviderCache = !IsPrimaryProvider(provider) &&
                                        !string.IsNullOrWhiteSpace(providerRequest.TargetHost);
                string providerCacheKey = useProviderCache
                    ? BuildProviderCacheKey(provider.Name, providerRequest.TargetHost, providerRequest.MaxIconSize)
                    : null;

                List<IconCandidate> cachedCandidates;
                if (useProviderCache && providerCandidateCache.TryGetValue(providerCacheKey, out cachedCandidates))
                {
                    int cachedCount = cachedCandidates != null ? cachedCandidates.Count : 0;
                    result.ProviderMetrics.Add(new ProviderAttemptMetric(provider.Name, 0,
                        cachedCount, cachedCount > 0 ? "candidate" : "empty"));
                    if (cachedCount > 0)
                    {
                        foreach (var cachedCandidate in cachedCandidates)
                            result.Candidates.Add(CloneCandidate(cachedCandidate));
                        if (CanStopEarly(provider, result.Candidates))
                            break;
                    }
                    continue;
                }

                IReadOnlyList<IconCandidate> candidates = null;
                var providerStopwatch = Stopwatch.StartNew();
                string providerOutcome = "empty";
                int candidateCount = 0;

                if (useProviderCache)
                {
                    var lookupOutcome = await ExecuteSharedThirdPartyProviderAsync(
                        provider, providerRequest, providerCacheKey, deadlineMs, token).ConfigureAwait(false);
                    candidates = lookupOutcome.Candidates;
                    candidateCount = candidates != null ? candidates.Count : 0;
                    providerOutcome = lookupOutcome.Outcome;

                    result.ProviderMetrics.Add(new ProviderAttemptMetric(provider.Name,
                        providerStopwatch.ElapsedMilliseconds, candidateCount, providerOutcome));

                    if (providerOutcome == "timeout" || providerOutcome == "error")
                    {
                        if (lookupOutcome.WasOwner)
                            RecordProviderFailure(provider.Name);
                        continue;
                    }

                    if (candidates != null && candidates.Count > 0)
                    {
                        foreach (var candidate in candidates)
                        {
                            if (candidate == null)
                                continue;
                            result.Candidates.Add(CloneCandidate(candidate));
                        }
                        if (lookupOutcome.WasOwner)
                            RecordProviderSuccess(provider.Name);

                        if (CanStopEarly(provider, result.Candidates))
                            break;
                    }
                    continue;
                }

                try
                {
                    // The linked deadline bounds the complete provider attempt,
                    // including any retries the provider performs internally.
                    using (var providerCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        providerCts.CancelAfter(deadlineMs);
                        try
                        {
                            candidates = await ExecuteProviderWithConcurrencyAsync(provider, providerRequest,
                                providerCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            if (token.IsCancellationRequested)
                                throw;
                            candidates = null;
                            providerOutcome = "timeout";
                        }
                        candidateCount = candidates != null ? candidates.Count : 0;
                        if (providerOutcome != "timeout")
                        {
                            // A provider may swallow the deadline abort and
                            // return no candidates; the fired deadline
                            // distinguishes a timeout from an ordinary empty
                            // result, while an externally cancelled token
                            // stays cancellation.
                            bool noResults = candidates == null || candidates.Count == 0;
                            if (noResults && providerCts.IsCancellationRequested)
                                providerOutcome = token.IsCancellationRequested ? "cancelled" : "timeout";
                            else
                                providerOutcome = candidateCount > 0 ? "candidate" : "empty";
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    result.ProviderMetrics.Add(new ProviderAttemptMetric(provider.Name,
                        providerStopwatch.ElapsedMilliseconds, candidateCount, "cancelled"));
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warn("CollectCandidatesAsync", ex);
                    RecordProviderFailure(provider.Name);
                    candidates = null;
                    providerOutcome = "error";
                }

                result.ProviderMetrics.Add(new ProviderAttemptMetric(provider.Name,
                    providerStopwatch.ElapsedMilliseconds, candidateCount, providerOutcome));

                if (providerOutcome == "timeout")
                {
                    RecordProviderFailure(provider.Name);
                    continue;
                }

                if (candidates != null && candidates.Count > 0)
                {
                    foreach (var candidate in candidates)
                    {
                        if (candidate == null)
                            continue;
                        result.Candidates.Add(candidate);
                    }
                    RecordProviderSuccess(provider.Name);

                    if (CanStopEarly(provider, result.Candidates))
                        break;
                }
            }

            if (result.CumulativeBudgetExhausted)
            {
                result.ProviderMetrics.Add(new ProviderAttemptMetric("Pipeline",
                    Math.Max(0, stopwatch.ElapsedMilliseconds), 0, "timeout"));
            }

            // External cancellation must propagate even when the last provider
            // swallowed its abort exception.
            token.ThrowIfCancellationRequested();

            return result;
        }

        private static bool IsPrimaryProvider(IIconProvider provider)
        {
            return provider.Capabilities.DefaultTier == IconTier.SiteCanonical &&
                   provider.Name.Equals("Direct Site", StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildProviderCacheKey(string providerName, string targetHost, int maxIconSize)
        {
            return string.Concat(providerName, "|", targetHost.ToLowerInvariant(), "|", maxIconSize.ToString());
        }

        private async Task<ProviderLookupOutcome> ExecuteSharedThirdPartyProviderAsync(
            IIconProvider provider, IconRequest providerRequest, string cacheKey,
            int deadlineMs, CancellationToken token)
        {
            var lazyLookup = new Lazy<Task<ProviderLookupOutcome>>(
                () => RunThirdPartyProviderOnceAsync(provider, providerRequest, cacheKey, deadlineMs, token),
                LazyThreadSafetyMode.ExecutionAndPublication);
            var activeLookup = inFlightProviderLookups.GetOrAdd(cacheKey, lazyLookup);
            bool isOwner = ReferenceEquals(activeLookup, lazyLookup);

            ProviderLookupOutcome outcome;
            try
            {
                outcome = isOwner
                    ? await activeLookup.Value.ConfigureAwait(false)
                    : await AwaitWithCancellationAsync(activeLookup.Value, token).ConfigureAwait(false);
            }
            finally
            {
                if (isOwner)
                {
                    Lazy<Task<ProviderLookupOutcome>> ignored;
                    inFlightProviderLookups.TryRemove(cacheKey, out ignored);
                }
            }

            if (isOwner)
                return outcome;

            return new ProviderLookupOutcome(outcome.Candidates, outcome.Outcome, false);
        }

        private async Task<ProviderLookupOutcome> RunThirdPartyProviderOnceAsync(
            IIconProvider provider, IconRequest providerRequest, string cacheKey,
            int deadlineMs, CancellationToken token)
        {
            IReadOnlyList<IconCandidate> candidates = null;
            string providerOutcome = "empty";

            try
            {
                using (var providerCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    providerCts.CancelAfter(deadlineMs);
                    try
                    {
                        candidates = await ExecuteProviderWithConcurrencyAsync(provider, providerRequest,
                            providerCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (token.IsCancellationRequested)
                            throw;
                        candidates = null;
                        providerOutcome = "timeout";
                    }

                    int candidateCount = candidates != null ? candidates.Count : 0;
                    if (providerOutcome != "timeout")
                    {
                        bool noResults = candidates == null || candidates.Count == 0;
                        if (noResults && providerCts.IsCancellationRequested)
                            providerOutcome = token.IsCancellationRequested ? "cancelled" : "timeout";
                        else
                            providerOutcome = candidateCount > 0 ? "candidate" : "empty";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warn("CollectCandidatesAsync", ex);
                candidates = null;
                providerOutcome = "error";
            }

            var storedList = new List<IconCandidate>();
            if (candidates != null)
            {
                foreach (var candidate in candidates)
                {
                    if (candidate != null)
                        storedList.Add(candidate);
                }
            }

            // Cache only definitive outcomes (hits or ordinary misses); transient
            // timeouts and errors must never poison later entries.
            // Review budgets normalized winners only. Keep coalescing in-flight
            // requests, but release raw candidates when selection finishes.
            if ((retainProviderImages && providerOutcome == "candidate") || providerOutcome == "empty")
                providerCandidateCache[cacheKey] = storedList;

            return new ProviderLookupOutcome(storedList, providerOutcome, true);
        }

        private static IconCandidate CloneCandidate(IconCandidate source, bool includeImages = true)
        {
            if (source == null)
                return null;

            return new IconCandidate
            {
                ProviderName = source.ProviderName,
                TargetHost = source.TargetHost,
                SourceUrl = source.SourceUrl,
                Tier = source.Tier,
                RawData = includeImages ? source.RawData : null,
                NormalizedPngData = includeImages ? source.NormalizedPngData : null,
                OriginalFormat = source.OriginalFormat,
                Width = source.Width,
                Height = source.Height,
                IsSvg = source.IsSvg,
                IsSynthetic = source.IsSynthetic,
                IsPlaceholderSuspected = source.IsPlaceholderSuspected,
                IsBlankSuspected = source.IsBlankSuspected,
                ConfidenceScore = source.ConfidenceScore,
                Notes = source.Notes
            };
        }

        private async Task<IReadOnlyList<IconCandidate>> ExecuteProviderWithConcurrencyAsync(
            IIconProvider provider, IconRequest request, CancellationToken token)
        {
            var semaphore = ProviderSemaphores.GetOrAdd(provider.Name,
                _ => new SemaphoreSlim(provider.Capabilities.ConcurrencyCap,
                    provider.Capabilities.ConcurrencyCap));

            await semaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await provider.GetCandidatesAsync(request, token).ConfigureAwait(false);
            }
            finally
            {
                semaphore.Release();
            }
        }

        private List<IIconProvider> BuildProviderPipeline(bool isPrivateTarget)
        {
            // The chain comes verbatim from the resolved execution policy; only
            // runtime context (private-target capability, provider cooldown)
            // may further restrict it.
            List<IIconProvider> orderedProviders = new List<IIconProvider>();

            foreach (string providerId in policy.ProviderIds)
            {
                Func<IIconProvider> factory;
                if (string.IsNullOrWhiteSpace(providerId) ||
                    !ProviderFactories.TryGetValue(providerId, out factory))
                {
                    // Defense in depth: a fingerprinted policy must never execute a
                    // partially resolved chain. Policy construction validates ids;
                    // reaching this point means an unvalidated policy escaped.
                    throw new InvalidOperationException(
                        "Execution policy references unknown provider id '" + providerId + "'.");
                }

                IIconProvider provider = factory();

                if (isPrivateTarget && !provider.Capabilities.AllowPrivateHosts)
                    continue;

                orderedProviders.Add(provider);
            }

            List<IIconProvider> active = new List<IIconProvider>();
            List<IIconProvider> cooledDown = new List<IIconProvider>();
            foreach (IIconProvider provider in orderedProviders)
            {
                if (IsProviderInCooldown(provider.Name))
                    cooledDown.Add(provider);
                else
                    active.Add(provider);
            }

            active.AddRange(cooledDown);
            return active;
        }

        private bool IsProviderInCooldown(string providerName)
        {
            ProviderHealthState state;
            if (!providerHealth.TryGetValue(providerName, out state))
                return false;

            return state.CooldownUntilUtc > DateTime.UtcNow;
        }

        private void RecordProviderSuccess(string providerName)
        {
            providerHealth.AddOrUpdate(providerName,
                _ => new ProviderHealthState(0, DateTime.MinValue),
                (_, __) => new ProviderHealthState(0, DateTime.MinValue));
        }

        private void RecordProviderFailure(string providerName)
        {
            providerHealth.AddOrUpdate(providerName,
                _ => new ProviderHealthState(1, DateTime.MinValue),
                (_, existing) =>
                {
                    int failures = existing.ConsecutiveFailures + 1;
                    DateTime cooldown = failures >= 4
                        ? DateTime.UtcNow.AddMinutes(1)
                        : existing.CooldownUntilUtc;
                    return new ProviderHealthState(failures, cooldown);
                });
        }

        private bool CanStopEarly(IIconProvider provider, IReadOnlyList<IconCandidate> candidates)
        {
            // The early-stop policy flag is the single authority: when it is off,
            // no provider result, however strong, may terminate the configured
            // chain; every remaining executable provider must still be queried.
            if (!policy.StopAfterStrongResolved)
                return false;

            if (provider == null || candidates == null || candidates.Count == 0)
                return false;

            // Safe fast path: if Direct Site already produced a strong non-blank raster icon,
            // there is little value in querying every resolver just to confirm it.
            if (provider.Name.Equals("Direct Site", StringComparison.OrdinalIgnoreCase) &&
                candidates.Any(c => IsStrongStoppingCandidate(c, provider.Name, IconTier.SiteCanonical, 0.90)))
            {
                return true;
            }

            return candidates.Any(c => IsStrongStoppingCandidate(c, provider.Name, IconTier.StrongResolved, 0.72));
        }

        private static bool IsStrongStoppingCandidate(IconCandidate candidate, string providerName,
            IconTier minimumTier, double minimumConfidence)
        {
            if (candidate == null || string.IsNullOrEmpty(candidate.ProviderName))
                return false;

            if (!candidate.ProviderName.Equals(providerName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (candidate.Tier > minimumTier)
                return false;

            return !candidate.IsSvg &&
                   !candidate.IsBlankSuspected &&
                   !candidate.IsPlaceholderSuspected &&
                   !candidate.IsSynthetic &&
                   candidate.ConfidenceScore >= minimumConfidence;
        }

        private static IconRequest CloneRequest(IconRequest source, int timeoutMs)
        {
            return new IconRequest
            {
                OriginalUrl = source.OriginalUrl,
                TargetHost = source.TargetHost,
                TargetOrigin = source.TargetOrigin,
                CacheKey = source.CacheKey,
                TargetPackageName = source.TargetPackageName,
                MaxIconSize = source.MaxIconSize,
                TimeoutMs = timeoutMs,
                AllowPrivateResponse = source.AllowPrivateResponse,
                OriginPolicy = source.OriginPolicy
            };
        }

        private FaviconResult BuildResultFromSelection(IconSelectionResult selection, string host,
            string cacheKey, int maxSize)
        {
            var result = new FaviconResult
            {
                Host = host,
                CacheKey = cacheKey,
                Selection = selection,
                DiagnosticsSummary = selection.DiagnosticsSummary,
                AttemptedProviders = selection.AttemptedProviders,
                RejectedCandidates = selection.RejectedCandidates
            };

            if (selection.SelectedCandidate == null)
            {
                result.Status = FaviconStatus.NotFound;
                result.Provider = null;
                result.SelectedTier = IconTier.Rejected;
                result.WasSyntheticFallback = false;
                return result;
            }

            bool alreadyNormalizedPng = selection.SelectedCandidate.NormalizedPngData != null;
            byte[] selectedBytes = alreadyNormalizedPng
                ? selection.SelectedCandidate.NormalizedPngData
                : selection.SelectedCandidate.RawData;
            if (selectedBytes == null || (!alreadyNormalizedPng && !Util.IsValidImage(selectedBytes)))
            {
                result.Status = FaviconStatus.NotFound;
                result.Provider = null;
                result.SelectedTier = IconTier.Rejected;
                result.WasSyntheticFallback = false;
                return result;
            }

            byte[] resized = Util.ResizeImage(selectedBytes, maxSize, maxSize);
            if (resized == null || (!ReferenceEquals(resized, selectedBytes) && !Util.IsValidImage(resized)))
            {
                result.Status = FaviconStatus.NotFound;
                result.Provider = null;
                result.SelectedTier = IconTier.Rejected;
                result.WasSyntheticFallback = false;
                return result;
            }

            result.IconData = resized;
            result.Status = FaviconStatus.Success;
            result.Provider = selection.SelectedCandidate.ProviderName;
            result.SelectedTier = selection.SelectedCandidate.Tier;
            result.WasSyntheticFallback = selection.WasSyntheticFallback;

            if (!string.IsNullOrWhiteSpace(cacheKey))
            {
                CacheIcon(PositiveCacheKey(cacheKey), resized, result.Provider, result.SelectedTier,
                    result.WasSyntheticFallback, result.DiagnosticsSummary, policyFingerprint);
            }

            return result;
        }

        private static FaviconResult BuildCachedResult(CachedIconEntry cached, string host, string cacheKey)
        {
            return new FaviconResult
            {
                IconData = cached.IconData,
                Status = FaviconStatus.Success,
                Provider = cached.Provider,
                Host = host,
                CacheKey = cacheKey,
                SelectedTier = cached.SelectedTier,
                WasSyntheticFallback = cached.WasSyntheticFallback,
                ProviderMetrics = new List<ProviderAttemptMetric>
                {
                    new ProviderAttemptMetric("Cache", 0, 1, "hit")
                },
                DiagnosticsSummary = string.IsNullOrWhiteSpace(cached.DiagnosticsSummary)
                    ? "cache-hit"
                    : "cache-hit; " + cached.DiagnosticsSummary
            };
        }

        private static void CacheNegativeResult(string negativeKey, FaviconResult result)
        {
            if (string.IsNullOrWhiteSpace(negativeKey) || result == null ||
                result.Status != FaviconStatus.NotFound)
                return;

            NegativeDownloadCache[negativeKey] = new CachedNegativeEntry
            {
                DiagnosticsSummary = result.DiagnosticsSummary,
                ExpiresAtUtc = DateTime.UtcNow.Add(NegativeCacheTtl),
                AttemptedProviders = result.AttemptedProviders != null
                    ? result.AttemptedProviders.ToList()
                    : new List<string>(),
                // A miss only needs rejection metadata for diagnostics. Keeping
                // the rejected payloads here would bypass the review budget.
                RejectedCandidates = result.RejectedCandidates != null
                    ? result.RejectedCandidates.Select(c => CloneCandidate(c, false)).ToList()
                    : new List<IconCandidate>()
            };
        }

        private static FaviconResult BuildNegativeCachedResult(CachedNegativeEntry cached,
            string host, string cacheKey)
        {
            return new FaviconResult
            {
                Status = FaviconStatus.NotFound,
                Provider = null,
                Host = host,
                CacheKey = cacheKey,
                SelectedTier = IconTier.Rejected,
                WasSyntheticFallback = false,
                AttemptedProviders = cached.AttemptedProviders,
                RejectedCandidates = cached.RejectedCandidates,
                ProviderMetrics = new List<ProviderAttemptMetric>
                {
                    new ProviderAttemptMetric("Cache", 0, 0, "negative-hit")
                },
                DiagnosticsSummary = string.IsNullOrWhiteSpace(cached.DiagnosticsSummary)
                    ? "negative-cache-hit"
                    : "negative-cache-hit; " + cached.DiagnosticsSummary
            };
        }

        private string BuildInFlightKey(string cacheKey, int maxSize)
        {
            return string.Join("|", new[]
            {
                cacheKey ?? string.Empty,
                maxSize.ToString(),
                policyFingerprint
            });
        }

        internal static FaviconResult BuildCoalescedResult(FaviconResult source, long elapsedMilliseconds)
        {
            if (source == null)
            {
                return new FaviconResult
                {
                    Status = FaviconStatus.NotFound,
                    ElapsedMilliseconds = elapsedMilliseconds,
                    ProviderMetrics = new List<ProviderAttemptMetric>
                    {
                        new ProviderAttemptMetric("Coalesced", 0, 0, "empty")
                    },
                    DiagnosticsSummary = "coalesced-empty"
                };
            }

            string diagnostics = string.IsNullOrWhiteSpace(source.DiagnosticsSummary)
                ? "coalesced"
                : "coalesced; " + source.DiagnosticsSummary;

            return new FaviconResult
            {
                IconData = source.IconData,
                Status = source.Status,
                Provider = source.Provider,
                Host = source.Host,
                CacheKey = source.CacheKey,
                SelectedTier = source.SelectedTier,
                WasSyntheticFallback = source.WasSyntheticFallback,
                DiagnosticsSummary = diagnostics,
                AttemptedProviders = source.AttemptedProviders,
                RejectedCandidates = source.RejectedCandidates,
                Selection = source.Selection,
                ElapsedMilliseconds = elapsedMilliseconds,
                ProviderMetrics = new List<ProviderAttemptMetric>
                {
                    new ProviderAttemptMetric("Coalesced", 0,
                        source.Status == FaviconStatus.Success ? 1 : 0, "shared")
                }
            };
        }

        private sealed class ProviderHealthState
        {
            public ProviderHealthState(int consecutiveFailures, DateTime cooldownUntilUtc)
            {
                ConsecutiveFailures = consecutiveFailures;
                CooldownUntilUtc = cooldownUntilUtc;
            }

            public int ConsecutiveFailures { get; private set; }
            public DateTime CooldownUntilUtc { get; private set; }
        }

        private sealed class CandidateCollectionResult
        {
            public CandidateCollectionResult()
            {
                Candidates = new List<IconCandidate>();
                AttemptedProviders = new List<string>();
                ProviderMetrics = new List<ProviderAttemptMetric>();
            }

            public List<IconCandidate> Candidates { get; private set; }
            public List<string> AttemptedProviders { get; private set; }
            public List<ProviderAttemptMetric> ProviderMetrics { get; private set; }
            public bool CumulativeBudgetExhausted { get; set; }
        }

        internal sealed class CachedIconEntry
        {
            public byte[] IconData { get; set; }
            public string Provider { get; set; }
            public IconTier SelectedTier { get; set; }
            public bool WasSyntheticFallback { get; set; }
            public string DiagnosticsSummary { get; set; }
            public string PolicyFingerprint { get; set; }
        }

        private sealed class CachedNegativeEntry
        {
            public string DiagnosticsSummary { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
            public IReadOnlyList<string> AttemptedProviders { get; set; }
            public IReadOnlyList<IconCandidate> RejectedCandidates { get; set; }
        }

        private sealed class ProviderLookupOutcome
        {
            public ProviderLookupOutcome(IReadOnlyList<IconCandidate> candidates,
                string outcome, bool wasOwner)
            {
                Candidates = candidates;
                Outcome = outcome;
                WasOwner = wasOwner;
            }

            public IReadOnlyList<IconCandidate> Candidates { get; private set; }
            public string Outcome { get; private set; }
            public bool WasOwner { get; private set; }
        }
    }

    internal enum FaviconStatus
    {
        Success,
        NotFound,
        BlockedByPolicy
    }

    internal sealed class FaviconResult
    {
        public FaviconResult()
        {
            Status = FaviconStatus.NotFound;
            AttemptedProviders = new List<string>();
            RejectedCandidates = new List<IconCandidate>();
            ProviderMetrics = new List<ProviderAttemptMetric>();
        }

        public byte[] IconData { get; set; }
        public FaviconStatus Status { get; set; }
        public string Provider { get; set; }
        public string Host { get; set; }
        public string CacheKey { get; set; }
        public IconTier SelectedTier { get; set; }
        public bool WasSyntheticFallback { get; set; }
        public string DiagnosticsSummary { get; set; }
        public IReadOnlyList<string> AttemptedProviders { get; set; }
        public IReadOnlyList<IconCandidate> RejectedCandidates { get; set; }
        public IReadOnlyList<ProviderAttemptMetric> ProviderMetrics { get; set; }
        public IconSelectionResult Selection { get; set; }
        public long ElapsedMilliseconds { get; set; }
    }

    internal sealed class ProviderAttemptMetric
    {
        public ProviderAttemptMetric(string providerName, long elapsedMilliseconds,
            int candidateCount, string outcome)
        {
            ProviderName = providerName ?? string.Empty;
            ElapsedMilliseconds = elapsedMilliseconds;
            CandidateCount = candidateCount;
            Outcome = outcome ?? string.Empty;
        }

        public string ProviderName { get; private set; }
        public long ElapsedMilliseconds { get; private set; }
        public int CandidateCount { get; private set; }
        public string Outcome { get; private set; }
    }
}
