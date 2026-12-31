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
                    "direct-site", 20, "", "Same title")));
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
            Assert.IsTrue(review.SkipReason(0).Contains("changed"));
        }

        [TestMethod]
        public async Task RecyclingAnEnclosingGroup_InvalidatesCheckedEntries()
        {
            var folder = new PwGroup(true, true, "Accounts", PwIcon.Folder);
            var bin = new PwGroup(true, true, "Recycle Bin", PwIcon.TrashBin);
            db.RootGroup.AddGroup(folder, true);
            db.RootGroup.AddGroup(bin, true);
            db.RecycleBinUuid = bin.Uuid;
            foreach (var entry in entries)
            {
                db.RootGroup.Entries.Remove(entry);
                folder.AddEntry(entry, true);
            }
            var result = await Run(rows =>
            {
                db.RootGroup.Groups.Remove(folder);
                bin.AddGroup(folder, true);
                return true;
            });
            Assert.AreEqual(2, result.SkippedCount);
            AssertUntouched();
        }

        [TestMethod]
        public async Task ReviewCannotApplyDifferentPixelsUnderAnExistingIconId()
        {
            var id = new PwUuid(Util.HashData(png));
            var other = AddEntry("shared.example/other");
            other.CustomIconUuid = id;
            var result = await Run(rows =>
            {
                using (var bitmap = new Bitmap(16, 16))
                using (var stream = new MemoryStream())
                {
                    bitmap.Save(stream, ImageFormat.Png);
                    db.CustomIcons.Add(new PwCustomIcon(id, stream.ToArray()));
                }
                return true;
            });
            Assert.AreEqual(2, result.SkippedCount);
            Assert.IsFalse(result.Changes.HasChanges);
            Assert.AreEqual(1, db.CustomIcons.Count);
            Assert.IsTrue(other.CustomIconUuid.Equals(id));
            Assert.IsTrue(entries.All(e => e.History.UCount == 0 && e.CustomIconUuid.Equals(PwUuid.Zero)));
        }

        [TestMethod]
        public async Task UndoCannotRemoveAnIconFromAReopenedDatabase()
        {
            var result = await Run(rows => true);
            var id = entries[0].CustomIconUuid;
            db.Close();
            db.New(new IOConnectionInfo(), new CompositeKey());
            db.CustomIcons.Add(new PwCustomIcon(id, png));
            Assert.AreEqual(0, result.Changes.Undo(db));
            Assert.AreEqual(1, db.CustomIcons.Count);
            Assert.IsTrue(entries.All(e => e.CustomIconUuid.Equals(id)));
        }

        [TestMethod]
        public async Task UndoSkipsDeletedEntriesAndKeepsIconsSharedWithOtherEntries()
        {
            var result = await Run(rows => true);
            var id = entries[0].CustomIconUuid;
            db.RootGroup.Entries.Remove(entries[0]);
            AddEntry("shared.example/other").CustomIconUuid = id;
            Assert.AreEqual(1, result.Changes.Undo(db));
            Assert.AreEqual(1, result.Changes.SkippedEntries);
            Assert.IsTrue(entries[0].CustomIconUuid.Equals(id));
            Assert.AreEqual(1u, entries[0].History.UCount);
            Assert.AreEqual(1, db.CustomIcons.Count);
        }

        [TestMethod]
        public async Task VaultBecomesDirtyOnlyWithAnApprovedWrite()
        {
            db.Modified = false;
            var result = await Run(rows =>
            {
                Assert.IsFalse(db.Modified);
                rows[0].Approved = false;
                return true;
            });
            Assert.AreEqual(1, result.UpdatedCount);
            Assert.IsTrue(db.Modified);
        }

        [TestMethod]
        public async Task FinalProgressCancellation_DiscardsAllProposals()
        {
            progress.CancelAtCompletion = true;
            var result = await Run(rows => throw new AssertFailedException("Unexpected review."));
            Assert.IsTrue(result.WasCancelled);
            AssertUntouched();
        }

        [TestMethod]
        public async Task TemporaryAddressChangeCannotSubstituteAnotherSitesImage()
        {
            var url = entries[0].Strings.Get(PwDefs.UrlField);
            FaviconDownloader.CacheIcon("https://temporary.example:443", png);
            progress.OnStart = () => entries[0].Strings.Set(PwDefs.UrlField,
                new ProtectedString(false, "https://temporary.example"));
            progress.OnEnd = () => entries[0].Strings.Set(PwDefs.UrlField, url);
            await Run(rows =>
            {
                Assert.AreEqual("https://shared.example/a", rows[0].Proposal.ResolvedUrl);
                return false;
            });
            AssertUntouched();
        }

        [TestMethod]
        public async Task ReopenAfterApply_InvalidatesCompletionAndSave()
        {
            var dialog = new FaviconDialog(null, config, entries, false);
            await dialog.RunBatchAsync(() => current, () => progress, rows => true);
            Assert.IsTrue(dialog.IsActive());
            db.Close();
            db.New(new IOConnectionInfo(), new CompositeKey());
            Assert.IsFalse(dialog.IsActive());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ForeignEntriesAreRejectedBeforeAnyLookup(bool reviewFirst)
        {
            config.ReviewFirst = reviewFirst;
            current = new PwDatabase();
            current.New(new IOConnectionInfo(), new CompositeKey());
            current.Modified = db.Modified = false;
            var handler = new CountRequests();
            SharedHttp.ReplaceClientForTests(new HttpClient(handler));
            entries[1].Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://uncached.example/"));
            var result = await Run(rows => true);
            AssertUntouched();
            Assert.AreEqual(0, current.CustomIcons.Count);
            Assert.IsFalse(current.Modified || db.Modified);
            Assert.AreEqual(0, handler.Count);
            Assert.AreEqual(2, result.SkippedCount);
        }

        [TestMethod]
        public async Task ImmediateWritesRecheckAddressAndMembership()
        {
            config.ReviewFirst = false;
            FaviconDownloader.CacheIcon("https://edited.example:443", png);
            progress.OnStart = () =>
            {
                entries[0].Strings.Set(PwDefs.UrlField, new ProtectedString(false, "https://edited.example/"));
                db.RootGroup.Entries.Remove(entries[1]);
            };
            var result = await Run(rows => false);
            Assert.AreEqual(2, result.SkippedCount);
            AssertUntouched();
        }

        [TestMethod]
        public async Task ImmediateWritesRecheckRecycleBin()
        {
            config.ReviewFirst = false;
            var bin = new PwGroup(true, true, "Recycle Bin", PwIcon.TrashBin);
            db.RootGroup.AddGroup(bin, true);
            db.RecycleBinUuid = bin.Uuid;
            progress.OnStart = () =>
            {
                foreach (var entry in entries)
                {
                    db.RootGroup.Entries.Remove(entry);
                    bin.AddEntry(entry, true);
                }
            };
            var result = await Run(rows => false);
            Assert.AreEqual(2, result.SkippedCount);
            AssertUntouched();
        }

        [TestMethod]
        public async Task PendingAndUnsuccessfulOutcomesUseCapturedTitles()
        {
            entries[1].Strings.Set(PwDefs.UrlField, new ProtectedString(false, "file:///offline"));
            progress.OnStart = () =>
            {
                foreach (var entry in entries)
                    entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, "Edited during request"));
            };
            progress.OnEnd = () =>
            {
                foreach (var entry in entries)
                    entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, "Same title"));
            };
            var result = await Run(rows =>
            {
                Assert.AreEqual("Same title", rows.Single().Proposal.EntryTitle);
                return true;
            });
            Assert.IsTrue(result.Outcomes.All(o => o.Title == "Same title"));
        }

        private static PwCustomIcon Replacement(PwUuid id)
        {
            using (var bitmap = new Bitmap(16, 16))
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                return new PwCustomIcon(id, stream.ToArray());
            }
        }

        [TestMethod]
        public async Task DuplicateIconIdsCannotAuthorizeTheWrongImage()
        {
            var id = new PwUuid(Util.HashData(png));
            db.CustomIcons.Add(Replacement(id));
            db.CustomIcons.Add(new PwCustomIcon(id, png));
            Assert.AreEqual(0, db.GetCustomIconIndex(id));
            var result = await Run(rows => true);
            Assert.AreEqual(2, result.SkippedCount);
            Assert.IsFalse(result.Changes.HasChanges);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task UndoDoesNotRestoreOverOrDeleteAReplacement(bool stillAssigned)
        {
            var result = await Run(rows => true);
            var id = entries[0].CustomIconUuid;
            var replacement = Replacement(id);
            db.CustomIcons[0] = replacement;
            if (!stillAssigned)
                foreach (var entry in entries) entry.CustomIconUuid = PwUuid.Zero;
            Assert.AreEqual(0, result.Changes.Undo(db));
            Assert.AreSame(replacement, db.CustomIcons.Single());
            Assert.IsTrue(entries.All(e => e.History.UCount == 1));
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task UndoRequiresTheOriginalPreviousImage(bool missing)
        {
            var id = new PwUuid(true);
            db.CustomIcons.Add(new PwCustomIcon(id, png));
            foreach (var entry in entries) entry.CustomIconUuid = id;
            var result = await Run(rows => true);
            var added = entries[0].CustomIconUuid;
            if (missing) db.CustomIcons.RemoveAt(0);
            else db.CustomIcons[0] = Replacement(id);
            Assert.AreEqual(0, result.Changes.Undo(db));
            Assert.AreEqual(2, result.Changes.SkippedIcons);
            Assert.IsTrue(entries.All(e => e.CustomIconUuid.Equals(added) && e.History.UCount == 1));
            Assert.IsTrue(db.GetCustomIconIndex(added) >= 0);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task RemovingEntryBetweenWritesInvalidatesIt(bool reviewFirst)
        {
            config.ReviewFirst = reviewFirst;
            var dialog = new FaviconDialog(null, config, entries, false);
            var result = await dialog.RunBatchAsync(() =>
            {
                if (entries[0].History.UCount != 0) db.RootGroup.Entries.Remove(entries[1]);
                return current;
            }, () => progress, rows => true);
            Assert.AreEqual(1, result.UpdatedCount);
            Assert.AreEqual(1, result.SkippedCount);
            Assert.AreEqual(0u, entries[1].History.UCount);
        }

        [TestMethod]
        public async Task UndoAcceptsAnEquivalentPreviousIconAfterKeePassSynchronization()
        {
            var previous = Replacement(new PwUuid(true));
            previous.Name = "Original";
            db.CustomIcons.Add(previous);
            entries[0].CustomIconUuid = previous.Uuid;
            var result = await Run(rows => true);
            var peer = new PwDatabase();
            peer.New(new IOConnectionInfo(), new CompositeKey());
            peer.CustomIcons.Add(new PwCustomIcon(previous.Uuid, previous.ImageDataPng)
            {
                Name = previous.Name,
                LastModificationTime = DateTime.UtcNow.AddMinutes(1)
            });
            db.MergeIn(peer, PwMergeMethod.Synchronize);
            Assert.AreNotSame(previous, db.CustomIcons[db.GetCustomIconIndex(previous.Uuid)]);
            Assert.AreEqual(2, result.Changes.Undo(db));
            Assert.IsTrue(entries[0].CustomIconUuid.Equals(previous.Uuid));
            Assert.IsTrue(entries[1].CustomIconUuid.Equals(PwUuid.Zero));
            Assert.IsTrue(entries.All(e => e.History.UCount == 0));
        }

        [TestMethod]
        public async Task UndoLeavesUnrelatedMissingIconReferencesAlone()
        {
            var other = AddEntry("shared.example/other");
            var missing = new PwUuid(true);
            other.CustomIconUuid = missing;
            other.CreateBackup(db);
            db.RootGroup.CustomIconUuid = missing;
            var result = await Run(rows => true);
            db.UINeedsIconUpdate = db.Modified = false;
            Assert.AreEqual(2, result.Changes.Undo(db));
            Assert.AreEqual(0, db.CustomIcons.Count);
            Assert.IsTrue(other.CustomIconUuid.Equals(missing));
            Assert.IsTrue(other.History.GetAt(0).CustomIconUuid.Equals(missing));
            Assert.IsTrue(db.RootGroup.CustomIconUuid.Equals(missing));
            Assert.IsTrue(db.UINeedsIconUpdate && db.Modified);
        }

        [TestMethod]
        [DataRow("missing")]
        [DataRow("ambiguous")]
        [DataRow("changed")]
        [DataRow("changed-immediate")]
        [DataRow("removed")]
        public async Task OriginalImageMustBeUniqueAndUnchangedAtWriteTime(string scenario)
        {
            var id = new PwUuid(true);
            foreach (var entry in entries) entry.CustomIconUuid = id;
            if (scenario != "missing") db.CustomIcons.Add(Replacement(id));
            if (scenario == "ambiguous") db.CustomIcons.Add(Replacement(id));
            config.ReviewFirst = scenario != "changed-immediate";
            if (!config.ReviewFirst)
                progress.OnStart = () => db.CustomIcons[0] = new PwCustomIcon(id, png);

            var result = await Run(rows =>
            {
                if (scenario == "changed") db.CustomIcons[0] = new PwCustomIcon(id, png);
                if (scenario == "removed") db.CustomIcons.Clear();
                if (scenario == "ambiguous") db.CustomIcons.RemoveAt(1);
                return true;
            });
            Assert.AreEqual(2, result.SkippedCount);
            Assert.IsFalse(result.Changes.HasChanges);
            Assert.IsTrue(entries.All(e => e.CustomIconUuid.Equals(id) && e.History.UCount == 0));
        }

        [TestMethod]
        public async Task ReplacingTheOriginalBetweenWritesSkipsTheSecondEntry()
        {
            var id = new PwUuid(true);
            db.CustomIcons.Add(Replacement(id));
            entries[1].CustomIconUuid = id;
            var dialog = new FaviconDialog(null, config, entries, false);
            var result = await dialog.RunBatchAsync(() =>
            {
                if (entries[0].History.UCount != 0) db.CustomIcons[0] = new PwCustomIcon(id, png);
                return current;
            }, () => progress, rows => true);
            Assert.AreEqual(1, result.UpdatedCount);
            Assert.AreEqual(1, result.SkippedCount);
            Assert.IsTrue(entries[1].CustomIconUuid.Equals(id));
            Assert.AreEqual(0u, entries[1].History.UCount);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task UndoKeepsRenamedOrClonedAdditions(bool rename)
        {
            var result = await Run(rows => true);
            var added = db.CustomIcons.Single();
            if (rename) added.Name = "User name";
            else db.CustomIcons[0] = new PwCustomIcon(added.Uuid, added.ImageDataPng) { Name = added.Name };
            var kept = db.CustomIcons.Single();
            Assert.AreEqual(2, result.Changes.Undo(db));
            Assert.AreSame(kept, db.CustomIcons.Single());
            Assert.AreEqual(0u, db.DeletedObjects.UCount);
        }

        private sealed class CountRequests : HttpMessageHandler
        {
            internal int Count;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Interlocked.Increment(ref Count);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            }
        }

        private sealed class Progress : IStatusLogger
        {
            internal bool CancelWhenStaged;
            internal bool Staged;
            internal bool CancelAtCompletion;
            internal Action OnStart;
            internal Action OnEnd;
            public void StartLogging(string operation, bool writeOperation) { OnStart?.Invoke(); }
            public void EndLogging() { OnEnd?.Invoke(); }
            public bool ContinueWork() => !CancelWhenStaged || !Staged;
            public bool SetProgress(uint percent) => !CancelAtCompletion || percent < 100;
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
