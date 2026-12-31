using System;
using System.Collections.Generic;
using System.Linq;
using KeePassLib;
using KeePassLib.Delegates;

namespace KeeFetch.Batch
{
    /// <summary>One entry whose custom icon a run replaced.</summary>
    internal sealed class AppliedIconChange
    {
        public AppliedIconChange(PwEntry entry, PwUuid previousIconUuid, PwUuid newIconUuid,
            PwEntry historyBackup)
        {
            if (entry == null)
                throw new ArgumentNullException("entry");

            Entry = entry;
            PreviousIconUuid = previousIconUuid ?? PwUuid.Zero;
            NewIconUuid = newIconUuid ?? PwUuid.Zero;
            HistoryBackup = historyBackup;
        }

        public PwEntry Entry { get; private set; }
        public PwUuid PreviousIconUuid { get; private set; }
        public PwUuid NewIconUuid { get; private set; }

        /// <summary>The history item the run created before the change, or null when history is disabled.</summary>
        public PwEntry HistoryBackup { get; private set; }
    }

    /// <summary>
    /// Everything a run changed in the database, so the run can be undone
    /// from the completion dialog.
    /// </summary>
    internal sealed class RunChangeSet
    {
        private sealed class Addition
        {
            internal PwCustomIcon Icon;
            internal string Name;
            internal DateTime Modified;
        }

        private readonly List<AppliedIconChange> changes = new List<AppliedIconChange>();
        private readonly Dictionary<PwUuid, Addition> additions = new Dictionary<PwUuid, Addition>();
        private Dictionary<PwUuid, DateTime> deletions;
        private readonly Dictionary<PwUuid, byte[]> fingerprints = new Dictionary<PwUuid, byte[]>();

        /// <summary>A duplicate UUID is ambiguous even if one of its images matches.</summary>
        internal static Dictionary<PwUuid, PwCustomIcon> IndexIcons(PwDatabase db)
        {
            var icons = new Dictionary<PwUuid, PwCustomIcon>();
            foreach (PwCustomIcon icon in db.CustomIcons)
            {
                if (icon != null && icon.Uuid != null)
                    icons[icon.Uuid] = icons.ContainsKey(icon.Uuid) ? null : icon;
            }
            return icons;
        }

        internal int SkippedEntries { get; private set; }
        internal int SkippedIcons { get; private set; }

        // Retain one fingerprint per distinct icon, never a PNG copy per entry.
        internal void RememberIcon(PwCustomIcon icon)
        {
            if (icon == null || fingerprints.ContainsKey(icon.Uuid)) return;
            fingerprints.Add(icon.Uuid, Util.HashData(icon.ImageDataPng));
        }

        // Synchronization can clone a custom icon. A unique ID with the same
        // image is sufficient for restoration. Deletion also requires ownership.
        private HashSet<PwUuid> MatchingImages(PwDatabase db)
        {
            var current = IndexIcons(db);
            var matching = new HashSet<PwUuid> { PwUuid.Zero };
            foreach (var original in fingerprints)
            {
                PwCustomIcon icon;
                if (current.TryGetValue(original.Key, out icon) && icon != null &&
                    original.Value.SequenceEqual(Util.HashData(icon.ImageDataPng)))
                    matching.Add(original.Key);
            }
            return matching;
        }

        public static readonly RunChangeSet Empty = new RunChangeSet();

        /// <summary>The database the changes were made in, or null when nothing changed.</summary>
        public PwDatabase Database { get; private set; }
        private PwGroup root;

        /// <summary>Bind changes to the open vault, even when KeePass reuses the database object.</summary>
        internal void MarkModified(PwDatabase db)
        {
            if (Database == null)
            {
                Database = db;
                root = db.RootGroup;
            }
            db.Modified = true;
        }

        internal bool IsCurrent(PwDatabase db)
        {
            return db != null && db == Database && db.IsOpen && db.RootGroup == root;
        }

        public IList<AppliedIconChange> Changes
        {
            get { return changes.AsReadOnly(); }
        }

        public IList<PwUuid> AddedIconUuids
        {
            get { return additions.Keys.ToList().AsReadOnly(); }
        }

        public bool HasChanges
        {
            get { return changes.Count > 0 || additions.Count > 0; }
        }

        internal void RecordChange(AppliedIconChange change)
        {
            if (change == null)
                throw new ArgumentNullException("change");
            if (object.ReferenceEquals(this, Empty))
                throw new InvalidOperationException("The empty change set is read-only.");

            changes.Add(change);
        }

        // KDBX persists whole seconds and deletion wins ties. A re-download
        // reuses the same content ID and must be newer than its last deletion.
        internal DateTime NewIconTime(PwDatabase db, PwUuid id)
        {
            if (deletions == null)
            {
                deletions = new Dictionary<PwUuid, DateTime>();
                foreach (PwDeletedObject record in db.DeletedObjects)
                {
                    DateTime previous;
                    if (!deletions.TryGetValue(record.Uuid, out previous) || record.DeletionTime > previous)
                        deletions[record.Uuid] = record.DeletionTime;
                }
            }

            DateTime now = DateTime.UtcNow;
            DateTime deleted;
            if (deletions.TryGetValue(id, out deleted) &&
                deleted.Ticks / TimeSpan.TicksPerSecond >= now.Ticks / TimeSpan.TicksPerSecond)
                return deleted.AddSeconds(1);
            return now;
        }

