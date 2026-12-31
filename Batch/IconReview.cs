using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using KeePassLib;

namespace KeeFetch.Batch
{
    /// <summary>Entry snapshots shared by immediate and reviewed runs. Only the UI thread reads the vault.</summary>
    internal sealed class IconReview
    {
        internal const int MaxEntries = 5000;
        internal const int MaxBytes = 32 * 1024 * 1024;
        private readonly PwDatabase database;
        private readonly PwGroup root;
        private readonly Item[] items;
        private long bytes;

        /// <summary>Capture the original entry state before any requests start.</summary>
        internal IconReview(PwDatabase db, PwEntry[] entries)
        {
            database = db;
            root = db.RootGroup;
            // Reject foreign objects before reading even their title or resolving references.
            var positions = new Dictionary<PwEntry, uint>();
            foreach (PwGroup group in root.GetGroups(true).Concat(new[] { root }))
            {
                for (uint i = 0; i < group.Entries.UCount; ++i)
                {
                    PwEntry entry = group.Entries.GetAt(i);
                    if (entry.ParentGroup == group) positions[entry] = i;
                }
            }
            var icons = RunChangeSet.IndexIcons(db);
            var fingerprints = new Dictionary<PwUuid, byte[]>();
            items = entries.Select(entry =>
            {
                if (entry == null || !positions.ContainsKey(entry)) return null;
                PwUuid id = entry.CustomIconUuid;
                PwCustomIcon icon;
                byte[] fingerprint;
                if (!fingerprints.TryGetValue(id, out fingerprint) &&
                    icons.TryGetValue(id, out icon) && icon != null)
                    fingerprints[id] = fingerprint = Util.HashData(icon.ImageDataPng);
                return new Item(entry, db, positions[entry], fingerprint);
            }).ToArray();
        }

        /// <summary>Use the captured address on the worker, even during a transient edit.</summary>
        internal Item Snapshot(int index)
        {
            return items[index];
        }

        /// <summary>Charge one normalized image per target, even when many entries share it.</summary>
        internal bool ReserveImage(int length)
        {
            return Interlocked.Add(ref bytes, length) <= MaxBytes;
        }

        /// <summary>Build rows in original order and withhold stale and unchanged entries.</summary>
        internal IList<Item> Prepare(IEnumerable<FaviconDialog.PendingIconUpdate> pending)
        {
            var icons = RunChangeSet.IndexIcons(database);
            foreach (var update in pending)
            {
                Item item = items[update.EntryIndex];
                if (item != null && item.IsCurrent(root, database) && item.MatchesOriginal(icons) &&
                    !update.Entry.CustomIconUuid.Equals(new PwUuid(update.IconHash)))
                    item.Proposal = update;
            }

            var rows = items.Where(item => item != null && item.Proposal != null).ToList();
            // Each target computes a single hash array. Reference equality keeps separate
            // targets distinct even if a provider reused the very same PNG instance.
            foreach (var group in rows.GroupBy(item => item.Proposal.IconHash))
            {
                int count = group.Count();
                foreach (Item item in group)
                    item.AffectedCount = count;
            }
            return rows;
        }

        /// <summary>Revalidate each entry immediately before the guarded write.</summary>
        internal string SkipReason(int index, bool requireApproval = true)
        {
            Item item = items[index];
            if (item == null || !item.IsCurrent(root, database))
                return "Entry changed or was removed during the download or review.";
            if (!requireApproval) return null;
            if (item.Proposal == null)
                return "No icon change to review.";
            return item.Approved ? null : "Excluded during review.";
        }

        /// <summary>Approval belongs to an entry, never to its title, host or shared image.</summary>
        internal sealed class Item
        {
            private readonly PwEntry entry;
            private readonly PwGroup parent;
            private readonly uint position;
            private readonly bool recycled;
            private readonly DateTime modified;
            internal string Title { get; private set; }
            private readonly string url;
            private readonly string resolvedUrl;
            private readonly PwUuid customIcon;
            private readonly byte[] originalFingerprint;
            private readonly PwIcon icon;

            internal FaviconDialog.PendingIconUpdate Proposal { get; set; }
            internal string Address { get { return resolvedUrl ?? url; } }
            internal bool HasCustomIcon { get { return !customIcon.Equals(PwUuid.Zero); } }
            internal bool Approved { get; set; }
            internal int AffectedCount { get; set; }

            internal Item(PwEntry entry, PwDatabase db, uint position, byte[] fingerprint)
            {
                this.entry = entry;
                this.position = position;
                parent = entry.ParentGroup;
                recycled = KeeFetchExt.IsInGroup(parent, db.RecycleBinUuid);
                modified = entry.LastModificationTime;
                Title = entry.Strings.ReadSafe(PwDefs.TitleField);
                url = entry.Strings.ReadSafe(PwDefs.UrlField);
                if (url.Contains("{REF:"))
                    resolvedUrl = Util.ResolveEntryUrl(entry, db);
                customIcon = entry.CustomIconUuid;
                originalFingerprint = fingerprint;
                icon = entry.IconId;
                Approved = true;
            }

            internal bool MatchesOriginal(Dictionary<PwUuid, PwCustomIcon> icons)
            {
                PwCustomIcon current;
                return !HasCustomIcon || (originalFingerprint != null &&
                    icons.TryGetValue(customIcon, out current) && current != null &&
                    originalFingerprint.SequenceEqual(Util.HashData(current.ImageDataPng)));
            }

            // Removal can leave ParentGroup set. Verify the actual links all the way
            // to the selected root, using the original slot for the common case.
            private bool IsMember(PwGroup root)
            {
                if (entry.ParentGroup != parent ||
                    ((position >= parent.Entries.UCount || parent.Entries.GetAt(position) != entry) &&
                        parent.Entries.IndexOf(entry) < 0))
                    return false;
                for (PwGroup group = parent; group != root; group = group.ParentGroup)
                {
                    if (group.ParentGroup == null || group.ParentGroup.Groups.IndexOf(group) < 0)
                        return false;
                }
                return true;
            }

            internal bool IsCurrent(PwGroup root, PwDatabase db)
            {
                return db.RootGroup == root && IsMember(root) &&
                    recycled == KeeFetchExt.IsInGroup(parent, db.RecycleBinUuid) &&
                    entry.LastModificationTime == modified && entry.CustomIconUuid.Equals(customIcon) &&
                    entry.IconId == icon && entry.Strings.ReadSafe(PwDefs.TitleField) == Title &&
                    entry.Strings.ReadSafe(PwDefs.UrlField) == url &&
                    (resolvedUrl == null || Util.ResolveEntryUrl(entry, db) == resolvedUrl);
            }
        }
    }
}
