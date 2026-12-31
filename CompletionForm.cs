using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using KeeFetch.Batch;
using KeeFetch.FetchProfiles;
using KeePassLib.Utility;

namespace KeeFetch
{
    internal enum CompletionAction
    {
        Close,
        RetryEligible,
        Undo
    }

    internal sealed partial class CompletionForm : Form
    {
        private readonly BatchRunResult result;
        private readonly string summaryText;
        private readonly HashSet<string> resultLabels = new HashSet<string>();
        private readonly HashSet<string> sourceLabels = new HashSet<string>();
        private int detailsHeaderWidth;

        public CompletionForm(BatchRunResult result, BatchRunResult firstPass = null)
        {
            if (result == null)
                throw new ArgumentNullException("result");

            this.result = result;
            InitializeComponent();
            UiAssets.PrepareDialog(this);

            SelectedAction = CompletionAction.Close;
            bool retryAllowed = firstPass == null;
            bool hasChanges = result.Changes.HasChanges || (firstPass != null && firstPass.Changes.HasChanges);
            summaryText = BuildSummaryText(result, retryAllowed);
            LoadResult(retryAllowed, hasChanges);
        }

        public CompletionAction SelectedAction { get; private set; }

        private static int AvailableRetryCount(BatchRunResult result, bool retryAllowed)
        {
            return retryAllowed && !result.WasCancelled ? result.RetryEntries.Count : 0;
        }

        internal static string BuildSummaryText(BatchRunResult result, bool retryAllowed = true)
        {
            if (result == null)
                throw new ArgumentNullException("result");

            var lines = new List<string>();
            lines.Add("KeeFetch download summary");
            lines.Add("Profile: " + ProfilePresentation.DisplayName(result.ProfileId));
            lines.Add("Time: " + FormatElapsed(result.Elapsed));
            lines.Add("Entries: " + result.TotalCount);
            lines.Add("Updated: " + result.UpdatedCount);
            lines.Add("Skipped: " + result.SkippedCount);
            lines.Add("No icon found: " + result.NotFoundCount);
            lines.Add("No web address: " + result.InvalidInputCount);
            lines.Add("Failed: " + result.RecoverableErrorCount);
            lines.Add("Cancelled: " + result.CancelledCount);
            lines.Add("Can be retried: " + AvailableRetryCount(result, retryAllowed));
            if (result.WasCancelled)
                lines.Add("The download was cancelled before it finished.");
            return string.Join(Environment.NewLine, lines.ToArray());
        }

        internal static string BuildTitle(BatchRunResult result)
        {
            if (result.WasCancelled)
                return "Download cancelled";
            if (result.RecoverableErrorCount == 0 && result.NotFoundCount == 0)
            {
                if (result.UpdatedCount > 0)
                    return "Icons downloaded";
                return result.InvalidInputCount > 0 ? "No web addresses to check" : "Nothing to update";
            }
            if (result.UpdatedCount == 0)
                return "No icons were downloaded";
            return "Some icons could not be downloaded";
        }

        /// <summary>One line of counts, e.g. "3 of 6 entries updated, 1 skipped, 2 without an icon. Balanced profile, 2.4 s."</summary>
        internal static string BuildCountsLine(BatchRunResult result)
        {
            var parts = new List<string>();
            parts.Add(string.Format("{0} of {1} {2} updated", result.UpdatedCount, result.TotalCount,
                result.TotalCount == 1 ? "entry" : "entries"));
            if (result.SkippedCount > 0)
                parts.Add(result.SkippedCount + " skipped");
            if (result.NotFoundCount > 0)
                parts.Add(result.NotFoundCount + " without an icon");
            if (result.InvalidInputCount > 0)
                parts.Add(result.InvalidInputCount + " without a web address");
            if (result.RecoverableErrorCount > 0)
                parts.Add(result.RecoverableErrorCount + " failed");
            if (result.CancelledCount > 0)
                parts.Add(result.CancelledCount + " not processed");

            return string.Join(", ", parts.ToArray()) + ". " +
                ProfilePresentation.DisplayName(result.ProfileId) + " profile, " +
                FormatElapsed(result.Elapsed) + ".";
        }