        internal void RecordAddedIcon(PwCustomIcon icon, DateTime modified)
        {
            if (icon == null)
                throw new ArgumentNullException("icon");
            if (object.ReferenceEquals(this, Empty))
                throw new InvalidOperationException("The empty change set is read-only.");

            additions[icon.Uuid] = new Addition
            {
                Icon = icon, Name = FaviconDialog.ReadIconName(icon), Modified = modified
            };
        }

        /// <summary>
        /// Restores each changed entry's previous icon, drops the history item
        /// the run created, and removes icons the run added that nothing uses
        /// any more. Entries whose icon was changed again since the run are
        /// left alone. Returns the number of entries restored.
        /// </summary>
        public int Undo(PwDatabase db)
        {
            if (db == null)
                throw new ArgumentNullException("db");

            if (!IsCurrent(db))
                return 0;

            var members = new HashSet<PwEntry>(db.RootGroup.GetEntries(true));
            var matching = MatchingImages(db);
            SkippedEntries = SkippedIcons = 0;
            int restored = 0;
            for (int i = changes.Count - 1; i >= 0; i--)
            {
                AppliedIconChange change = changes[i];
                PwEntry entry = change.Entry;
                if (!members.Contains(entry) || !entry.CustomIconUuid.Equals(change.NewIconUuid))
                {
                    SkippedEntries++;
                    continue;
                }
                if (!matching.Contains(change.NewIconUuid) || !matching.Contains(change.PreviousIconUuid))
                {
                    SkippedIcons++;
                    continue;
                }

                entry.CustomIconUuid = change.PreviousIconUuid;
                if (change.HistoryBackup != null)
                    entry.History.Remove(change.HistoryBackup);

                // A fresh modification time keeps the restored icon winning
                // when this database is later synchronized with a copy that
                // already has the downloaded icon.
                entry.Touch(true, false);
                restored++;
            }

            if (restored > 0) db.Modified = true;
            if (additions.Count > 0) RemoveUnusedAdditions(db);
            changes.Clear();
            additions.Clear();
            fingerprints.Clear();
            deletions = null;
            return restored;
        }

        private void RemoveUnusedAdditions(PwDatabase db)
        {
            // KeePass DeleteCustomIcons also repairs every dangling reference in
            // the vault. Limit this operation to verified additions from this run.
            var matching = MatchingImages(db);
            var inUse = CollectInUseCustomIconUuids(db);
            DateTime now = DateTime.UtcNow;
            int removed = db.CustomIcons.RemoveAll(icon =>
            {
                Addition added;
                if (icon == null || !additions.TryGetValue(icon.Uuid, out added) ||
                    !ReferenceEquals(icon, added.Icon) || !matching.Contains(icon.Uuid) ||
                    added.Name != FaviconDialog.ReadIconName(icon) || inUse.Contains(icon.Uuid))
                    return false;

                // Preserve KeePass synchronization semantics even for a re-download
                // immediately followed by Undo.
                db.DeletedObjects.Add(new PwDeletedObject(icon.Uuid,
                    added.Modified > now ? added.Modified : now));
                return true;
            });
            if (removed > 0) db.Modified = db.UINeedsIconUpdate = true;
        }

        private static HashSet<PwUuid> CollectInUseCustomIconUuids(PwDatabase db)
        {
            var inUse = new HashSet<PwUuid>();
            if (db == null || db.RootGroup == null)
                return inUse;

            if (!db.RootGroup.CustomIconUuid.Equals(PwUuid.Zero))
                inUse.Add(db.RootGroup.CustomIconUuid);

            GroupHandler groupHandler = delegate(PwGroup group)
            {
                if (!group.CustomIconUuid.Equals(PwUuid.Zero))
                    inUse.Add(group.CustomIconUuid);
                return true;
            };
            EntryHandler entryHandler = delegate(PwEntry entry)
            {
                if (!entry.CustomIconUuid.Equals(PwUuid.Zero))
                    inUse.Add(entry.CustomIconUuid);

                foreach (PwEntry historyEntry in entry.History)
                {
                    if (!historyEntry.CustomIconUuid.Equals(PwUuid.Zero))
                        inUse.Add(historyEntry.CustomIconUuid);
                }

                return true;
            };

            db.RootGroup.TraverseTree(TraversalMethod.PreOrder, groupHandler, entryHandler);
            return inUse;
        }

        internal static bool IsCustomIconInUse(PwDatabase db, PwUuid iconUuid)
        {
            if (db == null || db.RootGroup == null)
                return false;

            bool inUse = false;
            GroupHandler groupHandler = delegate(PwGroup group)
            {
                if (group.CustomIconUuid.Equals(iconUuid))
                    inUse = true;
                return !inUse;
            };
            EntryHandler entryHandler = delegate(PwEntry entry)
            {
                if (entry.CustomIconUuid.Equals(iconUuid))
                {
                    inUse = true;
                    return false;
                }

                foreach (PwEntry historyEntry in entry.History)
                {
                    if (historyEntry.CustomIconUuid.Equals(iconUuid))
                    {
                        inUse = true;
                        return false;
                    }
                }

                return true;
            };

            if (db.RootGroup.CustomIconUuid.Equals(iconUuid))
                return true;

            db.RootGroup.TraverseTree(TraversalMethod.PreOrder, groupHandler, entryHandler);
            return inUse;
        }
    }
}
