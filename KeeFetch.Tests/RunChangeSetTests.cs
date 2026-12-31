using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using KeeFetch.Batch;
using KeeFetch.IconSelection;
using KeePass.App.Configuration;
using KeePassLib;
using KeePassLib.Keys;
using KeePassLib.Security;
using KeePassLib.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KeeFetch.Tests
{
    [TestClass]
    public class RunChangeSetTests
    {
        private static readonly byte[] IconPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

        [TestMethod]
        public void ApplyIconUpdate_BacksUpTheEntryAndRecordsTheChange()
        {
            PwDatabase db = NewDatabase();
            PwEntry entry = AddEntry(db, "GitHub");
            FaviconDialog dialog = NewDialog(entry, false);

            ApplyIcon(dialog, db, entry, IconPng);

            RunChangeSet changes = GetChangeSet(dialog);
            Assert.AreEqual(1u, entry.History.UCount, "The previous state must be kept in history.");
            Assert.IsTrue(entry.History.GetAt(0).CustomIconUuid.Equals(PwUuid.Zero));
            Assert.IsFalse(entry.CustomIconUuid.Equals(PwUuid.Zero));
            Assert.AreEqual(1, changes.Changes.Count);
            Assert.AreSame(entry.History.GetAt(0), changes.Changes[0].HistoryBackup);
            Assert.AreEqual(1, changes.AddedIconUuids.Count);
            Assert.AreSame(db, changes.Database);
        }

        [TestMethod]
        public void Undo_RestoresIconsDropsBackupsAndRemovesUnusedAddedIcons()
        {
            PwDatabase db = NewDatabase();
            PwEntry first = AddEntry(db, "First");
            PwEntry second = AddEntry(db, "Second");
            FaviconDialog dialog = NewDialog(first, false);

            ApplyIcon(dialog, db, first, IconPng);
            ApplyIcon(dialog, db, second, IconPng);
            RunChangeSet changes = GetChangeSet(dialog);

            int restored = changes.Undo(db);

            Assert.AreEqual(2, restored);
            Assert.IsTrue(first.CustomIconUuid.Equals(PwUuid.Zero));
            Assert.IsTrue(second.CustomIconUuid.Equals(PwUuid.Zero));
            Assert.AreEqual(0u, first.History.UCount);
            Assert.AreEqual(0u, second.History.UCount);
            Assert.AreEqual(0, db.CustomIcons.Count);
            Assert.IsFalse(changes.HasChanges);
        }

        [TestMethod]
        public void Undo_KeepsAddedIconsStillUsedAndEntriesChangedSinceTheRun()
        {
            PwDatabase db = NewDatabase();
            PwEntry changedLater = AddEntry(db, "Changed later");
            PwEntry reverted = AddEntry(db, "Reverted");
            PwEntry other = AddEntry(db, "Other");
            FaviconDialog dialog = NewDialog(changedLater, false);

            ApplyIcon(dialog, db, changedLater, IconPng);
            ApplyIcon(dialog, db, reverted, IconPng);
            PwUuid iconUuid = reverted.CustomIconUuid;
            var laterIcon = new PwUuid(true);
            changedLater.CustomIconUuid = laterIcon;
            other.CustomIconUuid = iconUuid;

            int restored = GetChangeSet(dialog).Undo(db);

            Assert.AreEqual(1, restored);
            Assert.IsTrue(changedLater.CustomIconUuid.Equals(laterIcon));
            Assert.IsTrue(reverted.CustomIconUuid.Equals(PwUuid.Zero));
            Assert.AreEqual(0, db.GetCustomIconIndex(iconUuid), "An icon another entry uses must stay.");
        }

        [TestMethod]
        public void Undo_RecordsOnlyItsRemovalAndPreservesEarlierDeletions()
        {
            PwDatabase db = NewDatabase();
            PwEntry entry = AddEntry(db, "GitHub");
            FaviconDialog dialog = NewDialog(entry, false);
            ApplyIcon(dialog, db, entry, IconPng);
            var addedId = entry.CustomIconUuid;
            var earlierDeletion = new PwDeletedObject(new PwUuid(true), DateTime.UtcNow);
            db.DeletedObjects.Add(earlierDeletion);

            GetChangeSet(dialog).Undo(db);

            Assert.AreEqual(0, db.CustomIcons.Count);
            Assert.AreEqual(2u, db.DeletedObjects.UCount);
            Assert.AreSame(earlierDeletion, db.DeletedObjects.GetAt(0));
            Assert.IsTrue(db.DeletedObjects.GetAt(1).Uuid.Equals(addedId));
        }

        private static PwDatabase RoundTrip(PwDatabase db)
        {
            using (var buffer = new MemoryStream())
            {
                new KdbxFile(db).Save(buffer, null, KdbxFormat.Default, null);
                var copy = NewDatabase();
                using (var input = new MemoryStream(buffer.ToArray()))
                    new KdbxFile(copy).Load(input, KdbxFormat.Default, null);
                return copy;
            }
        }

        [TestMethod]
        public void Undo_RemovalSurvivesSavingAndSynchronizingWithAnEarlierCopy()
        {
            var db = NewDatabase();
            var entry = AddEntry(db, "Test");
            var dialog = NewDialog(entry, false);
            ApplyIcon(dialog, db, entry, IconPng);
            var id = entry.CustomIconUuid;
            var beforeUndo = RoundTrip(db);
            Assert.IsTrue(beforeUndo.GetCustomIconIndex(id) >= 0);
            Assert.AreEqual(1, GetChangeSet(dialog).Undo(db));
            var afterUndo = RoundTrip(db);
            Assert.AreEqual(-1, afterUndo.GetCustomIconIndex(id));
            beforeUndo.MergeIn(afterUndo, PwMergeMethod.Synchronize);
            Assert.AreEqual(-1, beforeUndo.GetCustomIconIndex(id));
            Assert.IsTrue(beforeUndo.DeletedObjects.Any(d => d.Uuid.Equals(id)));
        }

        [TestMethod]
        public void RedownloadedIcon_WinsAfterSavingToSecondPrecision()
        {
            var db = NewDatabase();
            var entry = AddEntry(db, "Test");
            var id = new PwUuid(Util.HashData(IconPng));
            // Model a deletion just received from a peer with a slightly faster clock.
            var deleted = new PwDeletedObject(id, DateTime.UtcNow.AddSeconds(1));
            db.DeletedObjects.Add(deleted);
            var peer = RoundTrip(db);
            var dialog = NewDialog(entry, false);
            ApplyIcon(dialog, db, entry, IconPng);
            var saved = RoundTrip(db);
            saved.MergeIn(peer, PwMergeMethod.Synchronize);
            Assert.IsTrue(saved.GetCustomIconIndex(id) >= 0);
            Assert.AreEqual(1, GetChangeSet(dialog).Undo(db));
            saved.MergeIn(RoundTrip(db), PwMergeMethod.Synchronize);
            Assert.AreEqual(-1, saved.GetCustomIconIndex(id));
        }

        [TestMethod]
        public void RedownloadedIcon_SurvivesSynchronizingWithACopyThatDeletedIt()
        {
            PwDatabase db = NewDatabase();
            PwEntry entry = AddEntry(db, "GitHub");
            FaviconDialog dialog = NewDialog(entry, false);
            ApplyIcon(dialog, db, entry, IconPng);
            PwUuid iconUuid = entry.CustomIconUuid;

            // Another copy removed the same image earlier, for example with
            // KeePass's "delete unused icons".
            PwDatabase otherCopy = NewDatabase();
            otherCopy.DeletedObjects.Add(new PwDeletedObject(iconUuid, DateTime.UtcNow.AddMinutes(-5)));

            db.MergeIn(otherCopy, PwMergeMethod.Synchronize);

            Assert.IsTrue(db.GetCustomIconIndex(iconUuid) >= 0, "The new icon must win over the older deletion.");
            Assert.IsTrue(entry.CustomIconUuid.Equals(iconUuid));
        }

        [TestMethod]
        public void ProcessEntry_SkipsExistingCustomIconsOnlyWhenTheRunAsksForIt()
        {
            PwEntry withIcon = new PwEntry(true, true);
            withIcon.CustomIconUuid = new PwUuid(true);

            BatchEntryOutcome skipping = ProcessWithoutNetwork(withIcon, true);
            BatchEntryOutcome explicitRun = ProcessWithoutNetwork(withIcon, false);

            Assert.AreEqual(BatchEntryStatus.Skipped, skipping.Status);
            // Without the skip the entry is processed; it has no URL, so it
            // stops before any network request.
            Assert.AreEqual(BatchEntryStatus.InvalidInput, explicitRun.Status);
            Assert.AreEqual("The entry has no web address.", explicitRun.Diagnostic);
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("file:///C:/Example.txt")]
        [DataRow("cmd://example")]
        public void ProcessEntry_BlankAndNonWebAddressesNeedNeitherFailureNorRetry(string url)
        {
            var entry = new PwEntry(true, true);
            entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, url));
            BatchProgressSnapshot progress;
            BatchEntryOutcome outcome = ProcessWithoutNetwork(entry, false, out progress);

            Assert.AreEqual(BatchEntryStatus.InvalidInput, outcome.Status);
            Assert.AreEqual(1, progress.InvalidInputCount);
            Assert.AreEqual(0, progress.ErrorCount);
            Assert.AreEqual(1, progress.ProcessedCount);
            Assert.AreEqual("Processed 1 of 1 — updated 0, skipped 0, not found 0, errors 0, no web address 1",
                FaviconDialog.BuildProgressText(progress));
            var result = new BatchRunResult(new[] { outcome }, false, TimeSpan.Zero, "everyday", null, null);
            Assert.AreEqual(0, result.RetryEntries.Count);
            using (var form = new CompletionForm(result))
            {
                var hint = (Label)form.Controls.Find("lblHint", true).Single();
                StringAssert.Contains(hint.Text, "skips blank and non-web addresses");
            }
        }

        private sealed class PendingRequestHandler : HttpMessageHandler
        {
            public readonly TaskCompletionSource<bool> Started =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken token)
            {
                Started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                throw new InvalidOperationException("The pending request must end through cancellation.");
            }
        }

        [TestMethod]
        [DoNotParallelize]
        public async Task MixedWorkers_CancelDuringRequest_PreserveCompletedCountsAndOrder()
        {
            var entries = new[] { "https://example.com/", "", "file:///C:/Example.txt", "cmd://example", "" }
                .Select(url =>
                {
                    var entry = new PwEntry(true, true);
                    entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, url));
                    return entry;
                }).ToArray();
            entries[4].CustomIconUuid = new PwUuid(true);
            var dialog = new FaviconDialog(null, new Configuration(new AceCustomConfig()), entries, true);
            Invoke(dialog, "ResetRunState");
            var handler = new PendingRequestHandler();
            FaviconDownloader.ClearCache();
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            try
            {
                using (var cancel = new CancellationTokenSource())
                {
                    typeof(FaviconDialog).GetField("cts", BindingFlags.Instance | BindingFlags.NonPublic)
                        .SetValue(dialog, cancel);
                    var db = NewDatabase();
                    foreach (var entry in entries) db.RootGroup.AddEntry(entry, true);
                    dialog.CaptureEntries(db);
                    Task work = dialog.DoWork(cancel.Token);
                    Task deadline = Task.Delay(TimeSpan.FromSeconds(10));
                    try
                    {
                        // Hold the real HTTP worker at the handler while the other entries finish.
                        Assert.AreSame(handler.Started.Task, await Task.WhenAny(handler.Started.Task, deadline));
                        while (dialog.GetProgressSnapshot(false).ProcessedCount < 4 && !deadline.IsCompleted)
                            await Task.Delay(1);
                        var running = dialog.GetProgressSnapshot(false);
                        Assert.IsFalse(work.IsCompleted);
                        Assert.AreEqual(4, running.ProcessedCount);
                        Assert.AreEqual(3, running.InvalidInputCount);
                        Assert.AreEqual(1, running.SkippedCount);
                        Assert.AreEqual(0, running.ErrorCount);
                    }
                    finally
                    {
                        cancel.Cancel();
                        try { await work; }
                        catch (OperationCanceledException) { }
                    }
                    Assert.IsTrue(work.IsCanceled);
                    var final = dialog.GetProgressSnapshot(true);
                    StringAssert.StartsWith(FaviconDialog.BuildProgressText(final), "Cancelled after 4 of 5");
                    var outcomes = GetOutcomes(dialog);
                    Assert.IsTrue(outcomes.All(o => o != null));
                    var result = FaviconDialog.BuildBatchRunResult(entries, outcomes, true, TimeSpan.Zero,
                        "everyday", null, null);
                    CollectionAssert.AreEqual(new[] { BatchEntryStatus.Cancelled, BatchEntryStatus.InvalidInput,
                        BatchEntryStatus.InvalidInput, BatchEntryStatus.InvalidInput, BatchEntryStatus.Skipped },
                        result.Outcomes.Select(o => o.Status).ToArray());
                    Assert.AreEqual(result.TotalCount - result.CancelledCount, final.ProcessedCount);
                    Assert.AreEqual(result.InvalidInputCount, final.InvalidInputCount);
                    Assert.AreEqual(0, result.RecoverableErrorCount);
                    Assert.AreEqual(0, result.RetryEntries.Count);
                }
            }
            finally
            {
                SharedHttp.ResetClientForTests();
                FaviconDownloader.ClearCache();
            }
        }

        [TestMethod]
        public void LegacyConstructor_FollowsTheSkipSetting()
        {
            var config = new Configuration(new AceCustomConfig());
            Assert.IsTrue(config.SkipExistingIcons, "Skipping existing icons is the default.");

            var dialog = new FaviconDialog(null, config, new PwEntry[0]);

            FieldInfo field = typeof(FaviconDialog).GetField("skipExistingCustomIcons",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            Assert.IsTrue((bool)field.GetValue(dialog));
        }

        private static BatchEntryOutcome ProcessWithoutNetwork(PwEntry entry, bool skipExisting)
        {
            BatchProgressSnapshot progress;
            return ProcessWithoutNetwork(entry, skipExisting, out progress);
        }

        private static BatchEntryOutcome ProcessWithoutNetwork(PwEntry entry, bool skipExisting,
            out BatchProgressSnapshot progress)
        {
            var config = new Configuration(new AceCustomConfig());
            config.UseTitleField = false;
            var dialog = new FaviconDialog(null, config, new[] { entry }, skipExisting);
            Invoke(dialog, "ResetRunState");
            var db = NewDatabase();
            db.RootGroup.AddEntry(entry, true);
            dialog.CaptureEntries(db);
            dialog.DoWork(CancellationToken.None).GetAwaiter().GetResult();

            progress = dialog.GetProgressSnapshot(true);
            BatchEntryOutcome[] outcomes = GetOutcomes(dialog);
            Assert.IsNotNull(outcomes[0]);
            return outcomes[0];
        }

        private static BatchEntryOutcome[] GetOutcomes(FaviconDialog dialog)
        {
            return (BatchEntryOutcome[])typeof(FaviconDialog)
                .GetField("outcomes", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(dialog);
        }

        private static PwDatabase NewDatabase()
        {
            var db = new PwDatabase();
            db.New(new IOConnectionInfo(), new CompositeKey());
            return db;
        }

        private static PwEntry AddEntry(PwDatabase db, string title)
        {
            var entry = new PwEntry(true, true);
            entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, title));
            db.RootGroup.AddEntry(entry, true);
            return entry;
        }

        private static FaviconDialog NewDialog(PwEntry entry, bool skipExisting)
        {
            var dialog = new FaviconDialog(null, new Configuration(new AceCustomConfig()),
                new[] { entry }, skipExisting);
            Invoke(dialog, "ResetRunState");
            return dialog;
        }

        private static void ApplyIcon(FaviconDialog dialog, PwDatabase db, PwEntry entry, byte[] png)
        {
            Type pendingType = typeof(FaviconDialog).GetNestedType("PendingIconUpdate",
                BindingFlags.NonPublic);
            Assert.IsNotNull(pendingType);
            object pending = Activator.CreateInstance(pendingType,
                new object[]
                {
                    0, entry, Util.HashData(png), png, "example.com", IconTier.SiteCanonical,
                    false, "https://example.com/", "direct-site", 10L, string.Empty, string.Empty
                });

            MethodInfo apply = typeof(FaviconDialog).GetMethod("ApplyIconUpdate",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(apply);
            apply.Invoke(dialog, new[] { db, pending });
        }

        private static RunChangeSet GetChangeSet(FaviconDialog dialog)
        {
            return (RunChangeSet)typeof(FaviconDialog)
                .GetField("changeSet", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(dialog);
        }

        private static void Invoke(FaviconDialog dialog, string methodName)
        {
            MethodInfo method = typeof(FaviconDialog).GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "Missing " + methodName + ".");
            method.Invoke(dialog, null);
        }
    }
}
