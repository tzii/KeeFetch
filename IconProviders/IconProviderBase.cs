using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KeeFetch.IconSelection;

namespace KeeFetch.IconProviders
{
    /// <summary>
    /// Shared HTTP download logic for resolver providers.
    /// </summary>
    internal abstract class IconProviderBase : IIconProvider
    {
        /// <summary>Maximum size for a downloaded icon in bytes (512 KB).</summary>
        protected const long MaxIconDownloadBytes = 512 * 1024;

        private const string UserAgentString =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";

        private static readonly Random RetryJitter = new Random();
        private static readonly object RetryJitterLock = new object();

        public abstract string Name { get; }
        public abstract ProviderCapabilities Capabilities { get; }
        protected abstract string BuildRequestUrl(IconRequest request);

        /// <summary>
        /// Returns at most one candidate for single-endpoint providers.
        /// </summary>
        public virtual async Task<IReadOnlyList<IconCandidate>> GetCandidatesAsync(IconRequest request,
            CancellationToken token = default(CancellationToken))
        {
            var empty = new List<IconCandidate>(0);
            if (request == null || string.IsNullOrWhiteSpace(request.TargetHost))
                return empty;

            if (!Capabilities.AllowPrivateHosts && Util.IsPrivateHost(request.TargetHost))
                return empty;

            string requestUrl = BuildRequestUrl(request);
            if (string.IsNullOrWhiteSpace(requestUrl))
                return empty;

            var candidate = await DownloadCandidateAsync(requestUrl, request, token).ConfigureAwait(false);
            if (candidate == null)
                return empty;

            return new List<IconCandidate> { candidate };
        }

        protected async Task<IconCandidate> DownloadCandidateAsync(string url, IconRequest request,
            CancellationToken token = default(CancellationToken))
        {
            int attempt = 0;
            int timeoutMs = Math.Max(1000, request.TimeoutMs);
            string currentUrl = url;
            Exception lastTransportException = null;
            int retryDelayMs = 0;

            while (attempt < 2)
            {
                // The backoff runs here, at the start of the retry, so every
                // path that decides to retry (including an early `continue`
                // on a 429/503 response) waits before contacting the host again.
                if (retryDelayMs > 0)
                {
                    await Task.Delay(retryDelayMs, token).ConfigureAwait(false);
                    retryDelayMs = 0;
                }

                bool shouldRetry = false;
                HttpStatusCode? statusCode = null;
                string contentType = null;

                try
                {
                    token.ThrowIfCancellationRequested();
                    lastTransportException = null;

                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        cts.CancelAfter(timeoutMs);
                        // Every redirect hop is checked against the private-host
                        // policy BEFORE the request is issued; the final response
                        // is disposed by the caller on every path.
                        using (var response = await SharedHttp.SendFollowingRedirectsAsync(
                            currentUrl, ConfigureResolverRequest, AllowRedirectHop,
                            Name, cts.Token).ConfigureAwait(false))
                        {
                            // Rejected hop or redirect limit: no candidate.
                            if (response == null)
                                return null;

                            statusCode = response.StatusCode;
                            contentType = response.Content.Headers.ContentType != null
                                ? response.Content.Headers.ContentType.MediaType
                                : null;

                            if (!response.IsSuccessStatusCode)
                            {
                                await SharedHttp.DrainSmallBodyForKeepAliveAsync(response, cts.Token)
                                    .ConfigureAwait(false);
                                bool retryableStatus = IsRetryableStatus(response.StatusCode);
                                shouldRetry = attempt == 0 && retryableStatus;
                                if (!shouldRetry)
                                {
                                    // A repeated 429/5xx is a transient provider outage,
                                    // not a definitive miss; surface it as a transport error
                                    // so it is never cached as an empty result for the run.
                                    if (retryableStatus)
                                    {
                                        lastTransportException = new HttpRequestException(
                                            Name + " returned transient HTTP " + (int)response.StatusCode);
                                        break;
                                    }
                                    return null;
                                }
                                retryDelayMs = RetryDelayMs(true);
                                continue;
                            }

                            // Defense in depth: the manual redirect loop already
                            // refuses disallowed hosts before contact; a transport
                            // that followed redirects anyway must still be caught.
                            Uri finalUri = response.RequestMessage != null
                                ? response.RequestMessage.RequestUri
                                : null;
                            if (finalUri == null)
                                finalUri = TryParseUri(currentUrl);
                            if (!AllowRedirectHop(finalUri))
                                return null;

                            var contentLength = response.Content.Headers.ContentLength;
                            if (contentLength.HasValue && contentLength.Value > MaxIconDownloadBytes)
                                return null;

                            byte[] data;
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
                                        return null;

                                    byte[] buffer = new byte[8192];
                                    int read;
                                    long total = 0;

                                    while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false)) > 0)
                                    {
                                        await ms.WriteAsync(buffer, 0, read, cts.Token).ConfigureAwait(false);
                                        total += read;
                                        if (total > MaxIconDownloadBytes)
                                            return null;
                                    }

                                    data = ms.ToArray();
                                }

