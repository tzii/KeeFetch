using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KeeFetch.IconSelection;

namespace KeeFetch.IconProviders
{
    internal sealed class DirectSiteProvider : IIconProvider
    {
        private const int MaxCandidates = 12;
        private const int MaxCandidateFetchConcurrency = 3;
        private const long MaxIconBytes = 512 * 1024;
        private const long MaxHtmlBytes = 256 * 1024;
        private const long MaxManifestBytes = 128 * 1024;

        private static readonly string[] WellKnownPaths = new[]
        {
            "/favicon.ico",
            "/apple-touch-icon.png",
            "/apple-touch-icon-precomposed.png"
        };

        private static readonly Regex IconLinkRegex = new Regex(
            @"<link\b[^>]*\brel\s*=\s*[""']?(?:shortcut\s+)?icon[""']?[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex AppleLinkRegex = new Regex(
            @"<link\b[^>]*\brel\s*=\s*[""']?apple-touch-icon(?:-precomposed)?[""']?[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex HrefRegex = new Regex(
            @"\bhref\s*=\s*[""']?([^""'\s>]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SizesAttrRegex = new Regex(
            @"\bsizes\s*=\s*[""']?(\d+)x(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ManifestLinkRegex = new Regex(
            @"<link\b[^>]*\brel\s*=\s*[""'][^""']*manifest[^""']*[""'][^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex ManifestObjectRegex = new Regex(
            @"\{[^{}]*""src""\s*:\s*""(?<src>[^""]+)""[^{}]*\}",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex ManifestSizesRegex = new Regex(
            @"""sizes""\s*:\s*""(?<sizes>[^""]+)""",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ManifestSvgRegex = new Regex(
            @"image/svg\+xml",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex HeadTagRegex = new Regex(
            @"<head[^>]*>(.*?)</head>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex HtmlCommentRegex = new Regex(
            @"<!--.*?-->",
            RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex ScriptTagRegex = new Regex(
            @"<script[^>]*>.*?</script>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StyleTagRegex = new Regex(
            @"<style[^>]*>.*?</style>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BaseTagRegex = new Regex(
            @"<base[^>]+href\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OgImagePropFirstRegex = new Regex(
            @"<meta\b[^>]*\bproperty\s*=\s*[""']?og:image[""']?[^>]*\bcontent\s*=\s*[""']?([^""'\s>]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OgImageContentFirstRegex = new Regex(
            @"<meta\b[^>]*\bcontent\s*=\s*[""']?([^""'\s>]+)[^>]*\bproperty\s*=\s*[""']?og:image[""']?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SizeTokenRegex = new Regex(
            @"(\d+)x(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CharsetRegex = new Regex(
            @"charset\s*=\s*[""']?([^""'\s;>]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly ProviderCapabilities capabilities =
            new ProviderCapabilities("Direct Site", IconTier.SiteCanonical,
                isThirdParty: false, isSyntheticCapable: false, isPlaceholderProne: false,
                concurrencyCap: 4, baseConfidence: 0.86, allowPrivateHosts: true);

        public string Name { get { return "Direct Site"; } }
        public ProviderCapabilities Capabilities { get { return capabilities; } }

        public async Task<IReadOnlyList<IconCandidate>> GetCandidatesAsync(IconRequest request,
            CancellationToken token = default(CancellationToken))
        {
            var results = new List<IconCandidate>();
            if (request == null || string.IsNullOrWhiteSpace(request.TargetHost))
                return results;

            token.ThrowIfCancellationRequested();

            string origin = !string.IsNullOrWhiteSpace(request.TargetOrigin)
                ? request.TargetOrigin
                : "https://" + request.TargetHost;

            var discoveredLinks = new List<DiscoveredIconLink>();
            discoveredLinks.AddRange(BuildWellKnownCandidates(origin));

            int htmlTimeout = Math.Min(3000, Math.Max(1000, request.TimeoutMs));
            var htmlResult = await DownloadDataAsync(origin, htmlTimeout, MaxHtmlBytes,
                request, token).ConfigureAwait(false);

            // Only short-circuit well-known probes when the initial origin itself
            // could not be reached before ANY HTTP response headers arrived (e.g.
            // DNS failure or connection refused on the original host). If the origin
            // returned 403/404/5xx, redirected to a dead host, or reset mid-body
            // after 200 OK, the origin is reachable and /favicon.ico may still work.
            if (htmlResult.Data == null && htmlResult.InitialOriginUnreachable && !htmlResult.StatusCode.HasValue)
                return results;

            List<string> deferredManifestLinks = null;
            if (htmlResult.Data != null)
            {
                string html = DecodeText(htmlResult.Data);
                string resolvedBase = htmlResult.ResponseUri != null
                    ? htmlResult.ResponseUri.AbsoluteUri
                    : origin;

                var htmlIconLinks = ParseIconLinks(html, resolvedBase, request.OriginPolicy);
                discoveredLinks.AddRange(htmlIconLinks);

                var manifestLinks = ParseManifestLinks(html, resolvedBase, request.OriginPolicy);
                if (manifestLinks.Count > 0)
                {
                    // If the HTML already advertises a strong raster icon, try those
                    // candidates first and only fetch manifests as a fallback if none
                    // produce a decisive canonical icon.
                    if (HasHighPriorityRasterHint(htmlIconLinks))
                    {
                        deferredManifestLinks = manifestLinks;
                    }
                    else
                    {
                        await AddManifestIconsAsync(manifestLinks, discoveredLinks,
                            request, token).ConfigureAwait(false);
                    }
                }
            }

            discoveredLinks = PrepareCandidateLinks(discoveredLinks);

            int candidateTimeout = Math.Min(2200, Math.Max(1000, request.TimeoutMs));
            results.AddRange(await DownloadCandidatesAsync(request, discoveredLinks,
                candidateTimeout, token).ConfigureAwait(false));

            if (deferredManifestLinks != null && deferredManifestLinks.Count > 0 &&
                !HasStrongCanonicalCandidate(results, request.MaxIconSize))
            {
                var manifestCandidates = new List<DiscoveredIconLink>();
                await AddManifestIconsAsync(deferredManifestLinks, manifestCandidates,
                    request, token).ConfigureAwait(false);

                if (manifestCandidates.Count > 0)
                {
                    var alreadyTried = new HashSet<string>(
                        discoveredLinks.Select(c => GetCanonicalCandidateUrl(c.Url)),
                        StringComparer.OrdinalIgnoreCase);
                    var remainingManifestLinks = PrepareCandidateLinks(manifestCandidates)
                        .Where(c => !alreadyTried.Contains(GetCanonicalCandidateUrl(c.Url)))
                        .ToList();

                    if (remainingManifestLinks.Count > 0)
                    {
                        results.AddRange(await DownloadCandidatesAsync(request,
                            remainingManifestLinks, candidateTimeout, token).ConfigureAwait(false));
                    }
                }
            }

            return results;
        }

        private async Task AddManifestIconsAsync(List<string> manifestLinks,
            List<DiscoveredIconLink> destination, IconRequest request, CancellationToken token)
        {
            foreach (string manifestUrl in manifestLinks.Take(2))
            {
                token.ThrowIfCancellationRequested();
                int manifestTimeout = Math.Min(2500, Math.Max(1000, request.TimeoutMs));
                var manifestResult = await DownloadDataAsync(manifestUrl, manifestTimeout,
                    MaxManifestBytes, request, token).ConfigureAwait(false);
                if (manifestResult.Data == null)
                    continue;

                string manifestJson = DecodeText(manifestResult.Data);
                string manifestBase = manifestResult.ResponseUri != null
                    ? manifestResult.ResponseUri.AbsoluteUri
                    : manifestUrl;
                destination.AddRange(ParseManifestIcons(manifestJson, manifestBase, request.OriginPolicy));
            }
        }

        private static bool HasHighPriorityRasterHint(List<DiscoveredIconLink> links)
        {
            if (links == null || links.Count == 0)
                return false;

            foreach (var link in links)
            {
                if (link != null && !link.IsSvgHint && link.Tier == IconTier.SiteCanonical &&
                    (link.Priority == 1 || link.Size >= 128))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasStrongCanonicalCandidate(List<IconCandidate> candidates, int maxIconSize)
        {
            if (candidates == null || candidates.Count == 0)
                return false;

            int minPreferredSide = Math.Min(128, Math.Max(64, maxIconSize));
            foreach (var c in candidates)
            {
                if (c != null &&
                    c.Tier == IconTier.SiteCanonical &&
                    !c.IsSvg &&
                    !c.IsBlankSuspected &&
                    // The site may also offer the same icon without the white square.
                    !c.HasWhiteBackground &&
                    c.ConfidenceScore >= 0.96 &&
                    Math.Max(c.Width, c.Height) >= minPreferredSide)
                {
                    return true;
                }
            }
            return false;
        }

        internal List<DiscoveredIconLink> PrepareCandidateLinks(IEnumerable<DiscoveredIconLink> links)
        {
            if (links == null)
                return new List<DiscoveredIconLink>();

            return links
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Url))
                .GroupBy(c => GetCanonicalCandidateUrl(c.Url), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(c => c.Priority)
                    .ThenByDescending(c => c.Size)
                    .First())
                .OrderBy(c => c.Priority)
                .ThenByDescending(c => c.Size)
                .Take(MaxCandidates)
                .ToList();
        }

        private async Task<List<IconCandidate>> DownloadCandidatesAsync(IconRequest request,
            List<DiscoveredIconLink> discoveredLinks, int candidateTimeout, CancellationToken token)
        {
            var results = new List<IconCandidate>();
            if (discoveredLinks == null || discoveredLinks.Count == 0)
                return results;

            // Fetch priority-ordered candidates in bounded waves. Once a wave
            // delivers a decisive high-resolution canonical raster icon, skip
            // lower-priority waves instead of downloading and decoding up to 12 icons.
            for (int waveStart = 0; waveStart < discoveredLinks.Count; waveStart += MaxCandidateFetchConcurrency)
            {
                token.ThrowIfCancellationRequested();
                int waveCount = Math.Min(MaxCandidateFetchConcurrency, discoveredLinks.Count - waveStart);
                var waveTasks = new List<Task<CandidateDownloadOutcome>>(waveCount);

                for (int offset = 0; offset < waveCount; offset++)
                {
                    int order = waveStart + offset;
                    var link = discoveredLinks[order];
                    waveTasks.Add(DownloadCandidateOnceAsync(request, link, order,
                        candidateTimeout, token));
                }

                CandidateDownloadOutcome[] outcomes = await Task.WhenAll(waveTasks).ConfigureAwait(false);
                foreach (var outcome in outcomes.OrderBy(o => o.Order))
                {
                    if (outcome.Candidate != null)
                        results.Add(outcome.Candidate);
                }

                if (HasStrongCanonicalCandidate(results, request.MaxIconSize))
                    break;
            }

            return results;
        }

        private async Task<CandidateDownloadOutcome> DownloadCandidateOnceAsync(
            IconRequest request, DiscoveredIconLink link, int order, int candidateTimeout,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var candidateResult = await DownloadDataAsync(link.Url, candidateTimeout,
                MaxIconBytes, request, token).ConfigureAwait(false);
            if (candidateResult.Data == null)
                return new CandidateDownloadOutcome(order, null);

            var candidate = BuildCandidate(request.TargetHost, link, candidateResult);
            return new CandidateDownloadOutcome(order, candidate);
        }

        internal List<DiscoveredIconLink> ParseIconLinks(string html, string baseUrl,
            SameOriginPolicy policy = null)
        {
            var results = new List<DiscoveredIconLink>();
            if (string.IsNullOrEmpty(html))
                return results;

            string head = ExtractHead(html);
            string resolvedBase = ResolveBaseTag(head, baseUrl, policy);

            foreach (Match linkMatch in AppleLinkRegex.Matches(head))
            {
                var hrefMatch = HrefRegex.Match(linkMatch.Value);
                if (!hrefMatch.Success) continue;

                string href = ResolveUrl(hrefMatch.Groups[1].Value, resolvedBase, policy);
                if (href == null) continue;

                int iconSize = 180;
                var sizeMatch = SizesAttrRegex.Match(linkMatch.Value);
                if (sizeMatch.Success)
                {
                    int w, h;
                    if (int.TryParse(sizeMatch.Groups[1].Value, out w) &&
                        int.TryParse(sizeMatch.Groups[2].Value, out h))
                        iconSize = Math.Max(w, h);
                }

                results.Add(new DiscoveredIconLink
                {
                    Url = href,
                    Size = iconSize,
                    Priority = 1,
                    Tier = IconTier.SiteCanonical,
                    SourceType = "apple-touch-icon",
                    IsSvgHint = href.EndsWith(".svg", StringComparison.OrdinalIgnoreCase),
                    BaseConfidence = 0.94
                });
            }

            foreach (Match linkMatch in IconLinkRegex.Matches(head))
            {
                var hrefMatch = HrefRegex.Match(linkMatch.Value);
                if (!hrefMatch.Success) continue;

                string href = ResolveUrl(hrefMatch.Groups[1].Value, resolvedBase, policy);
                if (href == null) continue;

                int iconSize = 0;
                var sizeMatch = SizesAttrRegex.Match(linkMatch.Value);
                if (sizeMatch.Success)
                {
                    int w, h;
                    if (int.TryParse(sizeMatch.Groups[1].Value, out w) &&
                        int.TryParse(sizeMatch.Groups[2].Value, out h))
                        iconSize = Math.Max(w, h);
                }

                int priority = iconSize >= 64 ? 2 : 4;
                results.Add(new DiscoveredIconLink
                {
                    Url = href,
                    Size = iconSize,
                    Priority = priority,
                    Tier = IconTier.SiteCanonical,
                    SourceType = "rel-icon",
                    IsSvgHint = href.EndsWith(".svg", StringComparison.OrdinalIgnoreCase),
                    BaseConfidence = iconSize >= 64 ? 0.90 : 0.82
                });
            }

            string ogUrl = ParseOgImage(head, resolvedBase, policy);
            if (ogUrl != null)
            {
                results.Add(new DiscoveredIconLink
                {
                    Url = ogUrl,
                    Size = 200,
                    Priority = 10,
                    Tier = IconTier.StrongResolved,
                    SourceType = "og:image-backup",
                    IsSvgHint = ogUrl.EndsWith(".svg", StringComparison.OrdinalIgnoreCase),
                    BaseConfidence = 0.52
                });
            }

            return results;
        }

        internal List<string> ParseManifestLinks(string html, string baseUrl,
            SameOriginPolicy policy = null)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(html))
                return results;

            string head = ExtractHead(html);
            string resolvedBase = ResolveBaseTag(head, baseUrl, policy);

            foreach (Match linkMatch in ManifestLinkRegex.Matches(head))
            {
                var hrefMatch = HrefRegex.Match(linkMatch.Value);
                if (!hrefMatch.Success)
                    continue;

                string manifestUrl = ResolveUrl(hrefMatch.Groups[1].Value, resolvedBase, policy);
                if (manifestUrl != null)
                    results.Add(manifestUrl);
            }

            return results
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        internal List<DiscoveredIconLink> ParseManifestIcons(string manifestJson, string manifestUrl,
            SameOriginPolicy policy = null)
        {
            var results = new List<DiscoveredIconLink>();
            if (string.IsNullOrWhiteSpace(manifestJson))
                return results;

            foreach (Match match in ManifestObjectRegex.Matches(manifestJson))
            {
                string objectText = match.Value;
                string src = match.Groups["src"].Value;
                string resolved = ResolveUrl(src, manifestUrl, policy);
                if (resolved == null)
                    continue;

                int size = 192;
                var sizeMatch = ManifestSizesRegex.Match(objectText);
                if (sizeMatch.Success)
                {
                    int parsed = ParseLargestSize(sizeMatch.Groups["sizes"].Value);
                    if (parsed > 0) size = parsed;
                }

                bool isSvg = resolved.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ||
                             ManifestSvgRegex.IsMatch(objectText);

                results.Add(new DiscoveredIconLink
                {
                    Url = resolved,
                    Size = size,
                    Priority = isSvg ? 3 : 2,
                    Tier = IconTier.SiteCanonical,
                    SourceType = "manifest-icon",
                    IsSvgHint = isSvg,
                    BaseConfidence = isSvg ? 0.68 : 0.91
                });
            }

            return results;
        }

        private List<DiscoveredIconLink> BuildWellKnownCandidates(string origin)
        {
            var results = new List<DiscoveredIconLink>();
            foreach (string path in WellKnownPaths)
            {
                results.Add(new DiscoveredIconLink
                {
                    Url = origin.TrimEnd('/') + path,
                    Size = path.IndexOf("apple-touch", StringComparison.OrdinalIgnoreCase) >= 0 ? 180 : 32,
                    Priority = path.IndexOf("apple-touch", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 3,
                    Tier = IconTier.SiteCanonical,
                    SourceType = "well-known",
                    IsSvgHint = false,
                    BaseConfidence = path.IndexOf("apple-touch", StringComparison.OrdinalIgnoreCase) >= 0 ? 0.90 : 0.84
                });
            }
            return results;
        }

        private static string ExtractHead(string html)
        {
            string head = html;
            var headMatch = HeadTagRegex.Match(html);
            if (headMatch.Success)
                head = headMatch.Groups[1].Value;

            head = HtmlCommentRegex.Replace(head, string.Empty);
            head = ScriptTagRegex.Replace(head, string.Empty);
            head = StyleTagRegex.Replace(head, string.Empty);
            return head;
        }

        private static string ResolveBaseTag(string head, string fallbackBase, SameOriginPolicy policy)
        {
            string resolvedBase = fallbackBase;
            var baseMatch = BaseTagRegex.Match(head);
            if (!baseMatch.Success)
                return resolvedBase;

            string candidate = baseMatch.Groups[1].Value.Trim();
            try
            {
                var fallbackUri = new Uri(fallbackBase);
                var candidateUri = new Uri(fallbackUri, candidate);
                // In strict mode resolve against the declared base, then filter the
                // resulting URL before it can consume a candidate or manifest slot.
                if (policy != null || candidateUri.Host.Equals(fallbackUri.Host, StringComparison.OrdinalIgnoreCase))
                    resolvedBase = candidateUri.AbsoluteUri;
            }
            catch (Exception ex)
            {
                Logger.Debug("ResolveBaseTag", ex);
            }

            return resolvedBase;
        }

        private string ParseOgImage(string head, string baseUrl, SameOriginPolicy policy)
        {
            var match = OgImagePropFirstRegex.Match(head);
            if (!match.Success)
                match = OgImageContentFirstRegex.Match(head);

            if (!match.Success)
                return null;

            return ResolveUrl(match.Groups[1].Value, baseUrl, policy);
        }

        private string ResolveUrl(string href, string baseUrl, SameOriginPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(href))
                return null;

            href = href.Trim();
            if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return null;

            if (policy == null)
            {
                if (href.StartsWith("//"))
                    href = "https:" + href;

                if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return href;
            }

            try
            {
                var baseUri = new Uri(baseUrl);
                var resolved = new Uri(baseUri, href);
                return policy == null || policy.Allows(resolved) ? resolved.AbsoluteUri : null;
            }
            catch (Exception ex)
            {
                Logger.Debug("ResolveUrl", ex);
                return null;
            }
        }

        private static string GetCanonicalCandidateUrl(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return url;

            var builder = new UriBuilder(uri)
            {
                Fragment = string.Empty
            };

            if ((builder.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                 builder.Port == 443) ||
                (builder.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                 builder.Port == 80))
            {
                builder.Port = -1;
            }

            return builder.Uri.AbsoluteUri;
        }

        private static int ParseLargestSize(string sizesValue)
        {
            if (string.IsNullOrWhiteSpace(sizesValue))
                return 0;

            int max = 0;
            var tokens = sizesValue.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
            {
                var m = SizeTokenRegex.Match(token);
                if (!m.Success)
                    continue;

                int w, h;
                if (int.TryParse(m.Groups[1].Value, out w) &&
                    int.TryParse(m.Groups[2].Value, out h))
                {
                    max = Math.Max(max, Math.Max(w, h));
                }
            }

            return max;
        }

        private IconCandidate BuildCandidate(string targetHost, DiscoveredIconLink link, DownloadResult download)
        {
            byte[] data = download.Data;
            if (data == null || data.Length == 0)
                return null;

            bool isSvg = link.IsSvgHint || LooksLikeSvg(link.Url, download.ContentType, data);
            if (isSvg)
            {
                return new IconCandidate
                {
                    ProviderName = Name,
                    TargetHost = targetHost,
                    SourceUrl = link.Url,
                    Tier = link.Tier,
                    RawData = data,
                    NormalizedPngData = null,
                    OriginalFormat = "svg",
                    Width = 0,
                    Height = 0,
                    IsSvg = true,
                    IsSynthetic = false,
                    IsPlaceholderSuspected = false,
                    IsBlankSuspected = false,
                    ConfidenceScore = Math.Max(0.05, link.BaseConfidence - 0.40),
                    Notes = "SVG candidate detected from " + link.SourceType + "."
                };
            }

            byte[] normalizedPng;
            int width;
            int height;
            string format;
            bool blank;
            bool whiteBackground;
            if (!Util.InspectAndNormalizeImage(data, out normalizedPng, out width, out height,
                out format, out blank, out whiteBackground))
            {
                return null;
            }

            double score = link.BaseConfidence + ComputeSizeScore(width, height);
            if (blank)
                score -= 0.30;
            score = Math.Max(0.0, Math.Min(1.0, score));

            return new IconCandidate
            {
                ProviderName = Name,
                TargetHost = targetHost,
                SourceUrl = link.Url,
                Tier = link.Tier,
                RawData = data,
                NormalizedPngData = normalizedPng,
                OriginalFormat = string.IsNullOrEmpty(format) ? "unknown" : format,
                Width = width,
                Height = height,
                IsSvg = false,
                IsSynthetic = false,
                IsPlaceholderSuspected = false,
                IsBlankSuspected = blank,
                HasWhiteBackground = whiteBackground,
                ConfidenceScore = score,
                Notes = link.SourceType
            };
        }

        private static double ComputeSizeScore(int width, int height)
        {
            int max = Math.Max(width, height);
            if (max <= 0) return 0.0;
            if (max >= 192) return 0.15;
            if (max >= 128) return 0.10;
            if (max >= 64) return 0.06;
            if (max >= 32) return 0.03;
            return 0.01;
        }

        private static bool AllowsDestination(IconRequest request, Uri destination)
        {
            return (request.OriginPolicy == null || request.OriginPolicy.Allows(destination)) &&
                (request.AllowPrivateResponse || !Util.IsPrivateHost(destination.Host));
        }

        private async Task<DownloadResult> DownloadDataAsync(string url, int timeoutMs, long maxBytes,
            IconRequest request, CancellationToken token = default(CancellationToken))
        {
            int attempt = 0;
            string currentUrl = url;
            Uri responseUri = null;
            int retryDelayMs = 0;
            bool sawAnyResponseHeaders = false;
            bool sawInitialOriginTransportFailure = false;

            while (attempt < 2)
            {
                // The backoff runs at the start of the retry so the early
                // `continue` on a 429/503 response cannot skip it.
                if (retryDelayMs > 0)
                {
                    await Task.Delay(retryDelayMs, token).ConfigureAwait(false);
                    retryDelayMs = 0;
                }

                bool shouldRetry = false;
                bool receivedHeadersThisAttempt = false;

                try
                {
                    token.ThrowIfCancellationRequested();
                    sawInitialOriginTransportFailure = false;

                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        cts.CancelAfter(Math.Max(1000, timeoutMs));
                        // Discovery filtering is only an optimization. Check the
                        // original entry boundary again before every actual send.
                        using (var response = await SharedHttp.SendFollowingRedirectsAsync(
                            currentUrl, ConfigureSiteRequest,
                            next => AllowsDestination(request, next),
                            "Direct Site",
                            delegate
                            {
                                receivedHeadersThisAttempt = true;
                                sawAnyResponseHeaders = true;
                            },
                            cts.Token).ConfigureAwait(false))
                        {
                            // Rejected hop or redirect limit: treated as a failed
                            // download with no data.
                            if (response == null)
                            {
                                return new DownloadResult
                                {
                                    Data = null,
                                    ResponseUri = null,
                                    ContentType = null,
                                    StatusCode = null
                                };
                            }

                            if (!response.IsSuccessStatusCode)
                            {
                                await SharedHttp.DrainSmallBodyForKeepAliveAsync(response, cts.Token)
                                    .ConfigureAwait(false);
                                shouldRetry = attempt == 0 && IsRetryableStatus(response.StatusCode);
                                if (!shouldRetry)
                                {
                                    return new DownloadResult
                                    {
                                        Data = null,
                                        ResponseUri = null,
                                        ContentType = null,
                                        StatusCode = response.StatusCode
                                    };
                                }
                                retryDelayMs = IconProviderBase.RetryDelayMs(true);
                                continue;
                            }

                            responseUri = response.RequestMessage != null ? response.RequestMessage.RequestUri : null;
                            if (responseUri == null)
                                responseUri = TryParseCurrentUrl(currentUrl);
                            // Defense in depth: the manual redirect loop already
                            // refuses disallowed hosts before contact.
                            if (responseUri != null && !AllowsDestination(request, responseUri))
                            {
                                return new DownloadResult
                                {
                                    Data = null,
                                    ResponseUri = responseUri,
                                    ContentType = null,
                                    StatusCode = response.StatusCode
                                };
                            }

                                var contentLength = response.Content.Headers.ContentLength;
                                if (contentLength.HasValue && contentLength.Value > maxBytes)
                                {
                                    return new DownloadResult
                                    {
                                        Data = null,
                                        ResponseUri = responseUri,
                                        ContentType = null,
                                        StatusCode = response.StatusCode
                                    };
                                }

                                // .NET Framework response streams ignore the cancellation token on
                                // ReadAsync; disposing the response when the deadline fires is the
                                // only reliable way to abort a stalled socket read.
                                using (cts.Token.Register(delegate
                                {
                                    try { response.Dispose(); }
                                    catch (Exception) { }
                                }))
                                using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                using (var ms = new MemoryStream())
                                {
                                    if (stream == null)
                                    {
                                        return new DownloadResult
                                        {
                                            Data = null,
                                            ResponseUri = responseUri,
                                            ContentType = response.Content.Headers.ContentType != null
                                                ? response.Content.Headers.ContentType.MediaType
                                                : null,
                                            StatusCode = response.StatusCode
                                        };
                                    }

                                    byte[] buffer = new byte[8192];
                                    int read;
                                    long total = 0;
                                    while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false)) > 0)
                                    {
                                        await ms.WriteAsync(buffer, 0, read, cts.Token).ConfigureAwait(false);
                                        total += read;
                                        if (total > maxBytes)
                                        {
                                            return new DownloadResult
                                            {
                                                Data = null,
                                                ResponseUri = responseUri,
                                                ContentType = response.Content.Headers.ContentType != null
                                                    ? response.Content.Headers.ContentType.MediaType
                                                    : null,
                                                StatusCode = response.StatusCode
                                            };
                                        }
                                    }

                                    return new DownloadResult
                                    {
                                        Data = ms.ToArray(),
                                        ResponseUri = responseUri,
                                        ContentType = response.Content.Headers.ContentType != null
                                            ? response.Content.Headers.ContentType.MediaType
                                            : null,
                                        StatusCode = response.StatusCode
                                    };
                                }
                            }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested)
                        throw;
                    shouldRetry = attempt == 0;
                }
                catch (HttpRequestException ex)
                {
                    Logger.Debug("DownloadDataAsync", ex);
                    if (!receivedHeadersThisAttempt && !sawAnyResponseHeaders &&
                        IsUnreachableOriginException(ex))
                    {
                        sawInitialOriginTransportFailure = true;
                    }
                    shouldRetry = attempt == 0;
                }
                catch (IOException ex)
                {
                    Logger.Debug("DownloadDataAsync", ex);
                    shouldRetry = attempt == 0;
                }
                catch (Exception ex)
                {
                    Logger.Debug("DownloadDataAsync", ex);
                    return new DownloadResult { Data = null, ResponseUri = responseUri, ContentType = null, StatusCode = null };
                }
                finally
                {
                    attempt++;
                }

                if (shouldRetry && attempt < 2)
                {
                    retryDelayMs = IconProviderBase.RetryDelayMs(false);
                    continue;
                }

                break;
            }

            return new DownloadResult
            {
                Data = null,
                ResponseUri = responseUri,
                ContentType = null,
                StatusCode = null,
                InitialOriginUnreachable = sawInitialOriginTransportFailure && !sawAnyResponseHeaders
            };
        }

