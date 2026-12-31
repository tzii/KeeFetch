using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using KeeFetch.Batch;
using KeeFetch.FetchProfiles;
using KeeFetch.IconSelection;
using KeePass.App.Configuration;
using KeePassLib;
using KeePassLib.Interfaces;
using KeePassLib.Keys;
using KeePassLib.Security;
using KeePassLib.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KeeFetch.Tests
{
    [TestClass, DoNotParallelize]
    public class StrictSameOriginTests
    {
        private static readonly byte[] Png = MakeIcon();
        private Configuration config;

        [TestInitialize]
        public void SetUp()
        {
            FaviconDownloader.ClearCache();
            SharedHttp.ResetClientForTests();
            config = new Configuration(new AceCustomConfig()) { StrictSameOrigin = true };
        }

        [TestCleanup]
        public void CleanUp()
        {
            SharedHttp.ResetClientForTests();
            FaviconDownloader.ClearCache();
        }

        [TestMethod]
        public void EffectivePolicyOverridesResolversAndPreservesLegacyFingerprints()
        {
            var store = new AceCustomConfig();
            var saved = new Configuration(store) { FetchProfileId = "privacy" };
            Assert.IsFalse(saved.StrictSameOrigin);
            var privacy = FetchExecutionPolicy.Resolve(saved);
            Assert.AreEqual(FetchExecutionPolicy.FromProfile(
                FetchProfileCatalog.GetRequiredProfile("privacy")).Fingerprint(), privacy.Fingerprint());
            saved.StrictSameOrigin = true;
            var strict = FetchExecutionPolicy.Resolve(new Configuration(store));
            Assert.IsTrue(strict.StrictSameOrigin);
            Assert.AreNotEqual(privacy.Fingerprint(), strict.Fingerprint());

            saved.FetchProfileId = "custom";
            saved.UseThirdPartyFallbacks = saved.AllowSyntheticFallbacks = true;
            saved.SetProviderEnabled("Direct Site", false);
            var custom = FetchExecutionPolicy.Resolve(saved);
            Assert.AreEqual(strict.Fingerprint(), custom.Fingerprint());
            CollectionAssert.AreEqual(new[] { "direct-site" }, custom.ProviderIds.ToArray());
            Assert.IsFalse(custom.AllowAndroidStoreLookup);
            Assert.IsFalse(custom.AllowSyntheticFallbacks);
        }

        [TestMethod]
        public void SettingsCanPauseAndRestoreTheSavedProfileWithoutChangingTitlePreferences()
        {
            var store = new AceCustomConfig();
            var saved = new Configuration(store) { FetchProfileId = "everyday", UseTitleField = true };
            using (var form = new SettingsForm(saved))
            {
                form.Opacity = 0;
                form.Show();
                var strict = (CheckBox)form.Controls.Find("chkStrictSameOrigin", true).Single();
                var profile = (ComboBox)form.Controls.Find("cmbProfile", true).Single();
                var title = (CheckBox)form.Controls.Find("chkUseTitleField", true).Single();
                Assert.IsFalse(strict.Checked);
                strict.Checked = true;
                Assert.IsFalse(profile.Enabled);
                Assert.IsFalse(title.Enabled);
                Assert.IsFalse(saved.StrictSameOrigin);
                StringAssert.Contains(form.Controls.Find("lblRecommended", true).Single().Text, "scheme, host and port");
                ((Button)form.AcceptButton).PerformClick();
            }

            var reopened = new Configuration(store);
            Assert.IsTrue(reopened.StrictSameOrigin);
            Assert.IsTrue(reopened.UseTitleField);
            Assert.AreEqual("everyday", reopened.FetchProfileId);
            string confirmation;
            Assert.IsTrue(KeeFetchExt.TryBuildBulkConfirmation(reopened,
                new[] { new PwEntry(true, true) }, false, "in this group", out confirmation));
            StringAssert.Contains(confirmation, "Strict same-origin");
            Assert.IsFalse(confirmation.Contains("Google"));

            using (var form = new SettingsForm(reopened))
            {
                form.Opacity = 0;
                form.Show();
                var strict = (CheckBox)form.Controls.Find("chkStrictSameOrigin", true).Single();
                Assert.IsTrue(strict.Checked);
                strict.Checked = false;
                Assert.IsTrue(form.Controls.Find("chkUseTitleField", true).Single().Enabled);
                ((Button)form.AcceptButton).PerformClick();
            }
            Assert.IsFalse(reopened.StrictSameOrigin);
            Assert.IsTrue(FetchExecutionPolicy.Resolve(reopened).ProviderIds.Count > 1);
        }

        [TestMethod]
        [DataRow("https://INTERNAL.example:443/a", true)]
        [DataRow("https://internal.example/b?query=value", true)]
        [DataRow("http://internal.example:443/logo", false)]
        [DataRow("https://internal.example:8443/logo", false)]
        [DataRow("https://internal.example.other/logo", false)]
        [DataRow("https://internal.example@other.example/logo", false)]
        [DataRow("https://cdn.internal.example/logo", false)]
        [DataRow("file:///C:/icon.png", false)]
        public void OriginUsesSchemeExactHostAndEffectivePort(string address, bool allowed)
        {
            var policy = new SameOriginPolicy(new Uri("https://internal.example/login"));
            Assert.AreEqual(allowed, policy.Allows(new Uri(address)));
            Assert.AreEqual(!allowed, policy.Blocked);
        }

        [TestMethod]
        public async Task InitialDestinationIsCheckedBeforeOpeningASocket()
        {
            using (var other = new Site(path => ImageReply()))
            {
                var policy = new SameOriginPolicy(new Uri("https://internal.example"));
                using (var response = await SharedHttp.SendFollowingRedirectsAsync(other.Origin,
                    null, policy.Allows, "Direct Site", CancellationToken.None))
                    Assert.IsNull(response);
                Assert.IsTrue(policy.Blocked);
                Assert.AreEqual(0, other.Connections);
            }
        }

        [TestMethod]
        [DataRow("page")]
        [DataRow("icon")]
        [DataRow("manifest")]
        [DataRow("manifest icon")]
        [DataRow("fallback")]
        public async Task MultiHopRedirectsStopAtTheBoundary(string stage)
        {
            using (var other = new Site(path => ImageReply()))
            using (var site = new Site(path =>
            {
                if (path == "/")
                {
                    if (stage == "page") return Redirect("/next");
                    if (stage == "icon") return Text("<link rel='icon' href='/next'>");
                    if (stage == "manifest") return Text("<link rel='manifest' href='/next'>");
                    if (stage == "manifest icon") return Text("<link rel='manifest' href='/manifest'>");
                    return Text("<head></head>");
                }
                if (path == "/manifest") return Manifest("/next");
                if (stage == "fallback" && path == "/favicon.ico") return Redirect("/next");
                if (path == "/next") return Redirect(other.Origin + "/forbidden", 308);
                return null;
            }))
            {
                var result = await new FaviconDownloader(config).DownloadAsync(site.Origin + "/entry");
                Assert.IsTrue(site.Paths.Contains("/next"), stage);
                Assert.AreEqual(0, other.Connections, stage);
                Assert.AreEqual(FaviconStatus.BlockedByPolicy, result.Status, stage);
                StringAssert.Contains(result.DiagnosticsSummary, "blocked by policy");
                StringAssert.Contains(FaviconDiagnostics.BuildCsvRow("#1", site.Origin, result), "blocked-by-policy");
            }
        }

        [TestMethod]
        public async Task CrossPortDiscoveryCannotCrowdOutLocalManifestAndRedirectedRelativeIcon()
        {
            using (var other = new Site(path => ImageReply()))
            using (var site = new Site(path =>
            {
                switch (path)
                {
                    case "/":
                        return Redirect("/app/home");
                    case "/app/home":
                        var links = string.Concat(Enumerable.Range(0, 15).Select(n =>
                            "<link rel='icon' sizes='256x256' href='" + other.Origin + "/" + n + ".png'>"));
                        return Text("<head>" + links +
                            "<link rel='apple-touch-icon' href='" + other.Origin + "/apple.png'>" +
                            "<meta property='og:image' content='" + other.Origin + "/og.png'>" +
                            "<link rel='manifest' href='" + other.Origin + "/one'>" +
                            "<link rel='manifest' href='" + other.Origin + "/two'>" +
                            "<link rel='manifest' href='local.webmanifest'></head>");
                    case "/app/local.webmanifest": return Redirect("/pwa/manifest.json", 307);
                    case "/pwa/manifest.json":
                        return Text("{\"icons\":[{\"src\":\"" + other.Origin +
                            "/manifest.png\"},{\"src\":\"icons/app.png\"}]}", "application/manifest+json");
                    case "/pwa/icons/app.png": return Redirect("/final.png");
                    case "/final.png": return ImageReply();
                    default: return null;
                }
            }))
            {
                var result = await new FaviconDownloader(config).DownloadAsync(site.Origin);
                Assert.AreEqual(0, other.Connections);
                Assert.IsTrue(site.Paths.Contains("/app/local.webmanifest"));
                Assert.IsTrue(site.Paths.Contains("/pwa/icons/app.png"));
                Assert.IsTrue(site.Paths.Contains("/final.png"));
                Assert.AreEqual(FaviconStatus.Success, result.Status);
                Assert.AreEqual("Direct Site", result.Provider);
                StringAssert.Contains(result.DiagnosticsSummary, "blocked by policy");
            }
        }

        [TestMethod]
        public async Task CrossPortBaseAndCachedPrivacyIconCannotEscapeTheStrictBoundary()
        {
            using (var other = new Site(path => ImageReply()))
            using (var site = new Site(path => path == "/" ? Text(
                "<base href='" + other.Origin + "/assets/'><link rel='icon' href='logo.png'>") : null))
            {
                // A positive control proves that the second listener is reachable
                // and that Privacy still accepts site-linked cross-port resources.
                var normal = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
                var allowed = await new FaviconDownloader(normal).DownloadAsync(site.Origin);
                Assert.AreEqual(FaviconStatus.Success, allowed.Status);
                Assert.IsTrue(other.Paths.Contains("/assets/logo.png"));
                int previous = other.Connections;
                var strict = new FaviconDownloader(config);
                var blocked = await strict.DownloadAsync(site.Origin);
                Assert.AreEqual(FaviconStatus.BlockedByPolicy, blocked.Status);
                FaviconDownloader.CacheIcon(Util.GetNormalizedOriginKey(new Uri(site.Origin)), Png);
                Assert.AreEqual(FaviconStatus.BlockedByPolicy, (await strict.DownloadAsync(site.Origin)).Status);
                Assert.AreEqual(previous, other.Connections);
            }
        }

        [TestMethod]
        public async Task DeferredManifestIsGuardedAndSameOriginFallbackCanStillWin()
        {
            using (var other = new Site(path => ImageReply()))
            using (var site = new Site(path =>
            {
                switch (path)
                {
                    case "/":
                        return Text("<link rel='icon' sizes='256x256' href='/missing.png'>" +
                            "<link rel='manifest' href='/deferred'><link rel='manifest' href='/good'>");
                    case "/deferred": return Redirect(other.Origin + "/leak");
                    case "/good": return Manifest("app.png");
                    case "/app.png": return ImageReply();
                    default: return null;
                }
            }))
            {
                var strict = new FaviconDownloader(config);
                config.StrictSameOrigin = false; // A running batch keeps its original policy.
                var result = await strict.DownloadAsync(site.Origin);
                var paths = site.Paths.ToList();
                Assert.IsTrue(paths.IndexOf("/missing.png") >= 0);
                Assert.IsTrue(paths.IndexOf("/deferred") > paths.IndexOf("/missing.png"));
                Assert.IsTrue(paths.Contains("/app.png"));
                Assert.AreEqual(0, other.Connections);
                Assert.AreEqual(FaviconStatus.Success, result.Status);
                int count = site.Connections;
                var cached = await strict.DownloadAsync(site.Origin + "/other");
                Assert.AreEqual("Cache", cached.ProviderMetrics.Single().ProviderName);
                Assert.AreEqual(count, site.Connections);
            }
        }

        [TestMethod]
        public async Task ProtocolRelativeIconKeepsHttpAndItsOriginalPort()
        {
            Site target = null;
            using (var site = new Site(path =>
            {
                if (path == "/")
                    return Text("<link rel='icon' href='" + target.Origin.Substring("http:".Length) + "/local.png'>");
                return path == "/local.png" ? ImageReply() : null;
            }))
            {
                target = site;
                var result = await new FaviconDownloader(config).DownloadAsync(site.Origin);
                Assert.IsTrue(site.Paths.Contains("/local.png"));
                Assert.AreEqual(FaviconStatus.Success, result.Status);
            }
        }

        [TestMethod]
        public async Task ExternalSignInRedirectDoesNotPreventUsingTheOriginalSitesFavicon()
        {
            using (var other = new Site(path => ImageReply()))
            using (var site = new Site(path =>
                path == "/" ? Redirect(other.Origin + "/sign-in") :
                path == "/favicon.ico" ? ImageReply() : null))
            {
                var result = await new FaviconDownloader(config).DownloadAsync(site.Origin);
                Assert.AreEqual(0, other.Connections);
                Assert.IsTrue(site.Paths.Contains("/favicon.ico"));
                Assert.AreEqual(FaviconStatus.Success, result.Status);
                StringAssert.Contains(result.DiagnosticsSummary, "blocked by policy");
            }
        }

        [TestMethod]
        public async Task TitleAndroidAndResolverFallbacksStayOfflineEvenForPublicNames()
        {
            var handler = new RecordingHandler();
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            config.UseTitleField = true;
            config.FetchProfileId = "everyday";
            var db = new PwDatabase();
            db.New(new IOConnectionInfo(), new CompositeKey());
            var entries = new[] { "", "androidapp://com.google.android.dialer", "https://portal.example",
                "https://portal.example/duplicate" }.Select(url =>
            {
                var entry = new PwEntry(true, true);
                entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, "google.com"));
                entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, url));
                db.RootGroup.AddEntry(entry, true);
                return entry;
            }).ToArray();
            var dialog = new FaviconDialog(null, config, entries, false);
            var results = await dialog.RunBatchAsync(() => db, () => new Progress(),
                rows => throw new AssertFailedException("No proposals expected."));
            Assert.AreEqual("Strict same-origin", ProfilePresentation.DisplayName(results.ProfileId));
            Assert.AreEqual(4, results.SkippedCount);
            Assert.AreEqual(0, results.RetryEntries.Count);
            Assert.IsFalse(results.Changes.HasChanges);
            foreach (var outcome in results.Outcomes)
                StringAssert.Contains(CompletionForm.DescribeDetails(outcome), "blocked by policy");
            Assert.IsTrue(handler.Requests.Any(uri => uri.AbsolutePath == "/favicon.ico"));
            Assert.IsTrue(handler.Requests.All(uri => uri.Scheme == "https" &&
                uri.Host == "portal.example" && uri.Port == 443));
        }

        [TestMethod]
        public async Task StrictAndPrivacyCannotShareInFlightRequestsOrNegativeCacheEntries()
        {
            var handler = new RecordingHandler { HoldFirst = true };
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            const string address = "https://portal.example";
            var privacy = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy" };
            var waiting = new FaviconDownloader(privacy).DownloadAsync(address);
            var strict = new FaviconDownloader(config);
            try
            {
                Assert.AreSame(handler.Started.Task, await Task.WhenAny(handler.Started.Task, Task.Delay(5000)));
                var lookup = strict.DownloadAsync(address);
                Assert.AreSame(lookup, await Task.WhenAny(lookup, Task.Delay(5000)));
                Assert.AreEqual(FaviconStatus.BlockedByPolicy, (await lookup).Status);
            }
            finally
            {
                handler.Release.TrySetResult(true);
            }
            Assert.AreEqual(FaviconStatus.NotFound, (await waiting).Status);
            int before = handler.Requests.Count;
            Assert.AreEqual(FaviconStatus.BlockedByPolicy, (await strict.DownloadAsync(address)).Status);
            Assert.IsTrue(handler.Requests.Count > before);
        }

        [TestMethod]
        [DataRow("http://[fe80::1%12]/")]
        [DataRow("http://[fe80::1%2512]/")]
        [DataRow("http://[fe80::1%eth0]/")]
        public async Task ScopedIpv6CannotReuseAnUnscopedPositiveCacheEntry(string scoped)
        {
            var handler = new IconHandler();
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var downloader = new FaviconDownloader(config);
            var unscoped = await downloader.DownloadAsync("http://[fe80::1]/");
            Assert.AreEqual(FaviconStatus.Success, unscoped.Status);
            int before = handler.Requests.Count;
            var result = await downloader.DownloadAsync(scoped);
            Assert.AreEqual(FaviconStatus.BlockedByPolicy, result.Status);
            StringAssert.Contains(result.DiagnosticsSummary, "IPv6");
            Assert.IsNull(result.IconData);
            Assert.AreEqual(before, handler.Requests.Count);
            Assert.IsNull(Util.GetNormalizedOriginKey(scoped, true));
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ScopedIpv6IsSkippedBeforeGroupingRegardlessOfEntryOrder(bool scopedFirst)
        {
            var handler = new IconHandler();
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var db = new PwDatabase();
            db.New(new IOConnectionInfo(), new CompositeKey());
            var entries = new[] { "http://[fe80::1]/", "http://[fe80::1%12]/" }.Select(url =>
            {
                var entry = new PwEntry(true, true);
                entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, url));
                db.RootGroup.AddEntry(entry, true);
                return entry;
            }).ToArray();
            if (scopedFirst) Array.Reverse(entries);
            var dialog = new FaviconDialog(null, config, entries, false);
            var results = await dialog.RunBatchAsync(() => db, () => new Progress(), rows => false);
            var scoped = results.Outcomes[scopedFirst ? 0 : 1];
            Assert.AreEqual(BatchEntryStatus.Skipped, scoped.Status);
            StringAssert.Contains(scoped.Diagnostic, "IPv6");
            Assert.AreEqual(0u, scoped.Entry.History.UCount);
            Assert.AreEqual(1, results.UpdatedCount);
            Assert.AreEqual(1, handler.Requests.Count(uri => uri.AbsolutePath == "/"));
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ScopedIpv6NeverStartsARequestButEscapedPathsAreAllowed(bool strict)
        {
            config.StrictSameOrigin = strict;
            config.FetchProfileId = "privacy";
            var handler = new IconHandler();
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            var downloader = new FaviconDownloader(config);
            var blocked = await downloader.DownloadAsync("http://[fe80::1%12]:8080/");
            Assert.AreEqual(FaviconStatus.BlockedByPolicy, blocked.Status);
            Assert.AreEqual(0, handler.Requests.Count);
            var allowed = await downloader.DownloadAsync("http://[fe80::1]:8080/a%20b");
            Assert.AreEqual(FaviconStatus.Success, allowed.Status);
            Assert.IsTrue(handler.Requests.Any(uri => uri.Port == 8080));
        }

        [TestMethod]
        public async Task PrivacyRefusesInitialPrivateIconAndManifestFromAPublicSite()
        {
            var handler = new IconHandler
            {
                Html = "<link rel='icon' href='http://127.0.0.1:8080/private.png'>" +
                    "<link rel='manifest' href='http://192.168.10.12/private.json'>"
            };
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            config.StrictSameOrigin = false;
            config.FetchProfileId = "privacy";
            var result = await new FaviconDownloader(config).DownloadAsync("https://public.example/");
            Assert.AreEqual(FaviconStatus.Success, result.Status);
            Assert.IsTrue(handler.Requests.Any(uri => uri.AbsolutePath == "/favicon.ico"));
            Assert.IsTrue(handler.Requests.All(uri => uri.Host == "public.example"),
                string.Join(", ", handler.Requests.Select(uri => uri.AbsoluteUri)));
        }

        private sealed class IconHandler : HttpMessageHandler
        {
            internal readonly ConcurrentQueue<Uri> Requests = new ConcurrentQueue<Uri>();
            internal string Html = "<html></html>";

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken token)
            {
                Requests.Enqueue(request.RequestUri);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
                if (request.RequestUri.AbsolutePath == "/")
                    response.Content = new StringContent(Html, Encoding.UTF8, "text/html");
                else if (request.RequestUri.AbsolutePath == "/favicon.ico")
                {
                    response.Content = new ByteArrayContent(Png);
                    response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                }
                else
                {
                    response.StatusCode = HttpStatusCode.NotFound;
                    response.Content = new ByteArrayContent(new byte[0]);
                }
                return Task.FromResult(response);
            }
        }

        private sealed class Progress : IStatusLogger
        {
            public void StartLogging(string operation, bool writeOperation) { }
            public void EndLogging() { }
            public bool ContinueWork() => true;
            public bool SetProgress(uint percent) => true;
            public bool SetText(string text, LogStatusType type) => true;
        }

        private sealed class RecordingHandler : HttpMessageHandler
        {
            internal readonly ConcurrentQueue<Uri> Requests = new ConcurrentQueue<Uri>();
            internal readonly TaskCompletionSource<bool> Started =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<bool> Release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool HoldFirst;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken token)
            {
                Requests.Enqueue(request.RequestUri);
                if (HoldFirst && Started.TrySetResult(true)) await Release.Task.ConfigureAwait(false);
                var response = new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
                if (request.RequestUri.AbsolutePath == "/")
                {
                    response.StatusCode = HttpStatusCode.OK;
                    response.Content = new StringContent("<link rel='icon' href='http://portal.example:443/a'>" +
                        "<link rel='icon' href='https://cdn.example/a'><link rel='manifest' href='//elsewhere.example/x'>");
                }
                else response.Content = new ByteArrayContent(new byte[0]);
                return response;
            }
        }

        private static byte[] MakeIcon()
        {
            using (var icon = new Bitmap(64, 64))
            using (var graphics = Graphics.FromImage(icon))
            using (var bytes = new MemoryStream())
            {
                graphics.Clear(Color.Navy);
                graphics.FillEllipse(Brushes.Gold, 4, 4, 56, 56);
                icon.Save(bytes, ImageFormat.Png);
                return bytes.ToArray();
            }
        }

        private static byte[] Manifest(string path) =>
            Text("{\"icons\":[{\"src\":\"" + path + "\"}]}", "application/manifest+json");

        private static byte[] Text(string text, string type = "text/html") =>
            Reply("200 OK", "Content-Type: " + type, Encoding.UTF8.GetBytes(text));

        private static byte[] ImageReply() => Reply("200 OK", "Content-Type: image/png", Png);

        private static byte[] Redirect(string location, int code = 302) =>
            Reply(code + " Redirect", "Location: " + location, new byte[0]);

        private static byte[] Reply(string status, string header, byte[] body)
        {
            var headers = "HTTP/1.1 " + status + "\r\n" + header +
                "\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n";
            return Encoding.ASCII.GetBytes(headers).Concat(body).ToArray();
        }

        // Real sockets on ephemeral ports, including redirects handled by the production client.
        private sealed class Site : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly Task serving;
            private int connections;
            private volatile bool stopping;
            internal readonly ConcurrentQueue<string> Paths = new ConcurrentQueue<string>();
            internal int Connections => Volatile.Read(ref connections);
            internal string Origin { get; }

            internal Site(Func<string, byte[]> route)
            {
                listener.Start();
                Origin = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                serving = Serve(route);
            }

            private async Task Serve(Func<string, byte[]> route)
            {
                try
                {
                    while (!stopping)
                    {
                        using (var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false))
                        using (var stream = client.GetStream())
                        using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                        {
                            Interlocked.Increment(ref connections);
                            var line = await reader.ReadLineAsync().ConfigureAwait(false);
                            if (string.IsNullOrEmpty(line)) continue;
                            string path = line.Split(' ')[1];
                            Paths.Enqueue(path);
                            while (!string.IsNullOrEmpty(await reader.ReadLineAsync().ConfigureAwait(false))) { }
                            var response = route(path) ?? Reply("404 Not Found", "Content-Type: text/plain", new byte[0]);
                            await stream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
                        }
                    }
                }
                catch (ObjectDisposedException) when (stopping) { }
                catch (SocketException) when (stopping) { }
            }

            public void Dispose()
            {
                stopping = true;
                listener.Stop();
                serving.GetAwaiter().GetResult();
            }
        }
    }
}