                                return BuildCandidateFromData(currentUrl, request, data, contentType);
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
                    Logger.Debug(Name, ex);
                    lastTransportException = ex;
                    shouldRetry = attempt == 0;
                }
                catch (IOException ex)
                {
                    Logger.Debug(Name, ex);
                    lastTransportException = ex;
                    shouldRetry = attempt == 0;
                }
                catch (Exception ex)
                {
                    Logger.Warn(Name, ex);
                    return null;
                }
                finally
                {
                    attempt++;
                }

                if (shouldRetry && attempt < 2)
                {
                    retryDelayMs = RetryDelayMs(IsRetryableStatus(statusCode));
                    continue;
                }

                break;
            }

            // A transport-level failure after retries must stay distinguishable
            // from an ordinary empty result; the downloader labels the thrown
            // exception as a provider error.
            if (lastTransportException != null)
                throw lastTransportException;

            return null;
        }

        private static void ConfigureResolverRequest(HttpRequestMessage request)
        {
            request.Headers.Add("User-Agent", UserAgentString);
            request.Headers.Add("Accept", "image/svg+xml,image/webp,image/apng,image/*,*/*;q=0.8");
        }

        /// <summary>
        /// True when this provider may contact <paramref name="destination"/>.
        /// Null destinations are refused (fail closed).
        /// </summary>
        private bool AllowRedirectHop(Uri destination)
        {
            if (destination == null)
                return false;
            if (Capabilities.AllowPrivateHosts)
                return true;
            return !Util.IsPrivateHost(destination.Host);
        }

        private static Uri TryParseUri(string url)
        {
            Uri parsed;
            if (Uri.TryCreate(url, UriKind.Absolute, out parsed))
                return parsed;
            return null;
        }

        private IconCandidate BuildCandidateFromData(string sourceUrl, IconRequest request, byte[] data, string contentType)
        {
            if (data == null || data.Length == 0)
                return null;

            bool isSvg = LooksLikeSvg(sourceUrl, contentType, data);
            if (isSvg)
            {
                return new IconCandidate
                {
                    ProviderName = Name,
                    TargetHost = request.TargetHost,
                    SourceUrl = sourceUrl,
                    Tier = Capabilities.DefaultTier,
                    RawData = data,
                    NormalizedPngData = null,
                    OriginalFormat = "svg",
                    Width = 0,
                    Height = 0,
                    IsSvg = true,
                    IsSynthetic = Capabilities.IsSyntheticCapable,
                    IsPlaceholderSuspected = Capabilities.IsPlaceholderProne,
                    IsBlankSuspected = false,
                    ConfidenceScore = Math.Max(0.05, Capabilities.BaseConfidence - 0.45),
                    Notes = "SVG detected; provider returned non-raster payload."
                };
            }

            byte[] normalizedPng;
            int width;
            int height;
            string format;
            bool isBlank;
            if (!Util.InspectAndNormalizeImage(data, out normalizedPng, out width, out height,
                out format, out isBlank))
            {
                return null;
            }

            double score = Capabilities.BaseConfidence + ComputeSizeScore(width, height);
            if (isBlank)
                score -= 0.35;

            score = Math.Max(0.0, Math.Min(1.0, score));

            return new IconCandidate
            {
                ProviderName = Name,
                TargetHost = request.TargetHost,
                SourceUrl = sourceUrl,
                Tier = Capabilities.DefaultTier,
                RawData = data,
                NormalizedPngData = normalizedPng,
                OriginalFormat = string.IsNullOrEmpty(format) ? "unknown" : format,
                Width = width,
                Height = height,
                IsSvg = false,
                IsSynthetic = Capabilities.IsSyntheticCapable,
                IsPlaceholderSuspected = Capabilities.IsPlaceholderProne ||
                    (Capabilities.IsSyntheticCapable && isBlank),
                IsBlankSuspected = isBlank,
                ConfidenceScore = score,
                Notes = isBlank ? "Image appears visually blank." : string.Empty
            };
        }

        private static double ComputeSizeScore(int width, int height)
        {
            int max = Math.Max(width, height);
            if (max <= 0) return 0.0;
            if (max >= 192) return 0.16;
            if (max >= 128) return 0.12;
            if (max >= 64) return 0.08;
            if (max >= 32) return 0.04;
            return 0.01;
        }

        /// <summary>Backoff before a retry: longer when the server asked to slow down.</summary>
        internal static int RetryDelayMs(bool serverAskedToSlowDown)
        {
            return serverAskedToSlowDown ? 250 + NextJitter(350) : 150 + NextJitter(250);
        }

        private static bool IsRetryableStatus(HttpStatusCode? statusCode)
        {
            if (!statusCode.HasValue)
                return false;

            return statusCode.Value == (HttpStatusCode)429 ||
                   statusCode.Value == HttpStatusCode.ServiceUnavailable ||
                   statusCode.Value == HttpStatusCode.GatewayTimeout ||
                   statusCode.Value == HttpStatusCode.BadGateway;
        }

        private static int NextJitter(int maxExclusive)
        {
            lock (RetryJitterLock)
            {
                return RetryJitter.Next(0, Math.Max(1, maxExclusive));
            }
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
    }
}
