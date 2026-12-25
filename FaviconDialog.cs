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
        private static readonly PropertyInfo CustomIconModifiedProperty =
            typeof(PwCustomIcon).GetProperty("LastModificationTime");

        // Run-scoped O(1) lookup of existing database custom icon UUIDs.
        private PwDatabase knownIconDb;
        private HashSet<PwUuid> knownIconUuids;
        private int knownIconListCount = -1;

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
            profileId = config.FetchProfileId;
            downloader = new FaviconDownloader(config);
        }

        /// <summary>
        /// Runs the download dialog asynchronously. Must be called from the UI thread.
        /// </summary>
        public BatchRunResult Result { get; private set; }

        public async Task<BatchRunResult> RunAsync()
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

            cts = new CancellationTokenSource();

            Form statusForm;
            logger = KeePass.UI.StatusUtil.CreateStatusDialog(
                host.MainWindow, out statusForm,
                "KeeFetch - Downloading Favicons",
                "Downloading favicons for " + totalCount + " entries...",
                true, true);

            logger.StartLogging("Downloading favicons...", true);
            logger.SetProgress(0);
            logger.SetText(string.Format(
                "Starting download for {0} entries...", totalCount),
                LogStatusType.Info);

            try
            {
                PwDatabase database = host.Database;
                var workTask = Task.Run(() => DoWork(database, cts.Token), cts.Token);

                while (!workTask.IsCompleted)
                {
                    if (!cts.IsCancellationRequested && !logger.ContinueWork())
                    {
                        cts.Cancel();
                        logger.SetText("Cancelling...", LogStatusType.Warning);
                    }

                    FlushPendingUpdates(UiApplyBatchSize);
                    UpdateProgressDisplay(false);

                    await Task.Delay(UiPollDelayMs);
                }

                await workTask;
            }
            catch (OperationCanceledException)
            {
                // Expected when the user cancels.
            }
            finally
            {
                FlushPendingUpdates(int.MaxValue);
                bool wasCancelled = cts != null && cts.IsCancellationRequested;
                CompleteMissingOutcomes(wasCancelled);
                ApplyDatabaseChanges();

                runStopwatch.Stop();
                Result = BuildBatchRunResult(
                    entries,
                    outcomes,
                    wasCancelled,
                    runStopwatch.Elapsed,
                    profileId,
                    BuildDiagnosticsReport(),
                    changeSet);

                UpdateProgressDisplay(true);
                FaviconDownloader.ClearCache();
                logger.EndLogging();
                cts.Dispose();
            }

            return Result;
        }

        private void ResetRunState()
        {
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
            knownIconDb = null;
            knownIconUuids = null;
            knownIconListCount = -1;
            lock (errorLogLock) { errorLog.Clear(); }
        }

        internal async Task DoWork(PwDatabase db, CancellationToken token)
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
                var groupLookup = new Dictionary<string, TargetBatchGroup>(StringComparer.OrdinalIgnoreCase);

                for (int idx = 0; idx < entries.Length; idx++)
                {
                    token.ThrowIfCancellationRequested();
                    PwEntry entry = entries[idx];

                    try
                    {
                        string resolvedUrl;
                        if (!TryPrepareFetchUrl(idx, entry, db, out resolvedUrl))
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
                        string fallbackUrl = ReadEntryValue(entry, PwDefs.UrlField, "?");
                        AddError(idx, fallbackUrl, ex);
                        TrySetOutcome(idx, CreateOutcome(
                            entry,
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
                                            item.Entry,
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
                                        string url = !string.IsNullOrEmpty(item.ResolvedUrl)
                                            ? item.ResolvedUrl
                                            : ReadEntryValue(item.Entry, PwDefs.UrlField, "?");
                                        AddError(item.EntryIndex, url, ex);
                                        TrySetOutcome(item.EntryIndex, CreateOutcome(
                                            item.Entry,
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

        private bool TryPrepareFetchUrl(int entryIndex, PwEntry entry, PwDatabase db, out string url)
        {
            url = null;
            if (entry == null)
            {
                TrySetOutcome(entryIndex, CreateOutcome(
                    null,
                    null,
                    BatchEntryStatus.InvalidInput,
                    null,
                    false,
                    "Entry is null."));
                return false;
            }

            if (skipExistingCustomIcons && !entry.CustomIconUuid.Equals(PwUuid.Zero))
            {
                TrySetOutcome(entryIndex, CreateOutcome(
                    entry,
                    null,
                    BatchEntryStatus.Skipped,
                    null,
                    false,
                    "Entry already has a custom icon."));
                return false;
            }

            url = Util.ResolveEntryUrl(entry, db);

            if (string.IsNullOrWhiteSpace(url) && config.UseTitleField)
            {
                string title = entry.Strings.ReadSafe(PwDefs.TitleField);
                url = Util.GuessDomainFromTitle(title);
            }

            if (string.IsNullOrWhiteSpace(url))
            {
                TrySetOutcome(entryIndex, CreateOutcome(
                    entry,
                    url,
                    BatchEntryStatus.InvalidInput,
                    null,
                    false,
                    "The entry has no web address."));
                return false;
            }

            if (Util.IsNonWebAddress(url))
            {
                // cmd://, file:// and similar addresses are not looked up; a
                // command line can contain a password.
                TrySetOutcome(entryIndex, CreateOutcome(
                    entry,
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
                    return "android:" + packageName.ToLowerInvariant();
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
                bool recoverable = IsRecoverableFailure(result);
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
                        item.Entry,
                        item.ResolvedUrl,
                        recoverable ? BatchEntryStatus.RecoverableError : BatchEntryStatus.NotFound,
                        itemResult,
                        recoverable,
                        diag));
                    AddDiagnosticsEntry(item.EntryIndex, item.ResolvedUrl, itemResult);
                }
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
                    itemResult.ElapsedMilliseconds, itemResult.DiagnosticsSummary));

                AddDiagnosticsEntry(item.EntryIndex, item.ResolvedUrl, itemResult);
            }
        }

        private void FlushPendingUpdates(int maxBatchSize)
        {
            if (maxBatchSize <= 0)
                return;

            PwDatabase db = host.Database;
            if (db == null)
            {
                PendingIconUpdate unavailable;
                while (pendingIconUpdates.TryDequeue(out unavailable))
                {
                    Interlocked.Decrement(ref pendingIconUpdateCount);
                    TrySetOutcome(unavailable.EntryIndex, new BatchEntryOutcome(
                        unavailable.Entry,
                        unavailable.EntryTitle,
                        unavailable.ResolvedUrl,
                        BatchEntryStatus.RecoverableError,
                        unavailable.ProviderId,
                        unavailable.SelectedTier,
                        unavailable.WasSyntheticFallback,
                        false,
                        unavailable.ElapsedMilliseconds,
                        "KeePass database became unavailable before the icon could be applied."));
                }
                return;
            }

            int applied = 0;

            lock (db)
            {
                while (applied < maxBatchSize)
                {
                    PendingIconUpdate pending;
                    if (!pendingIconUpdates.TryDequeue(out pending))
                        break;

                    Interlocked.Decrement(ref pendingIconUpdateCount);

                    try
                    {
                        ApplyIconUpdate(db, pending);
                        TrySetOutcome(pending.EntryIndex, new BatchEntryOutcome(
                            pending.Entry,
                            pending.EntryTitle,
                            pending.ResolvedUrl,
                            BatchEntryStatus.Updated,
                            pending.ProviderId,
                            pending.SelectedTier,
                            pending.WasSyntheticFallback,
                            false,
                            pending.ElapsedMilliseconds,
                            pending.Diagnostic));
                    }
                    catch (Exception ex)
                    {
                        AddError(pending.EntryIndex, pending.ResolvedUrl, ex);
                        TrySetOutcome(pending.EntryIndex, new BatchEntryOutcome(
                            pending.Entry,
                            pending.EntryTitle,
                            pending.ResolvedUrl,
                            BatchEntryStatus.RecoverableError,
                            pending.ProviderId,
                            pending.SelectedTier,
                            pending.WasSyntheticFallback,
                            false,
                            pending.ElapsedMilliseconds,
                            ex.Message));
                    }

                    applied++;
                }
            }
        }

        private void ApplyIconUpdate(PwDatabase db, PendingIconUpdate pending)
        {
            PwUuid iconUuid = new PwUuid(pending.IconHash);
            EnsureKnownIconsSynced(db);
            bool iconExists = knownIconUuids.Contains(iconUuid);
            if (!iconExists)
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
                if (CustomIconModifiedProperty != null && CustomIconModifiedProperty.CanWrite)
                {
                    try
                    {
                        CustomIconModifiedProperty.SetValue(newIcon, (DateTime?)DateTime.UtcNow);
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug("ApplyIconUpdate", ex);
                    }
                }

                db.CustomIcons.Add(newIcon);
                knownIconUuids.Add(iconUuid);
                knownIconListCount = db.CustomIcons.Count;
                changeSet.Database = db;
                changeSet.RecordAddedIcon(iconUuid);
                dbModified = true;
            }

            PwEntry entry = pending.Entry;
            PwUuid previousIconUuid = entry.CustomIconUuid;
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
                entry.Touch(true, false);
                changeSet.Database = db;
                changeSet.RecordChange(new AppliedIconChange(entry, previousIconUuid, iconUuid, backup));
                dbModified = true;
            }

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

            logger.SetProgress(progressValue);
            if (!string.Equals(lastProgressText, progressText, StringComparison.Ordinal))
            {
                lastProgressText = progressText;
                logger.SetText(progressText,
                    snapshot.CancellationRequested ? LogStatusType.Warning : LogStatusType.Info);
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
                detail = "Applying downloaded icons";

            return new BatchProgressSnapshot(
                totalCount,
                currentSuccess,
                currentSkipped,
                currentNotFound,
                currentInvalid,
                currentErrors,
                cancellationRequested,
                isComplete,
                detail);
        }

        private void ApplyDatabaseChanges()
        {
            if (!dbModified)
                return;

            try
            {
                host.Database.UINeedsIconUpdate = true;
                host.MainWindow.UpdateUI(false, null, false, null, true, null, true);

                if (config.AutoSave && host.Database.IOConnectionInfo != null)
                    host.MainWindow.SaveDatabase(host.Database, null);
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
                    entries[i],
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

        private static BatchEntryOutcome CreateOutcome(
            PwEntry entry,
            string resolvedUrl,
            BatchEntryStatus status,
            FaviconResult result,
            bool recoverable,
            string diagnostic)
        {
            return new BatchEntryOutcome(
                entry,
                ReadEntryValue(entry, PwDefs.TitleField, string.Empty),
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
            int count = db.CustomIcons.Count;
            if (knownIconDb == db && knownIconUuids != null &&
                knownIconListCount == count &&
                (count == 0 || knownIconUuids.Contains(db.CustomIcons[count - 1].Uuid)))
            {
                return;
            }

            knownIconDb = db;
            knownIconUuids = new HashSet<PwUuid>();
            foreach (PwCustomIcon icon in db.CustomIcons)
            {
                if (icon != null && icon.Uuid != null)
                    knownIconUuids.Add(icon.Uuid);
            }
            knownIconListCount = count;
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

        private sealed class PendingIconUpdate
        {
            public PendingIconUpdate(int entryIndex, PwEntry entry, byte[] iconHash,
                byte[] iconData, string iconHost, IconTier selectedTier,
                bool wasSyntheticFallback, string resolvedUrl, string providerId,
                long elapsedMilliseconds, string diagnostic)
            {
                EntryIndex = entryIndex;
                Entry = entry;
                IconHash = iconHash;
                IconData = iconData;
                IconHost = iconHost;
                SelectedTier = selectedTier;
                WasSyntheticFallback = wasSyntheticFallback;
                ResolvedUrl = resolvedUrl ?? string.Empty;
                EntryTitle = ReadEntryValue(entry, PwDefs.TitleField, string.Empty);
                ProviderId = providerId ?? string.Empty;
                ElapsedMilliseconds = Math.Max(0L, elapsedMilliseconds);
                Diagnostic = diagnostic ?? string.Empty;
            }

            public int EntryIndex { get; private set; }
            public PwEntry Entry { get; private set; }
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