        private void LoadResult(bool retryAllowed, bool hasChanges)
        {
            lblTitle.Text = BuildTitle(result);
            lblSummary.Text = BuildCountsLine(result);
            LoadOutcomes();
            Shown += delegate { FitOutcomeColumns(); };
            lstOutcomes.FontChanged += delegate { FitOutcomeColumns(); };
            lstOutcomes.DpiChangedAfterParent += delegate { FitOutcomeColumns(); };
            lstOutcomes.ClientSizeChanged += delegate { FitDetailsColumn(); };

            int retryCount = AvailableRetryCount(result, retryAllowed);
            btnRetry.Visible = retryAllowed;
            btnRetry.Enabled = retryCount > 0;
            btnRetry.Text = retryCount > 0
                ? string.Format("&Retry {0} {1}", retryCount, retryCount == 1 ? "entry" : "entries")
                : "&Retry";
            btnRetry.AccessibleName = btnRetry.Text.Replace("&", string.Empty);

            btnUndo.Enabled = hasChanges;
            btnExportDiagnostics.Enabled = !result.Diagnostics.IsEmpty;
            lblHint.Text = BuildHint(result, retryAllowed, hasChanges);
            UpdateHintWidth();
            Resize += delegate { UpdateHintWidth(); };
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            UpdateButtonRows();
            base.OnLayout(levent);
        }

        private static string BuildHint(BatchRunResult result, bool retryAllowed, bool hasChanges)
        {
            var sentences = new List<string>();
            int retryCount = result.RetryEntries.Count;
            if (result.WasCancelled)
                sentences.Add(result.Changes.HasChanges
                    ? "Icons that were already applied have been kept."
                    : "No icon changes were made in this pass.");
            else if (retryCount > 0 && retryAllowed)
                sentences.Add("Retry asks the icon sources again for entries that failed or had no icon.");
            else if (retryCount > 0)
                sentences.Add("Entries still without an icon may have no icon online. Export diagnostics to see why.");

            if (result.InvalidInputCount > 0)
                sentences.Add("KeeFetch skips blank and non-web addresses.");

            if (hasChanges)
                sentences.Add(retryAllowed
                    ? "Undo restores the icons these entries had before."
                    : "Undo restores icons changed by the original download and the retry.");

            return string.Join(" ", sentences.ToArray());
        }

        private void LoadOutcomes()
        {
            lstOutcomes.BeginUpdate();
            try
            {
                lstOutcomes.Items.Clear();
                resultLabels.Clear();
                sourceLabels.Clear();
                foreach (BatchEntryOutcome outcome in OrderForDisplay(result.Outcomes))
                {
                    var item = new ListViewItem(string.IsNullOrEmpty(outcome.Title) ? "(untitled)" : outcome.Title);
                    string status = DescribeStatus(outcome.Status);
                    resultLabels.Add(status);
                    item.SubItems.Add(status);
                    string source = outcome.Status == BatchEntryStatus.Updated
                        ? DescribeSource(outcome)
                        : string.Empty;
                    if (source.Length > 0)
                        sourceLabels.Add(source);
                    item.SubItems.Add(source);
                    string details = DescribeDetails(outcome);
                    item.SubItems.Add(details);
                    item.ToolTipText = details;
                    item.Tag = outcome;
                    lstOutcomes.Items.Add(item);
                }
            }
            finally
            {
                lstOutcomes.EndUpdate();
            }
        }

