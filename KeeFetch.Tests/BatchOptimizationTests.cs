using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KeeFetch.Batch;
using KeePass.App.Configuration;
using KeePassLib;
using KeePassLib.Keys;
using KeePassLib.Security;
using KeePassLib.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KeeFetch.Tests
{
    [TestClass]
    [DoNotParallelize] // mutates SharedHttp and static caches
    public class BatchOptimizationTests
    {
        private static byte[] quadrantPng192;
        private static byte[] quadrantPng64;

        [ClassInitialize]
        public static void ClassInit(TestContext context)
        {
            quadrantPng192 = CreateQuadrantPng(192, Color.Crimson, Color.RoyalBlue, Color.ForestGreen, Color.DarkOrange);
            quadrantPng64 = CreateQuadrantPng(64, Color.Teal, Color.Purple, Color.Goldenrod, Color.SlateBlue);
        }

        [TestCleanup]
        public void Cleanup()
        {
            SharedHttp.ResetClientForTests();
            FaviconDownloader.ClearCache();
        }

        private static byte[] CreateQuadrantPng(int size, Color c1, Color c2, Color c3, Color c4)
        {
            using (var bitmap = new Bitmap(size, size))
            {
                for (int x = 0; x < size; x++)
                for (int y = 0; y < size; y++)
                {
                    Color c = (x < size / 2 && y < size / 2) ? c1
                        : (x >= size / 2 && y < size / 2) ? c2
                        : (x < size / 2) ? c3 : c4;
                    bitmap.SetPixel(x, y, c);
                }
                using (var ms = new MemoryStream())
                {
                    bitmap.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
        }

        private sealed class CountingHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler;
            public readonly ConcurrentDictionary<string, int> UrlCounts =
                new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly ConcurrentDictionary<string, int> HostCounts =
                new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            public CountingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                this.handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                string url = request.RequestUri != null ? request.RequestUri.AbsoluteUri : string.Empty;
                string host = request.RequestUri != null ? request.RequestUri.Host : string.Empty;
                UrlCounts.AddOrUpdate(url, 1, (_, n) => n + 1);
                HostCounts.AddOrUpdate(host, 1, (_, n) => n + 1);
                return handler(request, cancellationToken);
            }

            public int RequestsForHost(string hostFragment)
            {
                return HostCounts
                    .Where(kv => kv.Key.IndexOf(hostFragment, StringComparison.OrdinalIgnoreCase) >= 0)
                    .Sum(kv => kv.Value);
            }
        }

        private static HttpResponseMessage OkBytes(HttpRequestMessage req, byte[] bytes, string mediaType = "image/png")
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(bytes)
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            return resp;
        }

        private static HttpResponseMessage OkText(HttpRequestMessage req, string text, string mediaType = "text/html")
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(text, Encoding.UTF8, mediaType)
            };
        }

        private static HttpResponseMessage Status(HttpRequestMessage req, HttpStatusCode code)
        {
            return new HttpResponseMessage(code)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(new byte[] { 32 })
            };
        }

        [TestMethod]
        public async Task DirectSite_StrongWave1Candidate_SkipsManifestAndLowerPriorityWaves()
        {
            const string html = "<html><head>" +
                "<link rel=\"apple-touch-icon\" sizes=\"180x180\" href=\"/apple-touch-icon.png\">" +
                "<link rel=\"icon\" sizes=\"64x64\" href=\"/icon-64.png\">" +
                "<link rel=\"icon\" sizes=\"32x32\" href=\"/icon-32.png\">" +
                "<link rel=\"manifest\" href=\"/site.webmanifest\">" +
                "<meta property=\"og:image\" content=\"/og.png\">" +
                "</head></html>";

            var handler = new CountingHandler((req, ct) =>
            {
                string path = req.RequestUri.AbsolutePath;
                if (path == "/") return Task.FromResult(OkText(req, html));
                if (path == "/apple-touch-icon.png") return Task.FromResult(OkBytes(req, quadrantPng192));
                if (path == "/site.webmanifest")
                    return Task.FromResult(OkText(req, "{\"icons\":[{\"src\":\"/mf.png\",\"sizes\":\"192x192\"}]}", "application/json"));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var result = await new FaviconDownloader(config).DownloadAsync("https://wave-stop.example/");

            Assert.AreEqual(FaviconStatus.Success, result.Status);
            Assert.AreEqual("Direct Site", result.Provider);
            Assert.IsFalse(handler.UrlCounts.ContainsKey("https://wave-stop.example/site.webmanifest"),
                "Manifest should be skipped when wave 1 already yields a strong canonical raster icon.");
            Assert.IsFalse(handler.UrlCounts.ContainsKey("https://wave-stop.example/og.png"),
                "Lower-priority og:image wave should be skipped after a strong wave-1 hit.");
        }

        [TestMethod]
        public async Task DirectSite_WhiteBackgroundAppleIcon_StillFindsTransparentManifestIcon()
        {
            const string html = "<html><head>" +
                "<link rel=\"apple-touch-icon\" sizes=\"180x180\" href=\"/apple-touch-icon.png\">" +
                "<link rel=\"manifest\" href=\"/site.webmanifest\">" +
                "</head></html>";
            byte[] whiteApple = LogoPng(180, Color.White);
            byte[] transparent = LogoPng(512, Color.Transparent);

            var handler = new CountingHandler((req, ct) =>
            {
                string path = req.RequestUri.AbsolutePath;
                if (path == "/") return Task.FromResult(OkText(req, html));
                if (path == "/apple-touch-icon.png") return Task.FromResult(OkBytes(req, whiteApple));
                if (path == "/site.webmanifest")
                    return Task.FromResult(OkText(req, "{\"icons\":[{\"src\":\"/mf-512.png\",\"sizes\":\"512x512\"}]}", "application/json"));
                if (path == "/mf-512.png") return Task.FromResult(OkBytes(req, transparent));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var result = await new FaviconDownloader(config).DownloadAsync("https://white-apple.example/");

            Assert.AreEqual(FaviconStatus.Success, result.Status);
            using (var stream = new MemoryStream(result.IconData))
            using (var bitmap = new Bitmap(stream))
                Assert.AreEqual(0, bitmap.GetPixel(0, 0).A, "The transparent icon should be used, not the one on a white square.");
        }

        private static byte[] LogoPng(int size, Color background)
        {
            using (var bitmap = new Bitmap(size, size))
            using (var graphics = Graphics.FromImage(bitmap))
            using (var stream = new MemoryStream())
            {
                graphics.Clear(background);
                graphics.FillRectangle(Brushes.Black, size / 4, size / 4, size / 2, size / 4);
                graphics.FillRectangle(Brushes.Red, size / 4, size / 2, size / 2, size / 4);
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                return stream.ToArray();
            }
        }

        [TestMethod]
        public async Task DirectSite_DeferredManifest_StillRunsWhenHtmlIconMisses()
        {
            const string html = "<html><head>" +
                "<link rel=\"apple-touch-icon\" sizes=\"180x180\" href=\"/missing-apple.png\">" +
                "<link rel=\"manifest\" href=\"/site.webmanifest\">" +
                "</head></html>";

            var handler = new CountingHandler((req, ct) =>
            {
                string path = req.RequestUri.AbsolutePath;
                if (path == "/") return Task.FromResult(OkText(req, html));
                if (path == "/site.webmanifest")
                    return Task.FromResult(OkText(req, "{\"icons\":[{\"src\":\"/mf-192.png\",\"sizes\":\"192x192\"}]}", "application/json"));
                if (path == "/mf-192.png") return Task.FromResult(OkBytes(req, quadrantPng192));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var result = await new FaviconDownloader(config).DownloadAsync("https://manifest-fallback.example/");

            Assert.AreEqual(FaviconStatus.Success, result.Status);
            Assert.IsTrue(handler.UrlCounts.ContainsKey("https://manifest-fallback.example/site.webmanifest"),
                "Deferred manifest must still be fetched when HTML/well-known candidates miss.");
            Assert.IsTrue(handler.UrlCounts.ContainsKey("https://manifest-fallback.example/mf-192.png"));
        }

        [TestMethod]
        [DataRow(302)]
        [DataRow(308)]
        public async Task DirectSite_RedirectedManifest_ResolvesIconFromFinalDocument(int status)
        {
            var handler = new CountingHandler((req, ct) =>
            {
                switch (req.RequestUri.AbsolutePath)
                {
                    case "/":
                        return Task.FromResult(OkText(req, "<head><link rel='manifest' href='/site.webmanifest'></head>"));
                    case "/site.webmanifest":
                        var redirect = Status(req, (HttpStatusCode)status);
                        redirect.Headers.Location = new Uri("/pwa/app.webmanifest", UriKind.Relative);
                        return Task.FromResult(redirect);
                    case "/pwa/app.webmanifest":
                        return Task.FromResult(OkText(req, "{\"icons\":[{\"src\":\"icons/app.png\",\"sizes\":\"192x192\"}]}",
                            "application/manifest+json"));
                    case "/pwa/icons/app.png":
                        return Task.FromResult(OkBytes(req, quadrantPng192));
                    default:
                        return Task.FromResult(Status(req, HttpStatusCode.NotFound));
                }
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var result = await new FaviconDownloader(config).DownloadAsync("https://redirect.example/");

            Assert.IsTrue(handler.UrlCounts.ContainsKey("https://redirect.example/pwa/app.webmanifest"));
            Assert.IsTrue(handler.UrlCounts.ContainsKey("https://redirect.example/pwa/icons/app.png"));
            Assert.IsFalse(handler.UrlCounts.ContainsKey("https://redirect.example/icons/app.png"));
            Assert.AreEqual(FaviconStatus.Success, result.Status);
            Assert.AreEqual("Direct Site", result.Provider);
        }

        [TestMethod]
        public async Task DirectSite_TransportFailureOnOrigin_SkipsWellKnownProbes_WhileHttp403StillProbes()
        {
            var handler = new CountingHandler((req, ct) =>
            {
                if (req.RequestUri.Host.Equals("dead-host.example", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpRequestException("Synthetic DNS failure",
                        new WebException("No such host", WebExceptionStatus.NameResolutionFailure));
                }

                if (req.RequestUri.AbsolutePath == "/")
                    return Task.FromResult(Status(req, HttpStatusCode.Forbidden));
                if (req.RequestUri.AbsolutePath == "/favicon.ico")
                    return Task.FromResult(OkBytes(req, quadrantPng64));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var downloader = new FaviconDownloader(config);

            var deadResult = await downloader.DownloadAsync("https://dead-host.example/");
            Assert.AreEqual(FaviconStatus.NotFound, deadResult.Status);
            Assert.IsFalse(handler.UrlCounts.ContainsKey("https://dead-host.example/favicon.ico"),
                "Unreachable origin transport failure must not waste probes on well-known paths.");

            var forbiddenRootResult = await downloader.DownloadAsync("https://root-403.example/");
            Assert.AreEqual(FaviconStatus.Success, forbiddenRootResult.Status);
            Assert.IsTrue(handler.UrlCounts.ContainsKey("https://root-403.example/favicon.ico"),
                "HTTP 403 on root page must still probe /favicon.ico.");
        }

        [TestMethod]
        public async Task ReviewMissKeepsRejectionEvidenceWithoutCachingImagePayloads()
        {
            var handler = new CountingHandler((req, ct) =>
            {
                if (req.RequestUri.AbsolutePath == "/")
                    return Task.FromResult(OkText(req, "<link rel='icon' href='/only.svg'>"));
                if (req.RequestUri.AbsolutePath == "/only.svg")
                    return Task.FromResult(OkText(req, "<svg></svg>", "image/svg+xml"));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy", ReviewFirst = true };
            var downloader = new FaviconDownloader(config);
            const string address = "https://svg-only.example";
            var first = await downloader.DownloadAsync(address);
            Assert.AreEqual(FaviconStatus.NotFound, first.Status);
            Assert.IsNotNull(first.RejectedCandidates.Single().RawData);
            var cached = await downloader.DownloadAsync(address);
            StringAssert.Contains(cached.DiagnosticsSummary, "negative-cache-hit");
            var rejected = cached.RejectedCandidates.Single();
            StringAssert.Contains(rejected.Notes, "SVG");
            Assert.IsNull(rejected.RawData);
            Assert.IsNull(rejected.NormalizedPngData);
        }

        [TestMethod]
        public async Task ReviewDoesNotRetainRawProviderImagesAfterStagingWinners()
        {
            var handler = new CountingHandler((req, ct) => Task.FromResult(
                req.RequestUri.Host == "www.google.com"
                    ? OkBytes(req, quadrantPng192)
                    : Status(req, HttpStatusCode.NotFound)));
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday", ReviewFirst = true };
            var downloader = new FaviconDownloader(config);
            var result = await downloader.DownloadAsync("https://review.example");
            Assert.AreEqual(FaviconStatus.Success, result.Status);
            var cache = (System.Collections.IDictionary)typeof(FaviconDownloader)
                .GetField("providerCandidateCache", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(downloader);
            foreach (System.Collections.ICollection candidates in cache.Values)
                Assert.AreEqual(0, candidates.Count, "Raw provider responses bypass the staged PNG budget.");
        }

        [TestMethod]
        public async Task ThirdPartyProviderCache_DeduplicatesHttpAndHttpsWithinInstance_AndIsolatesInstances()
        {
            var handler = new CountingHandler((req, ct) =>
            {
                if (req.RequestUri.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(OkBytes(req, quadrantPng192));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday" };
            var downloader = new FaviconDownloader(config);

            var httpResult = await downloader.DownloadAsync("http://dual-scheme.example/a");
            var httpsResult = await downloader.DownloadAsync("https://dual-scheme.example/b");

            Assert.AreEqual(FaviconStatus.Success, httpResult.Status);
            Assert.AreEqual(FaviconStatus.Success, httpsResult.Status);
            Assert.AreEqual(1, handler.RequestsForHost("www.google.com"),
                "http:// and https:// for the same host should reuse the third-party resolver lookup within one run.");

            FaviconDownloader.ClearCache();
            var freshDownloader = new FaviconDownloader(config);
            var freshResult = await freshDownloader.DownloadAsync("https://dual-scheme.example/c");
            Assert.AreEqual(FaviconStatus.Success, freshResult.Status);
            Assert.AreEqual(2, handler.RequestsForHost("www.google.com"),
                "A fresh downloader instance must not inherit provider-level cache from an earlier instance.");
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task AndroidDownload_SharedDomain_IsolatesPackageAndWebResults(bool webFirst)
        {
            const string dialer = "androidapp://com.google.android.dialer";
            const string search = "androidapp://com.google.android.googlequicksearchbox";
            const string web = "https://google.com/";
            byte[] siteIcon = LogoPng(64, Color.Transparent);
            var handler = new CountingHandler((req, ct) =>
            {
                var uri = req.RequestUri;
                if (uri.Host == "google.com" && uri.AbsolutePath == "/favicon.ico")
                    return Task.FromResult(OkBytes(req, siteIcon));
                if (uri.Host == "play.google.com")
                {
                    string image = uri.Query == "?id=com.google.android.dialer" ? "dialer" : "search";
                    return Task.FromResult(OkText(req, "<img src='https://play-lh.googleusercontent.com/" + image + "=s128'>"));
                }
                if (uri.Host == "play-lh.googleusercontent.com")
                    return Task.FromResult(OkBytes(req, uri.AbsolutePath == "/dialer=s128" ? quadrantPng192 : quadrantPng64));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday" };
            var downloader = new FaviconDownloader(config);
            if (webFirst)
                Assert.AreEqual("Direct Site", (await downloader.DownloadAsync(web)).Provider);

            var first = await downloader.DownloadAsync(dialer);
            var second = await downloader.DownloadAsync(search);
            var site = await downloader.DownloadAsync(web);
            var repeated = await downloader.DownloadAsync(dialer + "/activity");

            Assert.AreEqual(2, handler.RequestsForHost("play.google.com"));
            Assert.AreEqual("Google Play", first.Provider);
            Assert.AreEqual("Google Play", second.Provider);
            Assert.AreEqual("Direct Site", site.Provider);
            Assert.AreEqual(dialer, first.CacheKey);
            Assert.AreEqual(search, second.CacheKey);
            Assert.AreEqual("https://google.com:443", site.CacheKey);
            CollectionAssert.AreNotEqual(first.IconData, second.IconData);
            CollectionAssert.AreNotEqual(first.IconData, site.IconData);
            CollectionAssert.AreNotEqual(second.IconData, site.IconData);
            CollectionAssert.AreEqual(first.IconData, repeated.IconData);
            Assert.AreEqual("Cache", repeated.ProviderMetrics.Single().ProviderName);
        }

        [TestMethod]
        public async Task AndroidDownload_PackageCaseSeparatesInFlightAndCachedIcons()
        {
            const string upper = "androidapp://com.example.App";
            const string lower = "androidapp://com.example.app";
            var gate = new TaskCompletionSource<bool>();
            var handler = new CountingHandler(async (req, ct) =>
            {
                var uri = req.RequestUri;
                if (uri.Host == "play.google.com")
                {
                    await gate.Task.ConfigureAwait(false);
                    string image = uri.Query == "?id=com.example.App" ? "upper" : "lower";
                    return OkText(req, "<img src='https://play-lh.googleusercontent.com/" + image + "=s128'>");
                }
                if (uri.Host == "play-lh.googleusercontent.com")
                    return OkBytes(req, uri.AbsolutePath == "/upper=s128" ? quadrantPng192 : quadrantPng64);
                return Status(req, HttpStatusCode.NotFound);
            });
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday" };
            var downloader = new FaviconDownloader(config);
            var first = downloader.DownloadAsync(upper);
            var second = downloader.DownloadAsync(lower);
            var same = downloader.DownloadAsync("ANDROIDAPP://com.example.App/activity");
            gate.SetResult(true);
            var results = await Task.WhenAll(first, second, same);
            Assert.AreEqual(2, handler.RequestsForHost("play.google.com"));
            Assert.AreEqual(upper, results[0].CacheKey);
            Assert.AreEqual(lower, results[1].CacheKey);
            Assert.AreEqual("Google Play", results[0].Provider);
            Assert.AreEqual("Google Play", results[1].Provider);
            CollectionAssert.AreNotEqual(results[0].IconData, results[1].IconData);
            CollectionAssert.AreEqual(results[0].IconData, results[2].IconData);
            CollectionAssert.AreEqual(results[0].IconData, (await downloader.DownloadAsync(upper)).IconData);
            CollectionAssert.AreEqual(results[1].IconData, (await downloader.DownloadAsync(lower)).IconData);
            Assert.AreEqual(2, handler.RequestsForHost("play.google.com"));
        }

        [TestMethod]
        public async Task AndroidDownload_PackageCaseSeparatesNegativeResults()
        {
            var handler = new CountingHandler((req, ct) =>
            {
                var uri = req.RequestUri;
                if (uri.Host == "play.google.com" && uri.Query == "?id=com.example.app")
                    return Task.FromResult(OkText(req, "<img src='https://play-lh.googleusercontent.com/lower=s128'>"));
                if (uri.Host == "play-lh.googleusercontent.com")
                    return Task.FromResult(OkBytes(req, quadrantPng192));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday" };
            var downloader = new FaviconDownloader(config);
            Assert.AreEqual(FaviconStatus.NotFound, (await downloader.DownloadAsync("androidapp://com.example.App")).Status);
            Assert.AreEqual(FaviconStatus.Success, (await downloader.DownloadAsync("androidapp://com.example.app")).Status);
            Assert.AreEqual(FaviconStatus.NotFound, (await downloader.DownloadAsync("androidapp://com.example.App/activity")).Status);
            Assert.AreEqual(2, handler.RequestsForHost("play.google.com"));
        }

        [TestMethod]
        public async Task BatchDialog_GroupsByExactPackageCaseButNormalizesWebOrigins()
        {
            var handler = new CountingHandler((req, ct) => Task.FromResult(Status(req, HttpStatusCode.NotFound)));
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var db = new PwDatabase();
            db.New(new IOConnectionInfo(), new CompositeKey());
            string[] urls = {
                "androidapp://com.example.App", "androidapp://com.example.app",
                "ANDROIDAPP://com.example.App/activity", "https://Web.Example/one", "https://web.example/two"
            };
            var entries = urls.Select(url =>
            {
                var entry = new PwEntry(true, true);
                entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, url));
                db.RootGroup.AddEntry(entry, true);
                return entry;
            }).ToArray();
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday" };
            var dialog = new FaviconDialog(null, config, entries, false);
            typeof(FaviconDialog).GetMethod("ResetRunState", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(dialog, null);
            dialog.CaptureEntries(db);
            await dialog.DoWork(CancellationToken.None);
            Assert.AreEqual(2, handler.RequestsForHost("play.google.com"));
            Assert.AreEqual(1, handler.UrlCounts["https://web.example/"]);
        }

        [TestMethod]
        public async Task AndroidDownload_CoalescesAndCaches_AndRespectsPrivacyMode()
        {
            const string playHtml = "<html><head><img src=\"https://play-lh.googleusercontent.com/app=s128\"></head></html>";
            var handler = new CountingHandler(async (req, ct) =>
            {
                if (req.RequestUri.Host.Equals("play.google.com", StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Delay(25, ct).ConfigureAwait(false);
                    return OkText(req, playHtml);
                }
                if (req.RequestUri.Host.Equals("play-lh.googleusercontent.com", StringComparison.OrdinalIgnoreCase))
                    return OkBytes(req, quadrantPng192);
                return Status(req, HttpStatusCode.NotFound);
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var balancedConfig = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday" };
            var balancedDownloader = new FaviconDownloader(balancedConfig);

            var tasks = Enumerable.Range(0, 6)
                .Select(_ => balancedDownloader.DownloadAsync("androidapp://com.coalesce.app"))
                .ToArray();
            var results = await Task.WhenAll(tasks);

            Assert.IsTrue(results.All(r => r.Status == FaviconStatus.Success));
            Assert.AreEqual(1, handler.RequestsForHost("play.google.com"),
                "Concurrent androidapp:// requests for the same package must coalesce to one Play lookup.");

            // Privacy mode must NOT receive the Balanced cached icon and must make 0 Play calls.
            var privacyConfig = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var privacyResult = await new FaviconDownloader(privacyConfig)
                .DownloadAsync("androidapp://com.coalesce.app");

            Assert.AreEqual(FaviconStatus.NotFound, privacyResult.Status,
                "Privacy profile must not reuse an icon cached under Balanced policy.");
            Assert.AreEqual(1, handler.RequestsForHost("play.google.com"),
                "Privacy profile must never contact Google Play.");
        }

        [TestMethod]
        public async Task BatchDialog_DeduplicatesRepeatedDomains_PreservesOrderPrivacyAndUndo()
        {
            var handler = new CountingHandler((req, ct) =>
            {
                string host = req.RequestUri.Host;
                if (host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(OkBytes(req, quadrantPng192));
                if (req.RequestUri.AbsolutePath == "/")
                    return Task.FromResult(OkText(req, "<html><head><link rel=\"apple-touch-icon\" sizes=\"180x180\" href=\"/apple-touch-icon.png\"></head></html>"));
                if (req.RequestUri.AbsolutePath == "/apple-touch-icon.png")
                    return Task.FromResult(OkBytes(req, quadrantPng192));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var db = new PwDatabase();
            db.New(new IOConnectionInfo(), new CompositeKey());

            // 100 entries across only 5 unique domains (20 duplicates each, sorted).
            var entries = new PwEntry[100];
            for (int i = 0; i < 100; i++)
            {
                var entry = new PwEntry(true, true);
                entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, "Entry " + i));
                entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://batch" + (i / 20) + ".example/login/" + i));
                db.RootGroup.AddEntry(entry, true);
                entries[i] = entry;
            }

            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var dialog = new FaviconDialog(null, config, entries, false);
            typeof(FaviconDialog).GetMethod("ResetRunState", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(dialog, null);

            dialog.CaptureEntries(db);
            await dialog.DoWork(CancellationToken.None);

            // Apply all queued icon updates and verify Undo removes every added icon.
            var pendingField = typeof(FaviconDialog).GetField("pendingIconUpdates", BindingFlags.Instance | BindingFlags.NonPublic);
            var queue = pendingField.GetValue(dialog);
            var tryDequeue = queue.GetType().GetMethod("TryDequeue");
            var applyMethod = typeof(FaviconDialog).GetMethod("ApplyIconUpdate", BindingFlags.Instance | BindingFlags.NonPublic);

            int applied = 0;
            object[] dqArgs = new object[] { null };
            while ((bool)tryDequeue.Invoke(queue, dqArgs))
            {
                applyMethod.Invoke(dialog, new object[] { db, dqArgs[0] });
                applied++;
            }

            Assert.AreEqual(100, applied);
            Assert.AreEqual(0, handler.RequestsForHost("www.google.com"),
                "Privacy profile must never contact third-party resolvers.");
            // 5 domains * (1 HTML + up to 3 wave-1 icon requests) <= 20 total HTTP requests for 100 entries.
            int totalRequests = handler.HostCounts.Values.Sum();
            Assert.IsTrue(totalRequests <= 20,
                "Expected <= 20 HTTP requests for 100 entries across 5 domains, got " + totalRequests);

            var changeSet = (RunChangeSet)typeof(FaviconDialog)
                .GetField("changeSet", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(dialog);
            int restored = changeSet.Undo(db);

            Assert.AreEqual(100, restored);
            Assert.AreEqual(0, db.CustomIcons.Count);
            Assert.IsTrue(entries.All(e => e.CustomIconUuid.Equals(PwUuid.Zero)));
        }

        [TestMethod]
        public void RunChangeSetUndo_ManyDistinctIcons_RestoresAndKeepsInUseIcon()
        {
            var db = new PwDatabase();
            db.New(new IOConnectionInfo(), new CompositeKey());

            var entries = new PwEntry[200];
            for (int i = 0; i < 200; i++)
            {
                var entry = new PwEntry(true, true);
                entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, "E" + i));
                db.RootGroup.AddEntry(entry, true);
                entries[i] = entry;
            }
            var externalEntry = new PwEntry(true, true);
            db.RootGroup.AddEntry(externalEntry, true);

            var dialog = new FaviconDialog(null, new Configuration(new AceCustomConfig()), entries, false);
            typeof(FaviconDialog).GetMethod("ResetRunState", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(dialog, null);
            var pendingType = typeof(FaviconDialog).GetNestedType("PendingIconUpdate", BindingFlags.NonPublic);
            var applyMethod = typeof(FaviconDialog).GetMethod("ApplyIconUpdate", BindingFlags.Instance | BindingFlags.NonPublic);

            for (int i = 0; i < 200; i++)
            {
                // Distinct 16-byte hash per icon so 100 unique custom icons are added.
                byte[] fakeHash = new byte[16];
                fakeHash[0] = (byte)(i % 100);
                fakeHash[1] = 0xAA;
                object pending = Activator.CreateInstance(pendingType, new object[]
                {
                    i, entries[i], fakeHash, quadrantPng64, "site" + (i % 100) + ".example",
                    IconSelection.IconTier.SiteCanonical, false, "https://site" + (i % 100) + ".example/",
                    "direct-site", 5L, string.Empty, "E" + i
                });
                applyMethod.Invoke(dialog, new object[] { db, pending });
            }

            Assert.AreEqual(100, db.CustomIcons.Count);
            PwUuid keptIconUuid = entries[0].CustomIconUuid;
            externalEntry.CustomIconUuid = keptIconUuid;

            var changeSet = (RunChangeSet)typeof(FaviconDialog)
                .GetField("changeSet", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(dialog);
            int restored = changeSet.Undo(db);

            Assert.AreEqual(200, restored);
            Assert.AreEqual(1, db.CustomIcons.Count, "Only the icon still used by an unrelated entry may remain.");
            Assert.AreEqual(0, db.GetCustomIconIndex(keptIconUuid));
            Assert.AreEqual(99u, db.DeletedObjects.UCount);
            Assert.AreEqual(99, db.DeletedObjects.Select(item => item.Uuid).Distinct().Count());
            Assert.IsFalse(db.DeletedObjects.Any(item => item.Uuid.Equals(keptIconUuid)));
        }

        [TestMethod]
        public async Task NegativeCache_ExpiresAfterShortTtl()
        {
            int calls = 0;
            var handler = new CountingHandler((req, ct) =>
            {
                int n = Interlocked.Increment(ref calls);
                if (n <= 4)
                    return Task.FromResult(Status(req, HttpStatusCode.NotFound));
                if (req.RequestUri.AbsolutePath == "/favicon.ico")
                    return Task.FromResult(OkBytes(req, quadrantPng64));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var downloader = new FaviconDownloader(config);

            var miss1 = await downloader.DownloadAsync("https://ttl-test.example/a");
            var miss2 = await downloader.DownloadAsync("https://ttl-test.example/b");
            Assert.AreEqual(FaviconStatus.NotFound, miss1.Status);
            Assert.AreEqual(FaviconStatus.NotFound, miss2.Status);
            Assert.IsTrue(miss2.DiagnosticsSummary.Contains("negative-cache-hit"));

            // Backdate ExpiresAtUtc on the negative cache entry to simulate TTL expiry.
            var negCacheField = typeof(FaviconDownloader).GetField("NegativeDownloadCache",
                BindingFlags.Static | BindingFlags.NonPublic);
            var negCache = (System.Collections.IDictionary)negCacheField.GetValue(null);
            foreach (object entry in negCache.Values)
            {
                entry.GetType().GetProperty("ExpiresAtUtc").SetValue(entry, DateTime.UtcNow.AddSeconds(-1));
            }

            var afterExpiry = await downloader.DownloadAsync("https://ttl-test.example/c");
            Assert.AreEqual(FaviconStatus.Success, afterExpiry.Status,
                "Expired negative cache entries must be evicted and re-fetched.");
            Assert.IsFalse(afterExpiry.DiagnosticsSummary.Contains("negative-cache-hit"));
        }

        private sealed class ResettingStream : Stream
        {
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position
            {
                get { throw new NotSupportedException(); }
                set { throw new NotSupportedException(); }
            }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) { throw new IOException("Simulated connection reset mid-body"); }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return Task.FromException<int>(new IOException("Simulated connection reset mid-body"));
            }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        [TestMethod]
        public async Task DirectSite_RootRedirectsToDeadHost_StillProbesOriginFavicon()
        {
            var handler = new CountingHandler((req, ct) =>
            {
                string host = req.RequestUri.Host;
                if (host.Equals("retired-sso.example", StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("Dead redirect target");

                if (host.Equals("redirect-root.example", StringComparison.OrdinalIgnoreCase))
                {
                    if (req.RequestUri.AbsolutePath == "/")
                    {
                        var redirect = new HttpResponseMessage(HttpStatusCode.Found)
                        {
                            RequestMessage = req,
                            Content = new ByteArrayContent(new byte[] { 32 })
                        };
                        redirect.Headers.Location = new Uri("https://retired-sso.example/login");
                        return Task.FromResult(redirect);
                    }
                    if (req.RequestUri.AbsolutePath == "/favicon.ico")
                        return Task.FromResult(OkBytes(req, quadrantPng64));
                }
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var result = await new FaviconDownloader(config).DownloadAsync("https://redirect-root.example/");

            Assert.AreEqual(FaviconStatus.Success, result.Status,
                "Reachable origin whose root redirects to a dead host must still probe /favicon.ico.");
            Assert.IsTrue(handler.UrlCounts.ContainsKey("https://redirect-root.example/favicon.ico"));
        }

        [TestMethod]
        public async Task DirectSite_RootBodyResetAfter200_StillProbesOriginFavicon()
        {
            var handler = new CountingHandler((req, ct) =>
            {
                if (req.RequestUri.AbsolutePath == "/")
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = req,
                        Content = new StreamContent(new ResettingStream())
                    };
                    resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/html");
                    return Task.FromResult(resp);
                }
                if (req.RequestUri.AbsolutePath == "/favicon.ico")
                    return Task.FromResult(OkBytes(req, quadrantPng64));
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var result = await new FaviconDownloader(config).DownloadAsync("https://body-reset.example/");

            Assert.AreEqual(FaviconStatus.Success, result.Status,
                "Reachable origin that returned 200 and reset mid-body must still probe /favicon.ico.");
            Assert.IsTrue(handler.UrlCounts.ContainsKey("https://body-reset.example/favicon.ico"));
        }

        [TestMethod]
        public async Task ThirdPartyProvider_Repeated503_NotCachedAsDefinitiveMiss()
        {
            int googleCalls = 0;
            var handler = new CountingHandler((req, ct) =>
            {
                if (req.RequestUri.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase))
                {
                    int n = Interlocked.Increment(ref googleCalls);
                    if (n <= 2)
                        return Task.FromResult(Status(req, HttpStatusCode.ServiceUnavailable));
                    return Task.FromResult(OkBytes(req, quadrantPng192));
                }
                return Task.FromResult(Status(req, HttpStatusCode.NotFound));
            });

            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "everyday" };
            var downloader = new FaviconDownloader(config);

            var first = await downloader.DownloadAsync("http://flaky-503.example/a");
            Assert.AreEqual(FaviconStatus.NotFound, first.Status);

            // Second request on the same host (https://) must retry Google rather than
            // hitting a cached empty miss from the transient 503 outage.
            var second = await downloader.DownloadAsync("https://flaky-503.example/b");
            Assert.AreEqual(FaviconStatus.Success, second.Status,
                "Transient repeated 503 must not be cached as a definitive provider miss.");
            Assert.IsTrue(googleCalls >= 3);
        }

        [TestMethod]
        public async Task RealSocket_Stalled404And302Bodies_DoNotHangDrainOrBlockCancel()
        {
            // Real loopback TCP listener: sends HTTP 404 or 302 with Content-Length: 50
            // and never sends the body bytes, reproducing .NET Framework's stream ReadAsync
            // ignoring CancellationToken unless response.Dispose() is registered.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var heldSockets = new ConcurrentBag<TcpClient>();
            using (var serverCts = new CancellationTokenSource())
            {
                Task acceptLoop = Task.Run(async () =>
                {
                    while (!serverCts.IsCancellationRequested)
                    {
                        TcpClient client;
                        try
                        {
                            client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException) { break; }

                        heldSockets.Add(client);
                        var unused = Task.Run(async () =>
                        {
                            try
                            {
                                var stream = client.GetStream();
                                var buf = new byte[4096];
                                int read = await stream.ReadAsync(buf, 0, buf.Length, serverCts.Token).ConfigureAwait(false);
                                string reqText = Encoding.ASCII.GetString(buf, 0, Math.Max(0, read));
                                string responseHeaders = reqText.StartsWith("GET /redirect", StringComparison.Ordinal)
                                    ? "HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:" + port + "/stalled404\r\nContent-Length: 50\r\nConnection: keep-alive\r\n\r\n"
                                    : "HTTP/1.1 404 Not Found\r\nContent-Length: 50\r\nConnection: keep-alive\r\n\r\n";
                                byte[] headerBytes = Encoding.ASCII.GetBytes(responseHeaders);
                                await stream.WriteAsync(headerBytes, 0, headerBytes.Length, serverCts.Token).ConfigureAwait(false);
                                await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                // Intentionally keep the socket open and send 0 of the 50 body bytes.
                                await Task.Delay(Timeout.Infinite, serverCts.Token).ConfigureAwait(false);
                            }
                            catch (Exception) { }
                        });
                    }
                });

                try
                {
                    SharedHttp.ResetClientForTests();

                    // 1. Stalled 404 body: drain must abort via response.Dispose() in ~250ms.
                    var sw404 = Stopwatch.StartNew();
                    using (var resp = await SharedHttp.SendFollowingRedirectsAsync(
                        "http://127.0.0.1:" + port + "/stalled404", null, _ => true, "Test", CancellationToken.None))
                    {
                        Assert.IsNotNull(resp);
                        Assert.AreEqual(HttpStatusCode.NotFound, resp.StatusCode);
                        await SharedHttp.DrainSmallBodyForKeepAliveAsync(resp, CancellationToken.None);
                    }
                    sw404.Stop();
                    Assert.IsTrue(sw404.ElapsedMilliseconds < 3000,
                        "Stalled 404 drain must abort promptly, took " + sw404.ElapsedMilliseconds + "ms");

                    // 2. Stalled 302 redirect body with an active 100ms cancellation token:
                    // exercises immediate cancellation during the stalled body drain.
                    var sw302 = Stopwatch.StartNew();
                    using (var cancelCts = new CancellationTokenSource(100))
                    {
                        try
                        {
                            using (var resp = await SharedHttp.SendFollowingRedirectsAsync(
                                "http://127.0.0.1:" + port + "/redirect", null, _ => true, "Test", cancelCts.Token))
                            {
                                if (resp != null)
                                    await SharedHttp.DrainSmallBodyForKeepAliveAsync(resp, cancelCts.Token);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected when cancellation fires during redirect/follow-up send.
                        }
                    }
                    sw302.Stop();
                    Assert.IsTrue(sw302.ElapsedMilliseconds < 2000,
                        "Stalled 302 redirect drain must honor 100ms cancellation promptly, took " + sw302.ElapsedMilliseconds + "ms");
                }
                finally
                {
                    serverCts.Cancel();
                    listener.Stop();
                    TcpClient s;
                    while (heldSockets.TryTake(out s))
                    {
                        try { s.Close(); } catch (Exception) { }
                    }
                }
            }
        }

        [TestMethod]
        public async Task RealSocket_RootResetBeforeHeadersOrMalformedHeader_StillProbesFavicon()
        {
            await AssertReachableOriginProbesFaviconAfterRootFailureAsync(true);
            await AssertReachableOriginProbesFaviconAfterRootFailureAsync(false);
        }

        private static async Task AssertReachableOriginProbesFaviconAfterRootFailureAsync(bool sendMalformedHeader)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using (var serverCts = new CancellationTokenSource())
            {
                Task acceptLoop = Task.Run(async () =>
                {
                    while (!serverCts.IsCancellationRequested)
                    {
                        TcpClient client;
                        try
                        {
                            client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException) { break; }

                        var unused = Task.Run(async () =>
                        {
                            try
                            {
                                using (client)
                                {
                                    var stream = client.GetStream();
                                    var buf = new byte[4096];
                                    int read = await stream.ReadAsync(buf, 0, buf.Length, serverCts.Token).ConfigureAwait(false);
                                    string reqText = Encoding.ASCII.GetString(buf, 0, Math.Max(0, read));
                                    if (reqText.StartsWith("GET /favicon.ico ", StringComparison.Ordinal))
                                    {
                                        string okHeaders = "HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: " +
                                            quadrantPng64.Length + "\r\nConnection: close\r\n\r\n";
                                        byte[] hb = Encoding.ASCII.GetBytes(okHeaders);
                                        await stream.WriteAsync(hb, 0, hb.Length, serverCts.Token).ConfigureAwait(false);
                                        await stream.WriteAsync(quadrantPng64, 0, quadrantPng64.Length, serverCts.Token).ConfigureAwait(false);
                                        await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                    }
                                    else if (reqText.StartsWith("GET / ", StringComparison.Ordinal))
                                    {
                                        if (sendMalformedHeader)
                                        {
                                            byte[] bad = Encoding.ASCII.GetBytes("NOT_VALID_HTTP_RESPONSE\r\n\r\n");
                                            await stream.WriteAsync(bad, 0, bad.Length, serverCts.Token).ConfigureAwait(false);
                                            await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                        }
                                        // Otherwise close immediately without sending any headers (reset/EOF before headers).
                                    }
                                    else
                                    {
                                        byte[] nf = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                        await stream.WriteAsync(nf, 0, nf.Length, serverCts.Token).ConfigureAwait(false);
                                        await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                    }
                                }
                            }
                            catch (Exception) { }
                        });
                    }
                });

                try
                {
                    SharedHttp.ResetClientForTests();
                    FaviconDownloader.ClearCache();
                    var config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
                    var result = await new FaviconDownloader(config)
                        .DownloadAsync("http://127.0.0.1:" + port + "/");

                    Assert.AreEqual(FaviconStatus.Success, result.Status,
                        (sendMalformedHeader ? "Malformed root header" : "Connection reset before headers") +
                        " must not skip /favicon.ico probing on a reachable origin.");
                }
                finally
                {
                    serverCts.Cancel();
                    listener.Stop();
                }
            }
        }
    }
}
