using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using KeeFetch.Batch;
using KeeFetch.FetchProfiles;
using KeePassLib;

namespace KeeFetch
{
    /// <summary>Review one pair of images at a time, independent of the number of rows.</summary>
    internal sealed class IconReviewForm : Form
    {
        private readonly ListView entries = new ListView();
        private readonly PictureBox before = Preview("Current icon");
        private readonly PictureBox after = Preview("Proposed icon");
        private readonly Button apply = new Button { AutoSize = true, DialogResult = DialogResult.OK };
        private readonly Timer timer = new Timer { Interval = 200 };
        private int approved;

        internal IconReviewForm(IList<IconReview.Item> rows, PwDatabase db, ImageList icons, Func<bool> active)
        {
            Text = "KeeFetch - Review icon changes";
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.Font;
            MinimumSize = new Size(640, 400);
            ClientSize = new Size(820, 500);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12),
                ColumnCount = 1, RowCount = 4 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label { AutoSize = true, Margin = new Padding(3, 3, 3, 10),
                Text = "Select a row to compare icons. Uncheck any entries you want to leave unchanged." }, 0, 0);

            entries.Dock = DockStyle.Fill;
            entries.AccessibleName = "Proposed icon changes";
            entries.View = View.Details;
            entries.CheckBoxes = true;
            entries.FullRowSelect = true;
            entries.HideSelection = false;
            entries.MultiSelect = false;
            entries.Columns.Add("Entry", 195);
            entries.Columns.Add("Site or app", 165);
            entries.Columns.Add("Source", 135);
            entries.Columns.Add("Affected", 78);
            entries.Columns.Add("Group", 180);
            foreach (var row in rows)
            {
                var proposal = row.Proposal;
                var provider = FetchProfileCatalog.FindProvider(proposal.ProviderId);
                var source = provider == null ? proposal.ProviderId : provider.DisplayName;
                var item = new ListViewItem(string.IsNullOrEmpty(proposal.EntryTitle)
                    ? "(untitled)" : proposal.EntryTitle) { Checked = row.Approved, Tag = row };
                item.SubItems.Add(proposal.IconHost);
                item.SubItems.Add(source + (proposal.WasSyntheticFallback ? " (generated)" : ""));
                item.SubItems.Add(row.AffectedCount.ToString());
                item.SubItems.Add(proposal.Entry.ParentGroup.GetFullPath(" / ", true));
                entries.Items.Add(item);
                if (row.Approved) approved++;
            }
            entries.ItemChecked += delegate(object sender, ItemCheckedEventArgs args)
            {
                var row = (IconReview.Item)args.Item.Tag;
                if (row.Approved == args.Item.Checked) return;
                row.Approved = args.Item.Checked;
                approved += row.Approved ? 1 : -1;
                UpdateApply();
            };
            entries.SelectedIndexChanged += delegate
            {
                if (entries.SelectedItems.Count == 0 || !active()) return;
                var row = (IconReview.Item)entries.SelectedItems[0].Tag;
                var entry = row.Proposal.Entry;
                Image current;
                if (entry.CustomIconUuid.Equals(PwUuid.Zero))
                    current = icons.Images[(int)entry.IconId];
                else
                {
                    Image original = db.GetCustomIcon(entry.CustomIconUuid, 64, 64);
                    current = original == null ? null : new Bitmap(original);
                }
                Replace(before, current);
                using (var stream = new MemoryStream(row.Proposal.IconData, false))
                using (var image = Image.FromStream(stream))
                    Replace(after, new Bitmap(image));
            };
            layout.Controls.Add(entries, 0, 1);

            var comparison = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.None };
            comparison.Controls.Add(Caption("Current"));
            comparison.Controls.Add(before);
            comparison.Controls.Add(Caption("Proposed"));
            comparison.Controls.Add(after);
            layout.Controls.Add(comparison, 0, 2);

            var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right };
            var all = new Button { AutoSize = true, Text = "Check &all" };
            var none = new Button { AutoSize = true, Text = "Check &none" };
            var cancel = new Button { AutoSize = true, Text = "Cancel", DialogResult = DialogResult.Cancel };
            all.Click += delegate { SetAll(true); };
            none.Click += delegate { SetAll(false); };
            buttons.Controls.AddRange(new Control[] { all, none, apply, cancel });
            layout.Controls.Add(buttons, 0, 3);
            Controls.Add(layout);
            CancelButton = cancel;
            UpdateApply();
            timer.Tick += delegate { if (!active()) DialogResult = DialogResult.Cancel; };
            Shown += delegate
            {
                timer.Start();
                entries.Items[0].Selected = true;
                entries.Items[0].Focused = true;
                entries.Focus();
            };
        }

        private void UpdateApply()
        {
            apply.Enabled = approved > 0;
            apply.Text = string.Format("&Apply {0} of {1}", approved, entries.Items.Count);
        }

        private void SetAll(bool value)
        {
            entries.BeginUpdate();
            try
            {
                foreach (ListViewItem item in entries.Items)
                    item.Checked = value;
            }
            finally { entries.EndUpdate(); }
        }

        private static Label Caption(string text)
        {
            return new Label { AutoSize = true, Text = text, Anchor = AnchorStyles.Left,
                Margin = new Padding(20, 3, 6, 3) };
        }

        private static PictureBox Preview(string name)
        {
            return new PictureBox { Size = new Size(64, 64), SizeMode = PictureBoxSizeMode.Zoom,
                AccessibleName = name, Margin = new Padding(3, 10, 3, 10) };
        }

        private static void Replace(PictureBox box, Image image)
        {
            var previous = box.Image;
            box.Image = image;
            if (previous != null) previous.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                Replace(before, null);
                Replace(after, null);
            }
            base.Dispose(disposing);
        }
    }
}