        private void FitOutcomeColumns()
        {
            if (!lstOutcomes.IsHandleCreated)
                return;

            // Measure against the list's current display, including after a DPI change.
            using (Graphics graphics = lstOutcomes.CreateGraphics())
            {
                int padding = (int)Math.Ceiling(16 * graphics.DpiX / 96F);
                Func<string, int> measure = text => TextRenderer.MeasureText(graphics, text, lstOutcomes.Font,
                    Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + padding;
                foreach (ColumnHeader column in lstOutcomes.Columns)
                {
                    int headerWidth = measure(column.Text);
                    if (column == colDetails)
                        detailsHeaderWidth = headerWidth;
                    else if (column == colResult || column == colSource)
                    {
                        // The native autosizer can still use the old font during FontChanged.
                        int width = headerWidth;
                        foreach (string label in column == colResult ? resultLabels : sourceLabels)
                            width = Math.Max(width, measure(label));
                        column.Width = width;
                    }
                    else if (column.Width < headerWidth)
                        column.Width = headerWidth;
                }
            }
            FitDetailsColumn();
        }

        private void FitDetailsColumn()
        {
            if (detailsHeaderWidth == 0 || !lstOutcomes.IsHandleCreated)
                return;

            int remaining = lstOutcomes.ClientSize.Width - colEntry.Width - colResult.Width - colSource.Width;
            int width = Math.Max(detailsHeaderWidth, remaining);
            if (colDetails.Width != width)
                colDetails.Width = width;
        }

        /// <summary>Entries that need attention first, then the rest, each group in run order.</summary>
        internal static IList<BatchEntryOutcome> OrderForDisplay(IEnumerable<BatchEntryOutcome> outcomes)
        {
            var ordered = new List<BatchEntryOutcome>();
            foreach (BatchEntryStatus status in new[]
            {
                BatchEntryStatus.RecoverableError,
                BatchEntryStatus.NotFound,
                BatchEntryStatus.InvalidInput,
                BatchEntryStatus.Cancelled,
                BatchEntryStatus.Skipped,
                BatchEntryStatus.Updated
            })
            {
                foreach (BatchEntryOutcome outcome in outcomes)
                {
                    if (outcome.Status == status)
                        ordered.Add(outcome);
                }
            }

            return ordered;
        }

        internal static string DescribeStatus(BatchEntryStatus status)
        {
            switch (status)
            {
                case BatchEntryStatus.Updated: return "Icon updated";
                case BatchEntryStatus.Skipped: return "Skipped";
                case BatchEntryStatus.NotFound: return "No icon found";
                case BatchEntryStatus.RecoverableError: return "Failed";
                case BatchEntryStatus.InvalidInput: return "No web address";
                case BatchEntryStatus.Cancelled: return "Not processed";
                default: return status.ToString();
            }
        }

        private static string DescribeSource(BatchEntryOutcome outcome)
        {
            string source;
            ProviderDefinition provider = FetchProfileCatalog.FindProvider(outcome.ProviderId);
            if (provider == null)
                source = string.IsNullOrEmpty(outcome.ProviderId) ? string.Empty : outcome.ProviderId;
            else if (provider.IsThirdParty)
                source = provider.DisplayName;
            else
                source = "Website";

            return outcome.Synthetic ? source + " (generated)" : source;
        }

        /// <summary>
        /// A plain-language reason for the outcome. Technical provider summaries
        /// stay in the exported diagnostics.
        /// </summary>
        internal static string DescribeDetails(BatchEntryOutcome outcome)
        {
            switch (outcome.Status)
            {
                case BatchEntryStatus.Updated:
                    return HostOf(outcome.ResolvedUrl);
                case BatchEntryStatus.NotFound:
                    return "None of the icon sources returned a usable icon.";
                case BatchEntryStatus.RecoverableError:
                    if (outcome.Recoverable || string.IsNullOrWhiteSpace(outcome.Diagnostic))
                        return "A request timed out or failed. Retrying may help.";
                    return outcome.Diagnostic;
                default:
                    return outcome.Diagnostic ?? string.Empty;
            }
        }

        private static string HostOf(string url)
        {
            Uri uri;
            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri) &&
                !string.IsNullOrEmpty(uri.Host))
            {
                return uri.Host;
            }

            return FaviconDiagnostics.RedactUrl(url);
        }

