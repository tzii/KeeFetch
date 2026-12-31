using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using KeeFetch.IconSelection;
using KeeFetch.Batch;
using KeeFetch.Settings;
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
    public class IconReviewTests
    {
        private PwDatabase db;
        private PwDatabase current;
        private PwEntry[] entries;
        private byte[] png;
        private Configuration config;
        private readonly Progress progress = new Progress();

        [TestInitialize]
        public void SetUp()
        {
            FaviconDownloader.ClearCache();
            SharedHttp.ReplaceClientForTests(new HttpClient(new WaitForCancel()));
            current = db = new PwDatabase();
            db.New(new IOConnectionInfo(), new CompositeKey());
            entries = new[] { AddEntry("shared.example/a"), AddEntry("shared.example/b") };
            using (var bitmap = new Bitmap(32, 32))
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                png = stream.ToArray();
            }
            FaviconDownloader.CacheIcon("https://shared.example:443", png);
            config = new Configuration(new AceCustomConfig()) { FetchProfileId = "privacy", ReviewFirst = true };
        }

        [TestCleanup]
        public void CleanUp()
        {
            SharedHttp.ResetClientForTests();
            FaviconDownloader.ClearCache();
        }

        private PwEntry AddEntry(string path)
        {
            var entry = new PwEntry(true, true);
            entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, "Same title"));
            entry.Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://" + path));
            db.RootGroup.AddEntry(entry, true);
            return entry;
        }

        private Task<BatchRunResult> Run(Func<IList<IconReview.Item>, bool> confirm)
        {
            var dialog = new FaviconDialog(null, config, entries, false);
            return dialog.RunBatchAsync(() => current, () => progress, confirm);
        }

        private void AssertUntouched()
        {
            Assert.AreEqual(0, db.CustomIcons.Count);
            foreach (var entry in entries)
            {
                Assert.AreEqual(0u, entry.History.UCount);
                Assert.IsTrue(entry.CustomIconUuid.Equals(PwUuid.Zero));
            }
        }

        [TestMethod]
        public async Task SharedTarget_ApprovesOnlySecondEntry_AndOnlyThatChangeIsUndone()
        {
            var result = await Run(rows =>
            {
                AssertUntouched();
                Assert.AreEqual(2, rows.Count);
                Assert.AreEqual(2, rows[0].AffectedCount);
                Assert.AreSame(rows[0].Proposal.IconData, rows[1].Proposal.IconData);
                Assert.AreSame(entries[1], rows[1].Proposal.Entry);
                rows[0].Approved = false;
                return true;
            });
            Assert.AreEqual(BatchEntryStatus.Skipped, result.Outcomes[0].Status);
            Assert.AreEqual(BatchEntryStatus.Updated, result.Outcomes[1].Status);
            Assert.AreEqual(0u, entries[0].History.UCount);
            Assert.AreEqual(1u, entries[1].History.UCount);
            Assert.AreEqual(1, db.CustomIcons.Count);
            Assert.AreSame(entries[1], result.Changes.Changes.Single().Entry);
            Assert.AreEqual(1, result.Changes.Undo(db));
            AssertUntouched();
        }

        [TestMethod]
        public async Task SameImageAcrossTargets_IsStoredOnlyOnce()
        {
            entries[1].Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://other.example"));
            FaviconDownloader.CacheIcon("https://other.example:443", png);
            var result = await Run(rows => rows.All(row => row.AffectedCount == 1));
            Assert.AreEqual(2, result.UpdatedCount);
            Assert.AreEqual(1, db.CustomIcons.Count);
            Assert.AreEqual(1, result.Changes.AddedIconUuids.Count);
            Assert.AreEqual(2, result.Changes.Undo(db));
            AssertUntouched();
        }

        [TestMethod]
        public async Task UnchangedIconIsNotProposed_ExistingIconIsReused()
        {
            var uuid = new PwUuid(Util.HashData(png));
            db.CustomIcons.Add(new PwCustomIcon(uuid, png));
            entries[0].CustomIconUuid = uuid;
            var result = await Run(rows => rows.Single().Proposal.Entry == entries[1]);
            Assert.AreEqual(1, result.SkippedCount);
            Assert.AreEqual(1, result.UpdatedCount);
            Assert.AreEqual(0u, entries[0].History.UCount);
            Assert.AreEqual(0, result.Changes.AddedIconUuids.Count);
            Assert.AreEqual(1, db.CustomIcons.Count);
        }

        [TestMethod]
        public async Task CheckNone_DoesNotMutateOrOfferUndo()
        {
            var result = await Run(rows =>
            {
                foreach (var row in rows) row.Approved = false;
                return true;
            });
            Assert.AreEqual(2, result.SkippedCount);
            Assert.IsFalse(result.Changes.HasChanges);
            AssertUntouched();
        }

        [TestMethod]
        public async Task CancelDialog_DiscardsAllChecks()
        {
            var result = await Run(rows => false);
            Assert.IsTrue(result.WasCancelled);
            Assert.AreEqual(2, result.CancelledCount);
            Assert.IsFalse(result.Changes.HasChanges);
            AssertUntouched();
        }

        [TestMethod]
        public async Task CancelAfterOneTargetFinished_DoesNotDrainStagedWrites()
        {
            entries = entries.Concat(new[] { AddEntry("slow.example/") }).ToArray();
            progress.CancelWhenStaged = true;
            var result = await Run(rows => throw new AssertFailedException("Unexpected review."));
            Assert.IsTrue(progress.Staged);
            Assert.IsTrue(result.WasCancelled);
            Assert.IsFalse(result.Changes.HasChanges);
            AssertUntouched();
        }

        [TestMethod]
        public async Task CloseOrLockDuringReview_CancelsWithoutWriting()
        {
            var result = await Run(rows => { db.Close(); return true; });
            Assert.IsTrue(result.WasCancelled);
            Assert.IsFalse(result.Changes.HasChanges);
            AssertUntouched();
        }

        [TestMethod]
        public async Task SwitchDatabaseDuringReview_NeitherDatabaseIsChanged()
        {
            var result = await Run(rows =>
            {
                current = new PwDatabase();
                current.New(new IOConnectionInfo(), new CompositeKey());
                return true;
            });
            Assert.IsTrue(result.WasCancelled);
            Assert.AreEqual(0, current.CustomIcons.Count);
            AssertUntouched();
        }

        [TestMethod]
        public async Task ReopenSameObjectWithAnotherRoot_InvalidatesReview()
        {
            var result = await Run(rows =>
            {
                db.Close();
                db.New(new IOConnectionInfo(), new CompositeKey());
                return true;
            });
            Assert.IsTrue(result.WasCancelled);
            AssertUntouched();
        }

        [TestMethod]
        public async Task ChangedOrRemovedEntry_IsSkippedEvenWhenChecked()
        {
            var result = await Run(rows =>
            {
                entries[0].Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://changed.example"));
                db.RootGroup.Entries.Remove(entries[1]);
                return true;
            });
            Assert.AreEqual(2, result.SkippedCount);
            AssertUntouched();
        }

        [TestMethod]
        public async Task EditsBeforeReviewAndAfterReview_AreBothRevalidated()
        {
            progress.OnEnd = () => entries[0].LastModificationTime = entries[0].LastModificationTime.AddMinutes(1);
            var result = await Run(rows =>
            {
                Assert.AreSame(entries[1], rows.Single().Proposal.Entry);
                entries[1].IconId = PwIcon.Folder;
                return true;
            });
            Assert.AreEqual(2, result.SkippedCount);
            AssertUntouched();
        }

        [TestMethod]
        public async Task SwitchBeforeReview_CannotOpenDialog()
        {
            progress.OnEnd = () => current = null;
            var result = await Run(rows => throw new AssertFailedException("Unexpected review."));
            Assert.IsTrue(result.WasCancelled);
            AssertUntouched();
        }

        [TestMethod]
        public async Task NoChanges_NoReview()
        {
            entries[0].CustomIconUuid = entries[1].CustomIconUuid = new PwUuid(Util.HashData(png));
            var result = await Run(rows => throw new AssertFailedException("Unexpected review."));
            Assert.AreEqual(2, result.SkippedCount);
            Assert.IsFalse(result.Changes.HasChanges);
        }

        [TestMethod]
        public void ReviewIsOptInAndPersistsThroughTheSettingsDraft()
        {
            var store = new AceCustomConfig();
            var settings = new Configuration(store);
            Assert.IsFalse(settings.ReviewFirst);
            var draft = SettingsDraft.FromConfiguration(settings);
            draft.ReviewFirst = true;
            draft.ApplyTo(settings);
            Assert.IsTrue(SettingsDraft.FromConfiguration(new Configuration(store)).ReviewFirst);
        }

        [TestMethod]
        public void LimitIsInclusive_AndNullEntriesAreNotCandidates()
        {
            var review = new IconReview(db, new PwEntry[] { null });
            Assert.AreEqual(0, review.Prepare(new FaviconDialog.PendingIconUpdate[0]).Count);
            Assert.IsTrue(review.ReserveImage(IconReview.MaxBytes));
            Assert.IsFalse(review.ReserveImage(1));
        }

        [TestMethod]
        public async Task ReviewOff_AppliesImmediately()
        {
            config.ReviewFirst = false;
            var result = await Run(rows => throw new AssertFailedException("Unexpected review."));
            Assert.AreEqual(2, result.UpdatedCount);
        }

        [TestMethod]
        public void ReviewForm_ChecksControlApprovalAndBothPreviewsAreReleased()
        {
            entries[0].IconId = PwIcon.Key;
            var review = new IconReview(db, entries);
            var rows = review.Prepare(entries.Select((entry, index) =>
                new FaviconDialog.PendingIconUpdate(index, entry, Util.HashData(png), png,
                    "shared.example", IconTier.SiteCanonical, false, "https://shared.example",
                    "direct-site", 20, "")));
            using (var icons = new ImageList())
            using (var original = new Bitmap(16, 16))
            using (var form = new IconReviewForm(rows, db, icons, () => true))
            {
                icons.Images.Add(original);
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();
                var layout = (TableLayoutPanel)form.Controls[0];
                var list = layout.Controls.OfType<ListView>().Single();
                var buttons = layout.Controls.OfType<FlowLayoutPanel>()
                    .SelectMany(panel => panel.Controls.OfType<Button>()).ToList();
                var apply = buttons.Single(button => button.DialogResult == DialogResult.OK);
                var images = layout.Controls.OfType<FlowLayoutPanel>()
                    .SelectMany(panel => panel.Controls.OfType<PictureBox>()).ToArray();
                Assert.AreEqual(2, images.Count(box => box.Image != null));
                buttons.Single(button => button.Text.Contains("none")).PerformClick();
                Assert.IsFalse(apply.Enabled);
                Assert.IsTrue(rows.All(row => !row.Approved));
                buttons.Single(button => button.Text.Contains("all")).PerformClick();
                list.Items[0].Checked = false;
                Assert.IsTrue(apply.Enabled);
                Assert.IsFalse(rows[0].Approved);
                Assert.IsTrue(rows[1].Approved);
                form.Close();
                Assert.IsTrue(images.All(box => box.Image == null));
            }
        }

        [TestMethod]
        public void ReferencedAddressChange_InvalidatesTheProposal()
        {
            entries[0].Strings.Set(PwDefs.UrlField, new ProtectedString(false,
                "{REF:A@I:" + entries[1].Uuid.ToHexString() + "}"));
            var review = new IconReview(db, entries);
            entries[1].Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://other.example"));
            Assert.IsTrue(review.SkipReason(0, review.Members()).Contains("changed"));
        }

        private sealed class Progress : IStatusLogger
        {
            internal bool CancelWhenStaged;
            internal bool Staged;
            internal Action OnEnd;
            public void StartLogging(string operation, bool writeOperation) { }
            public void EndLogging() { OnEnd?.Invoke(); }
            public bool ContinueWork() => !CancelWhenStaged || !Staged;
            public bool SetProgress(uint percent) => true;
            public bool SetText(string text, LogStatusType type)
            {
                Staged |= text.Contains("awaiting review");
                return true;
            }
        }

        private sealed class WaitForCancel : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken token)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                throw new AssertFailedException("Expected cancellation.");
            }
        }
    }
}