        private static bool IsUnreachableOriginException(HttpRequestException ex)
        {
            Exception current = ex;
            while (current != null)
            {
                WebException webEx = current as WebException;
                if (webEx != null)
                {
                    return webEx.Status == WebExceptionStatus.NameResolutionFailure ||
                           webEx.Status == WebExceptionStatus.ConnectFailure ||
                           webEx.Status == WebExceptionStatus.TrustFailure ||
                           webEx.Status == WebExceptionStatus.SecureChannelFailure;
                }
                current = current.InnerException;
            }
            return false;
        }

        private static bool IsRetryableStatus(HttpStatusCode statusCode)
        {
            return statusCode == (HttpStatusCode)429 ||
                   statusCode == HttpStatusCode.ServiceUnavailable ||
                   statusCode == HttpStatusCode.BadGateway ||
                   statusCode == HttpStatusCode.GatewayTimeout;
        }

        private static void ConfigureSiteRequest(HttpRequestMessage request)
        {
            request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            request.Headers.Add("Accept", "text/html,application/manifest+json,application/json,image/svg+xml,image/webp,image/apng,image/*,*/*;q=0.8");
            request.Headers.Add("Accept-Language", "en-US,en;q=0.9");
        }

        private static Uri TryParseCurrentUrl(string url)
        {
            Uri parsed;
            if (Uri.TryCreate(url, UriKind.Absolute, out parsed))
                return parsed;
            return null;
        }