        internal static string FormatElapsed(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
                elapsed = TimeSpan.Zero;

            if (elapsed.TotalSeconds < 60)
            {
                return elapsed.TotalSeconds.ToString(
                    elapsed.TotalSeconds < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " s";
            }

            if (elapsed.TotalHours < 1)
                return string.Format("{0} min {1} s", (int)elapsed.TotalMinutes, elapsed.Seconds);

            return string.Format("{0} h {1} min", (int)elapsed.TotalHours, elapsed.Minutes);
        }

        private void UpdateHintWidth()
        {
            int available = ClientSize.Width - rootLayout.Padding.Horizontal;
            if (available <= 0)
                return;

            System.Drawing.Size max = new System.Drawing.Size(available, 0);
            lblSummary.MaximumSize = max;
            lblHint.MaximumSize = max;
        }

        private void UpdateButtonRows()
        {
            // When the window is too narrow for every button on one row
            // (a small screen at high scaling caps its width), the main
            // actions move to their own row instead of leaving the window.
            if (buttonLayout == null)
                return;

            int available = ClientSize.Width - rootLayout.Padding.Horizontal -
                buttonLayout.Margin.Horizontal;
            if (available <= 0)
                return;

            int needed = secondaryActions.PreferredSize.Width +
                secondaryActions.Margin.Horizontal +
                primaryActions.PreferredSize.Width +
                primaryActions.Margin.Horizontal;
            bool stacked = needed > available;
            TableLayoutPanelCellPosition target = stacked
                ? new TableLayoutPanelCellPosition(0, 1)
                : new TableLayoutPanelCellPosition(1, 0);
            if (buttonLayout.GetCellPosition(primaryActions).Equals(target))
                return;

            buttonLayout.SuspendLayout();
            buttonLayout.SetColumnSpan(primaryActions, 1);
            buttonLayout.SetCellPosition(primaryActions, target);
            buttonLayout.SetColumnSpan(primaryActions, stacked ? 2 : 1);
            primaryActions.Margin = new Padding(0,
                stacked ? (int)Math.Round(4 * CurrentAutoScaleDimensions.Height / 13F) : 0, 0, 0);
            buttonLayout.ResumeLayout(true);
        }

        private void btnRetry_Click(object sender, EventArgs e)
        {
            if (!btnRetry.Enabled)
                return;

            SelectedAction = CompletionAction.RetryEligible;
            DialogResult = DialogResult.OK;
            Close();
        }

        private void btnUndo_Click(object sender, EventArgs e)
        {
            if (!btnUndo.Enabled)
                return;

            SelectedAction = CompletionAction.Undo;
            DialogResult = DialogResult.OK;
            Close();
        }

        private void btnClose_Click(object sender, EventArgs e)
        {
            SelectedAction = CompletionAction.Close;
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private void btnCopySummary_Click(object sender, EventArgs e)
        {
            try
            {
                Clipboard.SetText(summaryText);
            }
            catch (Exception ex)
            {
                MessageService.ShowInfo("KeeFetch could not copy the summary.", ex.Message);
            }
        }

        private void btnExportDiagnostics_Click(object sender, EventArgs e)
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Title = "Export KeeFetch diagnostics";
                dialog.Filter = "Text log (*.log)|*.log|Spreadsheet (*.csv)|*.csv";
                // No extension, so the chosen file type supplies it.
                dialog.FileName = "KeeFetch-diagnostics";
                dialog.DefaultExt = "log";
                dialog.AddExtension = true;
                dialog.OverwritePrompt = true;
                dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;

                try
                {
                    result.Diagnostics.WriteTo(dialog.FileName);
                    lblHint.Text = "Diagnostics saved to " + dialog.FileName +
                        ". Entries are numbered and web addresses have no credentials or query strings.";
                }
                catch (Exception ex)
                {
                    Logger.Error("ExportDiagnostics", ex);
                    MessageService.ShowWarning("KeeFetch could not save the diagnostics.", ex.Message);
                }
            }
        }
    }
}
