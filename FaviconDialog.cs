using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using KeeFetch.Batch;
using KeeFetch.FetchProfiles;
using KeePass.Plugins;
using KeePassLib;
using KeePassLib.Interfaces;
using KeeFetch.IconSelection;

namespace KeeFetch
{
    /// <summary>
    /// Manages concurrent favicon downloads with progress reporting and cancellation support.
    /// Network work runs off the UI thread; KeePass DB mutations are applied in small UI batches.
    /// </summary>
    internal sealed class FaviconDialog
    {
        private readonly IPluginHost host;
        private readonly Configuration config;
        private readonly PwEntry[] entries;
        private readonly FaviconDownloader downloader;
        private readonly string profileId;
        private readonly bool skipExistingCustomIcons;
        private readonly ConcurrentQueue<PendingIconUpdate> pendingIconUpdates =
            new ConcurrentQueue<PendingIconUpdate>();
        private IStatusLogger logger;
        private CancellationTokenSource cts;

        private int totalCount;
        private int successCount;
        private int skippedCount;
        private int notFoundCount;
        private int errorCount;
        private int invalidInputCount;
        private int pendingIconUpdateCount;
        private bool dbModified;
        private BatchEntryOutcome[] outcomes;
        private string lastProgressText;
        private RunChangeSet changeSet;
        private PwDatabase runDatabase;
        private PwGroup runRoot;
        private Func<PwDatabase> activeDatabase;
        private IconReview snapshots;
        private bool reviewFirst;
        private bool reviewLimitExceeded;

        // Indexed by entry position so the report keeps the run's order even
        // though entries finish concurrently; each slot has a single writer.
        private string[] diagnosticsLogByEntry;
        private string[] diagnosticsCsvByEntry;
        private readonly List<string> errorLog = new List<string>();
        private readonly object errorLogLock = new object();

        // Concurrency limit to avoid ThreadPool starvation and excessive network load.
        private const int MaxConcurrency = 8;
        private const int UiPollDelayMs = 100;
        private const int UiApplyBatchSize = 12;

        // Cached reflection metadata for optional KeePass 2.48+ PwCustomIcon properties.
        private static readonly PropertyInfo CustomIconNameProperty =
            typeof(PwCustomIcon).GetProperty("Name");
        internal static string ReadIconName(PwCustomIcon icon)
        {
            return CustomIconNameProperty == null ? null : (string)CustomIconNameProperty.GetValue(icon);
        }

        private static readonly PropertyInfo CustomIconModifiedProperty =
            typeof(PwCustomIcon).GetProperty("LastModificationTime");

        // Run-scoped O(1) lookup of existing database custom icon UUIDs.
        private List<PwCustomIcon> knownIconList;
        private List<PwCustomIcon>.Enumerator iconListVersion;
        private Dictionary<PwUuid, PwCustomIcon> knownIcons;

        public FaviconDialog(IPluginHost host, Configuration config, PwEntry[] entries)
            : this(host, config, entries, config != null && config.SkipExistingIcons)
        {
        }

        /// <param name="skipExistingCustomIcons">
        /// True to leave entries that already have a custom icon unchanged. Entries the
        /// user selected explicitly are always fetched; group and database runs follow
        /// the "skip existing icons" setting.
        /// </param>
        public FaviconDialog(IPluginHost host, Configuration config, PwEntry[] entries,
            bool skipExistingCustomIcons)
        {
            if (config == null)
                throw new ArgumentNullException("config");

            this.host = host;
            this.config = config;
            this.entries = entries;
            this.skipExistingCustomIcons = skipExistingCustomIcons;
            downloader = new FaviconDownloader(config);
            profileId = downloader.ResolvedPolicy.StrictSameOrigin
                ? ProfilePresentation.StrictSameOriginId : config.FetchProfileId;
        }

        /// <summary>
        /// Runs the download dialog asynchronously. Must be called from the UI thread.
        /// </summary>
        public BatchRunResult Result { get; private set; }

        public async Task<BatchRunResult> RunAsync()
        {
            try
            {
                Result = await RunBatchAsync(() => host.Database, CreateStatusDialog, ShowReview);
                return Result;
            }
            finally
            {
                // Even a failed immediate run can have applied earlier batches.
                ApplyDatabaseChanges();
            }
        }

        private IStatusLogger CreateStatusDialog()
        {
            Form statusForm;
            return KeePass.UI.StatusUtil.CreateStatusDialog(
                host.MainWindow, out statusForm,
                "KeeFetch - Downloading Favicons",
                "Downloading favicons for " + totalCount + " entries...",
                true, true);
        }

