using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using KeePassLib;

namespace KeeFetch.Batch
{
    /// <summary>One opt-in review. Only the UI thread reads the vault or changes approval.</summary>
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
            items = entries.Select(entry => entry == null ? null : new Item(entry, db)).ToArray();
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
            var members = Members();
            foreach (var update in pending)
            {
                Item item = items[update.EntryIndex];
                if (item.IsCurrent(members, database) &&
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

        /// <summary>Use object identity so deleting and replacing an entry cannot transfer approval.</summary>
        internal HashSet<PwEntry> Members()
        {
            return new HashSet<PwEntry>(root.GetEntries(true));
        }

        /// <summary>Revalidate after the modal review, immediately before the guarded write.</summary>
        internal string SkipReason(int index, HashSet<PwEntry> members)
        {
            Item item = items[index];
            if (!item.IsCurrent(members, database))
                return "Entry changed or was removed during the download or review.";
            if (item.Proposal == null)
                return "No icon change to review.";
            return item.Approved ? null : "Excluded during review.";
        }

        /// <summary>Approval belongs to an entry, never to its title, host or shared image.</summary>
        internal sealed class Item
        {
            private readonly PwEntry entry;
            private readonly PwGroup parent;
            private readonly bool recycled;
            private readonly DateTime modified;
            internal string Title { get; private set; }
            private readonly string url;
            private readonly string resolvedUrl;
            private readonly PwUuid customIcon;
            private readonly PwIcon icon;

            internal FaviconDialog.PendingIconUpdate Proposal { get; set; }
            internal string Address { get { return resolvedUrl ?? url; } }
            internal bool HasCustomIcon { get { return !customIcon.Equals(PwUuid.Zero); } }
            internal bool Approved { get; set; }
            internal int AffectedCount { get; set; }

            internal Item(PwEntry entry, PwDatabase db)
            {
                this.entry = entry;
                parent = entry.ParentGroup;
                recycled = KeeFetchExt.IsInGroup(parent, db.RecycleBinUuid);
                modified = entry.LastModificationTime;
                Title = entry.Strings.ReadSafe(PwDefs.TitleField);
                url = entry.Strings.ReadSafe(PwDefs.UrlField);
                if (url.Contains("{REF:"))
                    resolvedUrl = Util.ResolveEntryUrl(entry, db);
                customIcon = entry.CustomIconUuid;
                icon = entry.IconId;
                Approved = true;
            }

            internal bool IsCurrent(HashSet<PwEntry> members, PwDatabase db)
            {
                return members.Contains(entry) && entry.ParentGroup == parent &&
                    recycled == KeeFetchExt.IsInGroup(parent, db.RecycleBinUuid) &&
                    entry.LastModificationTime == modified && entry.CustomIconUuid.Equals(customIcon) &&
                    entry.IconId == icon && entry.Strings.ReadSafe(PwDefs.TitleField) == Title &&
                    entry.Strings.ReadSafe(PwDefs.UrlField) == url &&
                    (resolvedUrl == null || Util.ResolveEntryUrl(entry, db) == resolvedUrl);
            }
        }
    }
}