        private static string DecodeText(byte[] data)
        {
            if (data == null || data.Length == 0)
                return string.Empty;

            Encoding encoding = Encoding.UTF8;
            string text = encoding.GetString(data);
            string headSample = text.Substring(0, Math.Min(text.Length, 4096));
            var charsetMatch = CharsetRegex.Match(headSample);
            if (charsetMatch.Success)
            {
                try
                {
                    encoding = Encoding.GetEncoding(charsetMatch.Groups[1].Value.Trim());
                    text = encoding.GetString(data);
                }
                catch (Exception ex)
                {
                    Logger.Debug("DecodeText", ex);
                }
            }
            return text;
        }

        private static bool LooksLikeSvg(string sourceUrl, string contentType, byte[] data)
        {
            if (!string.IsNullOrEmpty(contentType) &&
                contentType.IndexOf("svg", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            if (!string.IsNullOrEmpty(sourceUrl) &&
                sourceUrl.IndexOf(".svg", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            int sampleLength = Math.Min(data.Length, 512);
            string sample = Encoding.UTF8.GetString(data, 0, sampleLength);
            return sample.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal sealed class DiscoveredIconLink
        {
            public string Url { get; set; }
            public int Size { get; set; }
            public int Priority { get; set; }
            public IconTier Tier { get; set; }
            public string SourceType { get; set; }
            public bool IsSvgHint { get; set; }
            public double BaseConfidence { get; set; }
        }

        private sealed class DownloadResult
        {
            public byte[] Data { get; set; }
            public Uri ResponseUri { get; set; }
            public string ContentType { get; set; }
            public HttpStatusCode? StatusCode { get; set; }
            public bool InitialOriginUnreachable { get; set; }
        }

        private sealed class CandidateDownloadOutcome
        {
            public CandidateDownloadOutcome(int order, IconCandidate candidate)
            {
                Order = order;
                Candidate = candidate;
            }

            public int Order { get; private set; }
            public IconCandidate Candidate { get; private set; }
        }
    }
}
