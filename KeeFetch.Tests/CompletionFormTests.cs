using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using KeeFetch.Batch;
using KeeFetch.IconSelection;
using KeePassLib;
using KeePassLib.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KeeFetch.Tests
{
    [TestClass]
    public class CompletionFormTests
    {
        [TestMethod]
        public void CompletionForm_ShowsHeadlineCountsAndOneRowPerEntryProblemsFirst()
        {
            using (var form = new CompletionForm(SampleResult(false, null, null)))
            {
                Assert.AreEqual("Some icons could not be downloaded",
                    GetField<Label>(form, "lblTitle").Text);
                Assert.AreEqual(
                    "1 of 3 entries updated, 1 without an icon, 1 failed. Balanced profile, " +
                    (7.4).ToString("0.0") + " s.",
                    GetField<Label>(form, "lblSummary").Text);

                ListView list = GetField<ListView>(form, "lstOutcomes");
                Assert.AreEqual(3, list.Items.Count);
                Assert.AreEqual("Network", list.Items[0].Text);
                Assert.AreEqual("Failed", list.Items[0].SubItems[1].Text);
                Assert.AreEqual("Missing", list.Items[1].Text);
                Assert.AreEqual("No icon found", list.Items[1].SubItems[1].Text);
                Assert.AreEqual("Updated", list.Items[2].Text);
                Assert.AreEqual("Icon updated", list.Items[2].SubItems[1].Text);
                Assert.AreEqual("Website", list.Items[2].SubItems[2].Text);
                Assert.AreEqual("example.com", list.Items[2].SubItems[3].Text);
            }
        }

        [TestMethod]
        public void MissingAddresses_AreNeitherFailuresNorRetryCandidates()
        {
            var missing = Outcome("Printer", BatchEntryStatus.InvalidInput);
            var updated = Outcome("Site", BatchEntryStatus.Updated);
            var result = Result(missing);
            Assert.AreEqual("No web addresses to check", CompletionForm.BuildTitle(result));
            Assert.AreEqual("Icons downloaded", CompletionForm.BuildTitle(Result(missing, updated)));
            StringAssert.Contains(CompletionForm.BuildCountsLine(result), "1 without a web address");
            StringAssert.Contains(CompletionForm.BuildSummaryText(result), "Failed: 0");
            using (var form = new CompletionForm(result))
            {
                Assert.IsFalse(GetField<Button>(form, "btnRetry").Enabled);
                Assert.AreEqual("No web address",
                    GetField<ListView>(form, "lstOutcomes").Items[0].SubItems[1].Text);
            }
        }

        [TestMethod]
        public void MixedResults_KeepFailureAndRetryCountsSeparateFromMissingAddresses()
        {
            var result = Result(Outcome("Blank", BatchEntryStatus.InvalidInput),
                Outcome("File", BatchEntryStatus.InvalidInput),
                Outcome("Timeout", BatchEntryStatus.RecoverableError),
                Outcome("Permanent", BatchEntryStatus.RecoverableError, "Unavailable", false),
                Outcome("No icon", BatchEntryStatus.NotFound));
            string summary = CompletionForm.BuildSummaryText(result);
            StringAssert.Contains(summary, "No web address: 2");
            StringAssert.Contains(summary, "Failed: 2");
            StringAssert.Contains(summary, "Can be retried: 2");
            StringAssert.Contains(CompletionForm.BuildCountsLine(result), "2 without a web address, 2 failed");
            Assert.AreEqual("Timeout", result.RetryEntries[0].Strings.ReadSafe(PwDefs.TitleField));
            Assert.AreEqual("No icon", result.RetryEntries[1].Strings.ReadSafe(PwDefs.TitleField));
            using (var form = new CompletionForm(result))
                Assert.AreEqual("&Retry 2 entries", GetField<Button>(form, "btnRetry").Text);
        }

        [TestMethod]
        public void ResultAndSourceColumns_FitLabelsAndHeadersAfterFontAndSizeChanges()
        {
            var result = Result(Outcome("Blank", BatchEntryStatus.InvalidInput),
                Outcome("Missing", BatchEntryStatus.NotFound), Outcome("Site", BatchEntryStatus.Updated),
                new BatchEntryOutcome(new PwEntry(true, true), "Third party", "https://example.com/",
                    BatchEntryStatus.Updated, "twenty-icons", IconTier.SiteCanonical, false, false, 25, ""),
                Outcome("Cancelled", BatchEntryStatus.Cancelled));
            using (var small = new Font("Segoe UI", 9F))
            using (var large = new Font("Segoe UI", 16F))
            using (var form = new CompletionForm(result))
            {
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-4000, -4000);
                form.Show();
                var list = GetField<ListView>(form, "lstOutcomes");
                foreach (Font font in new[] { small, large, small })
                {
                    list.Font = font;
                    form.Size = form.MinimumSize;
                    Application.DoEvents();
                    using (Graphics graphics = list.CreateGraphics())
                    {
                        foreach (ColumnHeader column in list.Columns)
                            Assert.IsTrue(column.Width >= TextRenderer.MeasureText(graphics, column.Text, font).Width,
                                column.Text + " header clipped.");
                        foreach (ListViewItem item in list.Items)
                        {
                            for (int i = 1; i <= 2; i++)
                            {
                                string text = item.SubItems[i].Text;
                                Assert.IsTrue(list.Columns[i].Width >= TextRenderer.MeasureText(graphics, text, font).Width,
                                    text + " clipped at " + font.Size + " pt.");
                            }
                        }
                    }
                    int before = list.Columns[3].Width;
                    form.Width += 150;
                    Application.DoEvents();
                    Assert.IsTrue(list.Columns[3].Width > before);
                }
            }
        }

        [TestMethod]
        public void CompletionForm_TitleDescribesTheRunWithoutJargon()
        {
            Assert.AreEqual("Download cancelled", CompletionForm.BuildTitle(SampleResult(true, null, null)));
            Assert.AreEqual("Icons downloaded", CompletionForm.BuildTitle(CompleteResult()));
            Assert.AreEqual("Nothing to update", CompletionForm.BuildTitle(Result(
                Outcome("Skipped", BatchEntryStatus.Skipped))));
            Assert.AreEqual("No icons were downloaded", CompletionForm.BuildTitle(Result(
                Outcome("Missing", BatchEntryStatus.NotFound))));
        }

        [TestMethod]
        public void CompletionForm_RetryIsEnabledOnlyForEligibleNonCancelledFirstRun()
        {
            using (var eligible = new CompletionForm(SampleResult(false, null, null)))
            using (var cancelled = new CompletionForm(SampleResult(true, null, null)))
            using (var exhausted = new CompletionForm(SampleResult(false, null, null), SampleResult(false, null, null)))
            using (var complete = new CompletionForm(CompleteResult()))
            {
                Assert.IsTrue(GetField<Button>(eligible, "btnRetry").Enabled);
                Assert.AreEqual("&Retry 2 entries", GetField<Button>(eligible, "btnRetry").Text);
                Assert.IsFalse(GetField<Button>(cancelled, "btnRetry").Enabled);
                Assert.IsFalse(GetField<Button>(exhausted, "btnRetry").Enabled);
                Assert.IsFalse(GetField<Button>(complete, "btnRetry").Enabled);
                StringAssert.Contains(GetField<string>(eligible, "summaryText"), "Can be retried: 2");
                StringAssert.Contains(GetField<string>(cancelled, "summaryText"), "Can be retried: 0");
                StringAssert.Contains(GetField<string>(exhausted, "summaryText"), "Can be retried: 0");
                StringAssert.Contains(GetField<Label>(eligible, "lblHint").Text, "Retry asks");
                StringAssert.Contains(GetField<Label>(exhausted, "lblHint").Text, "Export diagnostics");
            }
        }

        [TestMethod]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        [DataRow(false, false)]
        public void Retry_UndoAndHintCoverBothPasses(bool firstChanged, bool retryChanged)
        {
            var first = SampleResult(false, null, Changes(firstChanged));
            var retry = new BatchRunResult(new[] {
                Outcome("Missing", retryChanged ? BatchEntryStatus.Updated : BatchEntryStatus.NotFound)
            }, false, TimeSpan.Zero, "everyday", null, Changes(retryChanged));

            Assert.IsFalse(KeeFetchExt.IsCleanSingleUpdate(retry, first));
            using (var form = new CompletionForm(retry, first))
            {
                bool canUndo = firstChanged || retryChanged;
                Assert.AreEqual(canUndo, GetField<Button>(form, "btnUndo").Enabled);
                Assert.AreEqual(canUndo, GetField<Label>(form, "lblHint").Text.Contains("original download and the retry"));
                InvokeHandler(form, "btnUndo_Click");
                Assert.AreEqual(canUndo ? CompletionAction.Undo : CompletionAction.Close, form.SelectedAction);
            }
        }

        private static RunChangeSet Changes(bool changed)
        {
            var changes = new RunChangeSet();
            if (changed)
                changes.RecordChange(new AppliedIconChange(
                    new PwEntry(true, true), PwUuid.Zero, new PwUuid(true), null));
            return changes;
        }

        [TestMethod]
        public void CompletionForm_UndoIsOfferedOnlyWhenTheRunChangedSomething()
        {
            using (var unchanged = new CompletionForm(SampleResult(false, null, null)))
            using (var changed = new CompletionForm(SampleResult(false, null, Changes(true))))
            {
                Assert.IsFalse(GetField<Button>(unchanged, "btnUndo").Enabled);
                Assert.IsTrue(GetField<Button>(changed, "btnUndo").Enabled);
                StringAssert.Contains(GetField<Label>(changed, "lblHint").Text, "Undo restores");

                InvokeHandler(changed, "btnUndo_Click");

                Assert.AreEqual(CompletionAction.Undo, changed.SelectedAction);
                Assert.AreEqual(DialogResult.OK, changed.DialogResult);
            }
        }

        [TestMethod]
        public void CompletionForm_ExportDiagnosticsRequiresRecordedDiagnostics()
        {
            var diagnostics = new DiagnosticsReport(new[] { "[#1] url=https://example.com/" }, null, null);

            using (var available = new CompletionForm(SampleResult(false, diagnostics, null)))
            using (var unavailable = new CompletionForm(SampleResult(false, null, null)))
            {
                Assert.IsTrue(GetField<Button>(available, "btnExportDiagnostics").Enabled);
                Assert.IsFalse(GetField<Button>(unavailable, "btnExportDiagnostics").Enabled);
            }
        }

        [TestMethod]
        public void CompletionForm_ButtonsStayVisibleWhenTheWindowIsNarrowAtHighDpi()
        {
            // A small screen caps the window width, so at 200% the buttons
            // cannot share one row; the main actions must move to a second
            // row instead of being pushed past the window's left edge.
            using (var form = new CompletionForm(SampleResult(false, null, null)))
            {
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(-4000, -4000);
                form.Scale(new System.Drawing.SizeF(2F, 2F));
                form.MinimumSize = System.Drawing.Size.Empty;
                form.Show();
                form.ClientSize = new System.Drawing.Size(1000, form.ClientSize.Height);
                Application.DoEvents();

                foreach (string name in new[] { "btnClose", "btnUndo", "btnRetry",
                    "btnExportDiagnostics", "btnCopySummary" })
                {
                    Button button = GetField<Button>(form, name);
                    Control parent = button.Parent;
                    Assert.IsTrue(button.Left >= 0 &&
                        button.Right <= parent.ClientSize.Width + 2,
                        name + " escaped " + parent.Name + ": " + button.Bounds +
                        " in " + parent.ClientSize + ".");
                    Control row = parent.Parent;
                    Assert.IsTrue(parent.Left >= 0 &&
                        parent.Right <= row.ClientSize.Width + 2,
                        parent.Name + " escaped " + row.Name + ": " + parent.Bounds +
                        " in " + row.ClientSize + ".");
                }
            }
        }

        [TestMethod]
        public void BuildSummaryText_IsDeterministicPlainText()
        {
            string summary = CompletionForm.BuildSummaryText(
                SampleResult(false, null, null));

            Assert.AreEqual(
                "KeeFetch download summary" + Environment.NewLine +
                "Profile: Balanced" + Environment.NewLine +
                "Time: " + (7.4).ToString("0.0") + " s" + Environment.NewLine +
                "Entries: 3" + Environment.NewLine +
                "Updated: 1" + Environment.NewLine +
                "Skipped: 0" + Environment.NewLine +
                "No icon found: 1" + Environment.NewLine +
                "No web address: 0" + Environment.NewLine +
                "Failed: 1" + Environment.NewLine +
                "Cancelled: 0" + Environment.NewLine +
                "Can be retried: 2",
                summary);
        }

        [TestMethod]
        public void FormatElapsed_UsesShortHumanUnits()
        {
            Assert.AreEqual((0.4).ToString("0.0") + " s",
                CompletionForm.FormatElapsed(TimeSpan.FromMilliseconds(400)));
            Assert.AreEqual("42 s", CompletionForm.FormatElapsed(TimeSpan.FromSeconds(42)));
            Assert.AreEqual("1 min 5 s", CompletionForm.FormatElapsed(TimeSpan.FromSeconds(65)));
            Assert.AreEqual("1 h 2 min", CompletionForm.FormatElapsed(TimeSpan.FromMinutes(62)));
            Assert.AreEqual((0.0).ToString("0.0") + " s",
                CompletionForm.FormatElapsed(TimeSpan.FromSeconds(-1)));
        }

        [TestMethod]
        public void DescribeDetails_KeepsTechnicalProviderSummariesOutOfTheList()
        {
            BatchEntryOutcome notFound = Outcome("Missing", BatchEntryStatus.NotFound,
                "total=1; rejected=1; selected=none", false);
            BatchEntryOutcome timedOut = Outcome("Slow", BatchEntryStatus.RecoverableError,
                "total=2; timeout", true);
            BatchEntryOutcome exception = Outcome("Broken", BatchEntryStatus.RecoverableError,
                "The remote name could not be resolved.", false);

            Assert.AreEqual("None of the icon sources returned a usable icon.",
                CompletionForm.DescribeDetails(notFound));
            Assert.AreEqual("A request timed out or failed. Retrying may help.",
                CompletionForm.DescribeDetails(timedOut));
            Assert.AreEqual("The remote name could not be resolved.",
                CompletionForm.DescribeDetails(exception));
        }

        [TestMethod]
        public void CompletionForm_CloseIsDefaultAndRetryReturnsExplicitAction()
        {
            using (var form = new CompletionForm(SampleResult(false, null, null)))
            {
                Button close = GetField<Button>(form, "btnClose");
                Button retry = GetField<Button>(form, "btnRetry");

                Assert.AreEqual(CompletionAction.Close, form.SelectedAction);
                Assert.AreSame(close, form.AcceptButton);
                Assert.AreSame(close, form.CancelButton);
                Assert.AreEqual(DialogResult.Cancel, close.DialogResult);
                Assert.IsFalse(string.IsNullOrWhiteSpace(close.AccessibleName));
                Assert.IsFalse(string.IsNullOrWhiteSpace(retry.AccessibleName));
                // Voice control finds buttons by their visible text, and
                // screen readers read the summary itself.
                Assert.AreEqual(retry.Text.Replace("&", string.Empty), retry.AccessibleName);
                Label summary = GetField<Label>(form, "lblSummary");
                Assert.AreEqual(summary.Text, summary.AccessibilityObject.Name);

                InvokeHandler(form, "btnRetry_Click");

                Assert.AreEqual(CompletionAction.RetryEligible, form.SelectedAction);
                Assert.AreEqual(DialogResult.OK, form.DialogResult);
            }
        }

        [TestMethod]
        public void CompletionForm_IsFontScaledAccessibleAndContainedAtMinimumSize()
        {
            using (var form = new CompletionForm(SampleResult(false, null, null)))
            {
                Assert.AreEqual(AutoScaleMode.Font, form.AutoScaleMode);
                Assert.AreEqual(FormBorderStyle.Sizable, form.FormBorderStyle);
                Assert.IsFalse(form.MaximizeBox);
                Assert.IsTrue(form.MinimumSize.Width >= 600);
                Assert.IsTrue(form.MinimumSize.Height >= 400);

                form.Size = form.MinimumSize;
                form.Show();

                foreach (string fieldName in new[]
                {
                    "btnExportDiagnostics", "btnCopySummary", "btnRetry", "btnUndo", "btnClose"
                })
                {
                    Button button = GetField<Button>(form, fieldName);
                    Assert.IsFalse(string.IsNullOrWhiteSpace(button.AccessibleName));
                    System.Drawing.Rectangle bounds = form.RectangleToClient(
                        button.RectangleToScreen(button.ClientRectangle));
                    Assert.IsTrue(bounds.Left >= 0, fieldName + " starts outside the form.");
                    Assert.IsTrue(bounds.Right <= form.ClientSize.Width, fieldName + " is cut off.");
                    Assert.IsTrue(bounds.Bottom <= form.ClientSize.Height, fieldName + " is cut off.");
                }
            }
        }

        private static BatchRunResult SampleResult(bool wasCancelled,
            DiagnosticsReport diagnostics, RunChangeSet changes)
        {
            return new BatchRunResult(
                new[]
                {
                    Outcome("Updated", BatchEntryStatus.Updated),
                    Outcome("Missing", BatchEntryStatus.NotFound),
                    Outcome("Network", BatchEntryStatus.RecoverableError)
                },
                wasCancelled,
                TimeSpan.FromMilliseconds(7400),
                "everyday",
                diagnostics,
                changes);
        }

        private static BatchRunResult CompleteResult()
        {
            return Result(Outcome("Updated", BatchEntryStatus.Updated));
        }

        private static BatchRunResult Result(params BatchEntryOutcome[] outcomes)
        {
            return new BatchRunResult(outcomes, false, TimeSpan.FromSeconds(1), "privacy", null, null);
        }

        private static BatchEntryOutcome Outcome(string title, BatchEntryStatus status)
        {
            return Outcome(title, status, status.ToString(), status == BatchEntryStatus.RecoverableError);
        }

        private static BatchEntryOutcome Outcome(string title, BatchEntryStatus status,
            string diagnostic, bool recoverable)
        {
            var entry = new PwEntry(true, true);
            entry.Strings.Set(PwDefs.TitleField, new ProtectedString(false, title));
            return new BatchEntryOutcome(
                entry,
                title,
                "https://example.com/",
                status,
                "direct-site",
                IconTier.SiteCanonical,
                false,
                recoverable,
                25,
                diagnostic);
        }

        private static T GetField<T>(CompletionForm form, string name) where T : class
        {
            FieldInfo field = typeof(CompletionForm).GetField(
                name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Missing field " + name + ".");
            T value = field.GetValue(form) as T;
            Assert.IsNotNull(value, name + " was not a " + typeof(T).Name + ".");
            return value;
        }

        private static void InvokeHandler(CompletionForm form, string name)
        {
            MethodInfo handler = typeof(CompletionForm).GetMethod(
                name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(handler, "Missing handler " + name + ".");
            handler.Invoke(form, new object[] { form, EventArgs.Empty });
        }
    }
}