        /// <summary>Run the same download, review and write path with or without a native dialog.</summary>
        internal async Task<BatchRunResult> RunBatchAsync(Func<PwDatabase> currentDatabase,
            Func<IStatusLogger> createLogger, Func<IList<IconReview.Item>, bool> confirm)
        {
            ResetRunState();
            var runStopwatch = Stopwatch.StartNew();

            if (entries == null || entries.Length == 0)
            {
                Result = BuildBatchRunResult(
                    new PwEntry[0],
                    new BatchEntryOutcome[0],
                    false,
                    TimeSpan.Zero,
                    profileId,
                    null,
                    null);
                return Result;
            }

            activeDatabase = currentDatabase;
            runDatabase = activeDatabase();
            if (runDatabase == null || !runDatabase.IsOpen)
                throw new InvalidOperationException("The selected database is no longer open.");
            runRoot = runDatabase.RootGroup;
            reviewFirst = config.ReviewFirst;
            if (reviewFirst && entries.Length > IconReview.MaxEntries)
                throw new InvalidOperationException("Review first supports up to 5,000 entries. Select a smaller batch.");
            CaptureEntries(runDatabase);
            cts = new CancellationTokenSource();

            logger = createLogger();

            logger.StartLogging("Downloading favicons...", true);
            if (!logger.SetProgress(0) || !logger.SetText(string.Format(
                "Starting download for {0} entries...", totalCount), LogStatusType.Info))
                cts.Cancel();

            bool wasCancelled;
            try
            {
                var workTask = Task.Run(() => DoWork(cts.Token), cts.Token);

                while (!workTask.IsCompleted)
                {
                    if (!cts.IsCancellationRequested && (!IsActive() || !logger.ContinueWork()))
                    {
                        cts.Cancel();
                        logger.SetText("Cancelling...", LogStatusType.Warning);
                    }

                    if (!reviewFirst)
                        FlushPendingUpdates(UiApplyBatchSize);
                    UpdateProgressDisplay(false);

                    await Task.Delay(UiPollDelayMs);
                }

                await workTask;
                // The user can cancel between the last poll and the final request finishing.
                if (reviewFirst && (!IsActive() || !logger.ContinueWork()))
                    cts.Cancel();
            }
            catch (OperationCanceledException)
            {
                cts.Cancel();
            }
            finally
            {
                if (!reviewFirst)
                    FlushPendingUpdates(int.MaxValue);
                runStopwatch.Stop();
                UpdateProgressDisplay(true);
                FaviconDownloader.ClearCache();
                logger.EndLogging();
                wasCancelled = cts.IsCancellationRequested;
                cts.Dispose();
            }

            if (reviewFirst)
            {
                try
                {
                    if (reviewLimitExceeded)
                        throw new InvalidOperationException("Review exceeded 32 MiB of icon data. No changes were made. Select a smaller batch.");
                    if (!wasCancelled)
                        wasCancelled = !ReviewPending(confirm);
                }
                finally
                {
                    PendingIconUpdate discarded;
                    while (pendingIconUpdates.TryDequeue(out discarded))
                        Interlocked.Decrement(ref pendingIconUpdateCount);
                }
            }
            CompleteMissingOutcomes(wasCancelled);
            snapshots = null;
            return BuildBatchRunResult(entries, outcomes, wasCancelled, runStopwatch.Elapsed,
                profileId, BuildDiagnosticsReport(), changeSet);
        }

        /// <summary>Keep the root check through completion and save, after releasing the review.</summary>
        internal bool IsActive()
        {
            return runDatabase != null && runDatabase.IsOpen && runDatabase == activeDatabase() &&
                runDatabase.RootGroup == runRoot;
        }

        private bool ShowReview(IList<IconReview.Item> rows)
        {
            using (var form = new IconReviewForm(rows, runDatabase, host.MainWindow.ClientIcons, IsActive))
                return form.ShowDialog(host.MainWindow) == DialogResult.OK;
        }

        /// <summary>Nothing is dequeued for writing until an explicit, still-valid confirmation.</summary>
        private bool ReviewPending(Func<IList<IconReview.Item>, bool> confirm)
        {
            if (!IsActive())
                return false;
            IList<IconReview.Item> rows = snapshots.Prepare(pendingIconUpdates);
            if (rows.Count > 0 && !confirm(rows))
                return false;
            if (!IsActive())
                return false;
            FlushPendingUpdates(int.MaxValue);
            return true;
        }

        private void ResetRunState()
        {
            snapshots = null;
            reviewFirst = false;
            reviewLimitExceeded = false;
            totalCount = entries == null ? 0 : entries.Length;
            successCount = 0;
            skippedCount = 0;
            notFoundCount = 0;
            errorCount = 0;
            invalidInputCount = 0;
            pendingIconUpdateCount = 0;
            dbModified = false;
            outcomes = new BatchEntryOutcome[totalCount];
            lastProgressText = null;
            Result = null;

            PendingIconUpdate ignored;
            while (pendingIconUpdates.TryDequeue(out ignored))
            {
            }

            changeSet = new RunChangeSet();
            diagnosticsLogByEntry = new string[totalCount];
            diagnosticsCsvByEntry = new string[totalCount];
            knownIconList = null;
            knownIcons = null;
            lock (errorLogLock) { errorLog.Clear(); }
        }

        internal void CaptureEntries(PwDatabase db)
        {
            snapshots = new IconReview(db, entries);
        }

        internal async Task DoWork(CancellationToken token)
        {
            FaviconDownloader.SetupTls();

            if (config.AllowSelfSignedCerts)
                FaviconDownloader.SetupSelfSignedCerts(true);

            try
            {
                // Partition entries once: complete local skips/invalid inputs
                // immediately and group network entries by normalized target key
                // so duplicate domains share one concurrency slot instead of
                // blocking distinct domains behind head-of-line duplicates.
                var targetGroups = new List<TargetBatchGroup>();
                var groupLookup = new Dictionary<string, TargetBatchGroup>(StringComparer.Ordinal);

                for (int idx = 0; idx < entries.Length; idx++)
                {
                    token.ThrowIfCancellationRequested();
                    PwEntry entry = entries[idx];

                    try
                    {
                        string resolvedUrl;
                        if (!TryPrepareFetchUrl(idx, entry, out resolvedUrl))
                            continue;

                        string targetKey = BuildBatchTargetKey(resolvedUrl, idx);
                        TargetBatchGroup group;
                        if (!groupLookup.TryGetValue(targetKey, out group))
                        {
                            group = new TargetBatchGroup(resolvedUrl);
                            groupLookup[targetKey] = group;
                            targetGroups.Add(group);
                        }
                        group.Members.Add(new EntryWorkItem(idx, entry, resolvedUrl));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var captured = snapshots.Snapshot(idx);
                        string fallbackUrl = captured == null ? "?" : captured.Address;
                        AddError(idx, fallbackUrl, ex);
                        TrySetOutcome(idx, CreateOutcome(
                            idx,
                            fallbackUrl,
                            BatchEntryStatus.RecoverableError,
                            null,
                            false,
                            ex.Message));
                    }
                }

                using (var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency))
                {
                    var tasks = new List<Task>();
                    bool schedulingCancelled = false;
                    try
                    {
                        for (int groupIdx = 0; groupIdx < targetGroups.Count; groupIdx++)
                        {
                            token.ThrowIfCancellationRequested();
                            TargetBatchGroup group = targetGroups[groupIdx];

                            while (!await semaphore.WaitAsync(500, token))
                            {
                                token.ThrowIfCancellationRequested();
                            }

                            var task = Task.Run(async () =>
                            {
                                try
                                {
                                    token.ThrowIfCancellationRequested();
                                    await ProcessTargetGroupAsync(group, token);
                                }
                                catch (OperationCanceledException)
                                {
                                    foreach (EntryWorkItem item in group.Members)
                                    {
                                        TrySetOutcome(item.EntryIndex, CreateOutcome(
                                            item.EntryIndex,
                                            null,
                                            BatchEntryStatus.Cancelled,
                                            null,
                                            false,
                                            "Cancelled while processing."));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    foreach (EntryWorkItem item in group.Members)
                                    {
                                        string url = item.ResolvedUrl;
                                        AddError(item.EntryIndex, url, ex);
                                        TrySetOutcome(item.EntryIndex, CreateOutcome(
                                            item.EntryIndex,
                                            url,
                                            BatchEntryStatus.RecoverableError,
                                            null,
                                            false,
                                            ex.Message));
                                    }
                                }
                                finally
                                {
                                    semaphore.Release();
                                }
                            });

                            tasks.Add(task);

                            if (tasks.Count >= MaxConcurrency * 2)
                            {
                                Task completed = await Task.WhenAny(tasks);
                                tasks.Remove(completed);
                                await completed;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        schedulingCancelled = true;
                    }

                    await Task.WhenAll(tasks);
                    if (schedulingCancelled)
                        token.ThrowIfCancellationRequested();
                }

                token.ThrowIfCancellationRequested();
            }
            finally
            {
                if (config.AllowSelfSignedCerts)
                    FaviconDownloader.SetupSelfSignedCerts(false);
            }
        }

        private bool TryPrepareFetchUrl(int entryIndex, PwEntry entry, out string url)
        {
            url = null;
            if (entry == null)
            {
                TrySetOutcome(entryIndex, CreateOutcome(
                    entryIndex,
                    null,
                    BatchEntryStatus.InvalidInput,
                    null,
                    false,
                    "Entry is null."));
                return false;
            }

            var snapshot = snapshots.Snapshot(entryIndex);
            if (snapshot == null)
            {
                TrySetOutcome(entryIndex, CreateOutcome(entryIndex, null, BatchEntryStatus.Skipped,
                    null, false, "Entry is outside the selected database."));
                return false;
            }
            if (skipExistingCustomIcons && snapshot.HasCustomIcon)
            {
                TrySetOutcome(entryIndex, CreateOutcome(
                    entryIndex,
                    null,
                    BatchEntryStatus.Skipped,
                    null,
                    false,
                    "Entry already has a custom icon."));
                return false;
            }

            url = snapshot.Address;

            if (string.IsNullOrWhiteSpace(url) && config.UseTitleField &&
                !downloader.ResolvedPolicy.StrictSameOrigin)
            {
                string title = snapshot.Title;
                url = Util.GuessDomainFromTitle(title);
            }

            Uri destination;
            bool scoped = url != null && url.IndexOf('%') >= 0 &&
                Util.TryParseHttpUri(url, config.PrefixUrls, out destination) && Util.HasIpv6Scope(destination);
            if (scoped || string.IsNullOrWhiteSpace(url))
            {
                bool blocked = scoped || downloader.ResolvedPolicy.StrictSameOrigin;
                TrySetOutcome(entryIndex, CreateOutcome(
                    entryIndex,
                    url,
                    blocked ? BatchEntryStatus.Skipped : BatchEntryStatus.InvalidInput,
                    null,
                    false,
                    scoped ? FaviconDownloader.ScopedIpv6Diagnostic :
                        blocked ? "Title lookup blocked by policy. A web address is required." :
                        "The entry has no web address."));
                return false;
            }

            if (Util.IsNonWebAddress(url))
            {
                // cmd://, file:// and similar addresses are not looked up; a
                // command line can contain a password.
                TrySetOutcome(entryIndex, CreateOutcome(
                    entryIndex,
                    url,
                    BatchEntryStatus.InvalidInput,
                    null,
                    false,
                    "The entry's address is not a web page, so KeeFetch does not look it up."));
                return false;
            }

            return true;
        }

        private string BuildBatchTargetKey(string url, int fallbackIndex)
        {
            if (AndroidAppMapper.IsAndroidUrl(url))
            {
                string packageName = AndroidAppMapper.GetPackageName(url);
                if (!string.IsNullOrWhiteSpace(packageName))
                    return "android:" + packageName;
            }

            Uri uri;
            if (Util.TryParseHttpUri(url, config.PrefixUrls, out uri))
                return "http:" + Util.GetNormalizedOriginKey(uri);

            return "raw:" + fallbackIndex;
        }

        private async Task ProcessTargetGroupAsync(TargetBatchGroup group, CancellationToken token)
        {
            var stopwatch = Stopwatch.StartNew();
            FaviconResult result = await downloader.DownloadAsync(group.RepresentativeUrl, token)
                .ConfigureAwait(false);
            if (result.ElapsedMilliseconds <= 0)
                result.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;

            if (result.Status != FaviconStatus.Success || result.IconData == null)
            {
                bool blocked = result.Status == FaviconStatus.BlockedByPolicy;
                bool recoverable = !blocked && IsRecoverableFailure(result);
                string primaryDiag = string.IsNullOrWhiteSpace(result.DiagnosticsSummary)
                    ? "No usable icon was found."
                    : result.DiagnosticsSummary;

                for (int i = 0; i < group.Members.Count; i++)
                {
                    EntryWorkItem item = group.Members[i];
                    FaviconResult itemResult = i == 0
                        ? result
                        : FaviconDownloader.BuildCoalescedResult(result, 0);
                    string diag = i == 0
                        ? primaryDiag
                        : (string.IsNullOrWhiteSpace(itemResult.DiagnosticsSummary)
                            ? primaryDiag
                            : itemResult.DiagnosticsSummary);

                    TrySetOutcome(item.EntryIndex, CreateOutcome(
                        item.EntryIndex,
                        item.ResolvedUrl,
                        blocked ? BatchEntryStatus.Skipped :
                            recoverable ? BatchEntryStatus.RecoverableError : BatchEntryStatus.NotFound,
                        itemResult,
                        recoverable,
                        blocked ? "Request blocked by policy. Strict same-origin mode requires " +
                            "the entry URL's scheme, host and port." : diag));
                    AddDiagnosticsEntry(item.EntryIndex, item.ResolvedUrl, itemResult);
                }
                return;
            }

            if (reviewFirst && !snapshots.ReserveImage(result.IconData.Length))
            {
                reviewLimitExceeded = true;
                cts.Cancel();
                return;
            }

            byte[] iconHash = Util.HashData(result.IconData);
            string providerId = GetProviderId(result.Provider);

            for (int i = 0; i < group.Members.Count; i++)
            {
                EntryWorkItem item = group.Members[i];
                FaviconResult itemResult = i == 0
                    ? result
                    : FaviconDownloader.BuildCoalescedResult(result, 0);

                Interlocked.Increment(ref pendingIconUpdateCount);
                pendingIconUpdates.Enqueue(new PendingIconUpdate(
                    item.EntryIndex, item.Entry, iconHash,
                    result.IconData, result.Host, result.SelectedTier,
                    result.WasSyntheticFallback, item.ResolvedUrl, providerId,
                    itemResult.ElapsedMilliseconds, itemResult.DiagnosticsSummary, snapshots.Snapshot(item.EntryIndex).Title));

                AddDiagnosticsEntry(item.EntryIndex, item.ResolvedUrl, itemResult);
            }
        }

        private void FlushPendingUpdates(int maxBatchSize)
        {
            // Refresh after every UI yield, including same-count icon replacements.
            knownIcons = null;
            PendingIconUpdate pending;
            while (maxBatchSize-- > 0 && pendingIconUpdates.TryDequeue(out pending))
            {
                Interlocked.Decrement(ref pendingIconUpdateCount);
                try
                {
                    if (!IsActive())
                    {
                        TrySetOutcome(pending.EntryIndex, pending.Outcome(BatchEntryStatus.Cancelled,
                            "The original database is no longer active."));
                        continue;
                    }
                    lock (runDatabase)
                    {
                        string reason = snapshots.SkipReason(pending.EntryIndex, reviewFirst);
                        if (reason != null)
                        {
                            TrySetOutcome(pending.EntryIndex, pending.Outcome(BatchEntryStatus.Skipped, reason));
                            continue;
                        }
                        if (ApplyIconUpdate(runDatabase, pending))
                            TrySetOutcome(pending.EntryIndex, pending.Outcome(BatchEntryStatus.Updated, pending.Diagnostic));
                        else
                            TrySetOutcome(pending.EntryIndex, pending.Outcome(BatchEntryStatus.Skipped,
                                "An existing custom icon is missing, ambiguous or has different image data."));
                    }
                }
                catch (Exception ex)
                {
                    AddError(pending.EntryIndex, pending.ResolvedUrl, ex);
                    TrySetOutcome(pending.EntryIndex, pending.Outcome(BatchEntryStatus.RecoverableError, ex.Message));
                }
            }
        }

        private bool ApplyIconUpdate(PwDatabase db, PendingIconUpdate pending)
        {
            PwUuid iconUuid = new PwUuid(pending.IconHash);
            EnsureKnownIconsSynced(db);
            PwEntry entry = pending.Entry;
            PwUuid previousIconUuid = entry.CustomIconUuid;
            if (!previousIconUuid.Equals(PwUuid.Zero))
            {
                if (snapshots == null || !snapshots.Snapshot(pending.EntryIndex).MatchesOriginal(knownIcons))
                    return false;
                changeSet.RememberIcon(knownIcons[previousIconUuid]);
            }

            PwCustomIcon existing;
            if (knownIcons.TryGetValue(iconUuid, out existing))
            {
                // A custom icon can be replaced without changing its UUID.
                if (existing == null || !existing.ImageDataPng.SequenceEqual(pending.IconData))
                    return false;
            }
            else
            {
                PwCustomIcon newIcon = new PwCustomIcon(iconUuid, pending.IconData);

                string iconName = config.IconNamePrefix;
                if (!string.IsNullOrEmpty(iconName) && !string.IsNullOrEmpty(pending.IconHost))
                    iconName += pending.IconHost;
                else if (!string.IsNullOrEmpty(pending.IconHost))
                    iconName = pending.IconHost;

                if (!string.IsNullOrEmpty(iconName) && CustomIconNameProperty != null)
                {
                    try
                    {
                        CustomIconNameProperty.SetValue(newIcon, iconName);
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug("ApplyIconUpdate", ex);
                    }
                }

                // KeePass 2.48+ synchronizes icons by modification time. Without
                // one, an older deletion record for the same image (icon ids are
                // content hashes) would remove the new icon at the next sync.
                DateTime modified = changeSet.NewIconTime(db, iconUuid);
                if (CustomIconModifiedProperty != null && CustomIconModifiedProperty.CanWrite)
                {
                    try
                    {
                        CustomIconModifiedProperty.SetValue(newIcon, (DateTime?)modified);
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug("ApplyIconUpdate", ex);
                    }
                }

                db.CustomIcons.Add(newIcon);
                knownIcons.Add(iconUuid, newIcon);
                iconListVersion = db.CustomIcons.GetEnumerator();
                changeSet.MarkModified(db);
                changeSet.RecordAddedIcon(newIcon, modified);
                dbModified = true;
            }

            changeSet.RememberIcon(knownIcons[iconUuid]);
            if (!previousIconUuid.Equals(iconUuid))
            {
                // Keep the previous state in the entry history, like an edit
                // made in KeePass itself, so the change can be reverted.
                PwEntry lastBeforeBackup = LastHistoryItem(entry);
                entry.CreateBackup(db);
                PwEntry backup = LastHistoryItem(entry);
                if (object.ReferenceEquals(backup, lastBeforeBackup))
                    backup = null;

                entry.CustomIconUuid = iconUuid;
                changeSet.MarkModified(db);
                entry.Touch(true, false);
                changeSet.RecordChange(new AppliedIconChange(entry, previousIconUuid, iconUuid, backup));
                dbModified = true;
            }
            return true;
        }

        private static PwEntry LastHistoryItem(PwEntry entry)
        {
            uint count = entry.History.UCount;
            return count == 0 ? null : entry.History.GetAt(count - 1);
        }

        private void UpdateProgressDisplay(bool isComplete)
        {
            BatchProgressSnapshot snapshot = GetProgressSnapshot(isComplete);
            int pct = totalCount > 0 ? (int)(snapshot.ProcessedCount * 100.0 / totalCount) : 100;
            uint progressValue = (uint)Math.Min(Math.Max(pct, 0), 100);
            string progressText = BuildProgressText(snapshot);

            if (!logger.SetProgress(progressValue))
            {
                cts.Cancel();
                return;
            }
            if (!string.Equals(lastProgressText, progressText, StringComparison.Ordinal))
            {
                lastProgressText = progressText;
                if (!logger.SetText(progressText,
                    snapshot.CancellationRequested ? LogStatusType.Warning : LogStatusType.Info))
                    cts.Cancel();
            }
        }

        internal BatchProgressSnapshot GetProgressSnapshot(bool isComplete)
        {
            int currentSuccess = Interlocked.CompareExchange(ref successCount, 0, 0);
            int currentSkipped = Interlocked.CompareExchange(ref skippedCount, 0, 0);
            int currentNotFound = Interlocked.CompareExchange(ref notFoundCount, 0, 0);
            int currentInvalid = Interlocked.CompareExchange(ref invalidInputCount, 0, 0);
            int currentErrors = Interlocked.CompareExchange(ref errorCount, 0, 0);
            int currentPending = Interlocked.CompareExchange(ref pendingIconUpdateCount, 0, 0);
            bool cancellationRequested = cts != null && cts.IsCancellationRequested;
            string detail = null;
            if (cancellationRequested && !isComplete)
                detail = "Waiting for active requests";
            else if (currentPending > 0)
                detail = !reviewFirst ? "Applying downloaded icons" : currentPending + " awaiting review";

            return new BatchProgressSnapshot(
                totalCount,
                currentSuccess,
                currentSkipped,
                currentNotFound,
                currentInvalid,
                currentErrors,
                cancellationRequested,
                isComplete,
                detail, !reviewFirst ? 0 : currentPending);
        }

        private void ApplyDatabaseChanges()
        {
            if (!dbModified || !IsActive())
                return;

            try
            {
                runDatabase.UINeedsIconUpdate = true;
                host.MainWindow.UpdateUI(false, null, false, null, true, null, true);

                if (config.AutoSave && IsActive() && runDatabase.IOConnectionInfo != null)
                    host.MainWindow.SaveDatabase(runDatabase, null);
            }
            catch (Exception ex)
            {
                Logger.Error("ApplyDatabaseChanges", ex);
            }
        }

        private DiagnosticsReport BuildDiagnosticsReport()
        {
            List<string> errors;
            lock (errorLogLock) { errors = new List<string>(errorLog); }

            return new DiagnosticsReport(diagnosticsLogByEntry, diagnosticsCsvByEntry, errors);
        }

        private void CompleteMissingOutcomes(bool wasCancelled)
        {
            for (int i = 0; i < outcomes.Length; i++)
            {
                if (outcomes[i] != null)
                    continue;

                TrySetOutcome(i, CreateOutcome(
                    i,
                    null,
                    wasCancelled ? BatchEntryStatus.Cancelled : BatchEntryStatus.RecoverableError,
                    null,
                    false,
                    wasCancelled
                        ? "Cancelled before processing completed."
                        : "Processing ended without an outcome."));
            }
        }

        private bool TrySetOutcome(int entryIndex, BatchEntryOutcome outcome)
        {
            if (outcome == null || entryIndex < 0 || entryIndex >= outcomes.Length)
                return false;
            if (Interlocked.CompareExchange(ref outcomes[entryIndex], outcome, null) != null)
                return false;

            switch (outcome.Status)
            {
                case BatchEntryStatus.Updated:
                    Interlocked.Increment(ref successCount);
                    break;
                case BatchEntryStatus.Skipped:
                    Interlocked.Increment(ref skippedCount);
                    break;
                case BatchEntryStatus.NotFound:
                    Interlocked.Increment(ref notFoundCount);
                    break;
                case BatchEntryStatus.InvalidInput:
                    Interlocked.Increment(ref invalidInputCount);
                    break;
                case BatchEntryStatus.RecoverableError:
                    Interlocked.Increment(ref errorCount);
                    break;
            }

            return true;
        }

        internal static string BuildProgressText(BatchProgressSnapshot snapshot)
        {
            if (snapshot == null)
                throw new ArgumentNullException("snapshot");

            string prefix;
            if (snapshot.CancellationRequested && snapshot.IsComplete)
            {
                prefix = string.Format("Cancelled after {0} of {1}",
                    snapshot.ProcessedCount, snapshot.TotalCount);
            }
            else if (snapshot.CancellationRequested)
            {
                prefix = string.Format("Cancelling… Processed {0} of {1}",
                    snapshot.ProcessedCount, snapshot.TotalCount);
            }
            else
            {
                prefix = string.Format("Processed {0} of {1}",
                    snapshot.ProcessedCount, snapshot.TotalCount);
            }

            string text = string.Format(
                "{0} — updated {1}, skipped {2}, not found {3}, errors {4}",
                prefix,
                snapshot.UpdatedCount,
                snapshot.SkippedCount,
                snapshot.NotFoundCount,
                snapshot.ErrorCount);
            if (snapshot.InvalidInputCount > 0)
                text += ", no web address " + snapshot.InvalidInputCount;
            if (!string.IsNullOrWhiteSpace(snapshot.Detail))
                text += Environment.NewLine + snapshot.Detail;
            return text;
        }

        internal static BatchRunResult BuildBatchRunResult(
            PwEntry[] inputEntries,
            BatchEntryOutcome[] inputOutcomes,
            bool wasCancelled,
            TimeSpan elapsed,
            string profileId,
            DiagnosticsReport diagnostics,
            RunChangeSet changes)
        {
            PwEntry[] entrySnapshot = inputEntries ?? new PwEntry[0];
            BatchEntryOutcome[] outcomeSnapshot = inputOutcomes ??
                new BatchEntryOutcome[entrySnapshot.Length];
            if (entrySnapshot.Length != outcomeSnapshot.Length)
                throw new ArgumentException("Entries and outcomes must have the same length.");

            var ordered = new List<BatchEntryOutcome>(entrySnapshot.Length);
            for (int i = 0; i < entrySnapshot.Length; i++)
            {
                BatchEntryOutcome outcome = outcomeSnapshot[i];
                if (outcome == null)
                {
                    BatchEntryStatus status = wasCancelled
                        ? BatchEntryStatus.Cancelled
                        : BatchEntryStatus.RecoverableError;
                    outcome = new BatchEntryOutcome(
                        entrySnapshot[i],
                        ReadEntryValue(entrySnapshot[i], PwDefs.TitleField, string.Empty),
                        string.Empty,
                        status,
                        string.Empty,
                        IconTier.Rejected,
                        false,
                        false,
                        0,
                        wasCancelled
                            ? "Cancelled before processing completed."
                            : "Processing ended without an outcome.");
                }
                ordered.Add(outcome);
            }

            return new BatchRunResult(
                ordered,
                wasCancelled,
                elapsed,
                profileId,
                diagnostics,
                changes);
        }

        private BatchEntryOutcome CreateOutcome(
            int entryIndex,
            string resolvedUrl,
            BatchEntryStatus status,
            FaviconResult result,
            bool recoverable,
            string diagnostic)
        {
            var snapshot = snapshots.Snapshot(entryIndex);
            return new BatchEntryOutcome(
                entries[entryIndex],
                snapshot == null ? string.Empty : snapshot.Title,
                resolvedUrl ?? string.Empty,
                status,
                result != null ? GetProviderId(result.Provider) : string.Empty,
                result != null ? result.SelectedTier : IconTier.Rejected,
                result != null && result.WasSyntheticFallback,
                recoverable,
                result != null ? Math.Max(0L, result.ElapsedMilliseconds) : 0,
                diagnostic ?? string.Empty);
        }

        private static bool IsRecoverableFailure(FaviconResult result)
        {
            if (result == null)
                return false;

            if (result.ProviderMetrics != null && result.ProviderMetrics.Any(metric =>
                metric != null &&
                (ContainsIgnoreCase(metric.Outcome, "error") ||
                 ContainsIgnoreCase(metric.Outcome, "timeout"))))
            {
                return true;
            }

            return ContainsIgnoreCase(result.DiagnosticsSummary, "timeout") ||
                ContainsIgnoreCase(result.DiagnosticsSummary, "provider-error");
        }

        private void AddError(int entryIndex, string resolvedUrl, Exception ex)
        {
            lock (errorLogLock)
            {
                errorLog.Add(string.Format("[{0}] {1}: {2}",
                    DiagnosticsEntryLabel(entryIndex),
                    FaviconDiagnostics.RedactUrl(resolvedUrl),
                    ex));
            }
        }

        /// <summary>Entries are identified by position so reports never contain titles.</summary>
        internal static string DiagnosticsEntryLabel(int entryIndex)
        {
            return "#" + (entryIndex + 1);
        }

        private static string ReadEntryValue(PwEntry entry, string fieldName,
            string fallback)
        {
            if (entry == null)
                return fallback;

            try
            {
                return entry.Strings.ReadSafe(fieldName);
            }
            catch (Exception ex)
            {
                Logger.Debug("ReadEntryValue", ex);
                return fallback;
            }
        }

        private static bool ContainsIgnoreCase(string value, string fragment)
        {
            return value != null && value.IndexOf(
                fragment, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetProviderId(string idOrDisplayName)
        {
            ProviderDefinition provider = FetchProfileCatalog.FindProvider(idOrDisplayName);
            return provider != null ? provider.Id : (idOrDisplayName ?? string.Empty);
        }

        private void AddDiagnosticsEntry(int entryIndex, string resolvedUrl, FaviconResult result)
        {
            if (entryIndex < 0 || entryIndex >= diagnosticsLogByEntry.Length)
                return;

            try
            {
                string label = DiagnosticsEntryLabel(entryIndex);
                string url = FaviconDiagnostics.RedactUrl(resolvedUrl);
                diagnosticsLogByEntry[entryIndex] = FaviconDiagnostics.BuildLogLine(label, url, result);
                diagnosticsCsvByEntry[entryIndex] = FaviconDiagnostics.BuildCsvRow(label, url, result);
            }
            catch (Exception ex)
            {
                Logger.Debug("AddDiagnosticsEntry", ex);
            }
        }

        private void EnsureKnownIconsSynced(PwDatabase db)
        {
            if (knownIcons != null && knownIconList == db.CustomIcons)
            {
                // List<T> invalidates its enumerators even for same-count replacements.
                // This detects external edits between writes without rescanning per entry.
                try
                {
                    if (!iconListVersion.MoveNext()) iconListVersion = knownIconList.GetEnumerator();
                    return;
                }
                catch (InvalidOperationException) { } // The list changed. Rebuild below.
            }

            knownIconList = db.CustomIcons;
            knownIcons = RunChangeSet.IndexIcons(db);
            iconListVersion = knownIconList.GetEnumerator();
        }

        private sealed class EntryWorkItem
        {
            public EntryWorkItem(int entryIndex, PwEntry entry, string resolvedUrl)
            {
                EntryIndex = entryIndex;
                Entry = entry;
                ResolvedUrl = resolvedUrl;
            }

            public int EntryIndex { get; private set; }
            public PwEntry Entry { get; private set; }
            public string ResolvedUrl { get; private set; }
        }

        private sealed class TargetBatchGroup
        {
            public TargetBatchGroup(string representativeUrl)
            {
                RepresentativeUrl = representativeUrl;
                Members = new List<EntryWorkItem>();
            }

            public string RepresentativeUrl { get; private set; }
            public List<EntryWorkItem> Members { get; private set; }
        }

        /// <summary>One entry's proposed change. Members of a target group share the PNG and hash.</summary>
        internal sealed class PendingIconUpdate
        {
            public PendingIconUpdate(int entryIndex, PwEntry entry, byte[] iconHash,
                byte[] iconData, string iconHost, IconTier selectedTier,
                bool wasSyntheticFallback, string resolvedUrl, string providerId,
                long elapsedMilliseconds, string diagnostic, string entryTitle)
            {
                EntryIndex = entryIndex;
                Entry = entry;
                IconHash = iconHash;
                IconData = iconData;
                IconHost = iconHost;
                SelectedTier = selectedTier;
                WasSyntheticFallback = wasSyntheticFallback;
                ResolvedUrl = resolvedUrl ?? string.Empty;
                EntryTitle = entryTitle;
                ProviderId = providerId ?? string.Empty;
                ElapsedMilliseconds = Math.Max(0L, elapsedMilliseconds);
                Diagnostic = diagnostic ?? string.Empty;
            }

            public int EntryIndex { get; private set; }
            public PwEntry Entry { get; private set; }

            internal BatchEntryOutcome Outcome(BatchEntryStatus status, string reason)
            {
                return new BatchEntryOutcome(Entry, EntryTitle, ResolvedUrl, status, ProviderId,
                    SelectedTier, WasSyntheticFallback, false, ElapsedMilliseconds, reason);
            }

            public byte[] IconHash { get; private set; }
            public byte[] IconData { get; private set; }
            public string IconHost { get; private set; }
            public IconTier SelectedTier { get; private set; }
            public bool WasSyntheticFallback { get; private set; }
            public string ResolvedUrl { get; private set; }
            public string EntryTitle { get; private set; }
            public string ProviderId { get; private set; }
            public long ElapsedMilliseconds { get; private set; }
            public string Diagnostic { get; private set; }
        }

    }
}
