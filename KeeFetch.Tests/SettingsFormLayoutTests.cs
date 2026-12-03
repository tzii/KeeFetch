using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using KeeFetch.Settings;
using KeePass.App.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KeeFetch.Tests
{
    [TestClass]
    public class SettingsFormLayoutTests
    {
        [TestMethod]
        public void SettingsForm_HostsExactlyFourGuidedPagesWithSharedActionsOutsideTabs()
        {
            using (var form = NewForm())
            {
                TabControl tabs = GetField<TabControl>(form, "tabSettings");
                CollectionAssert.AreEqual(
                    new[] { "Overview", "Downloads", "Providers", "Advanced" },
                    tabs.TabPages.Cast<TabPage>().Select(page => page.Text).ToArray());

                Assert.IsInstanceOfType(tabs.TabPages[0].Controls[0], typeof(OverviewSettingsPage));
                Assert.IsInstanceOfType(tabs.TabPages[1].Controls[0], typeof(DownloadSettingsPage));
                Assert.IsInstanceOfType(tabs.TabPages[2].Controls[0], typeof(ProviderSettingsPage));
                Assert.IsInstanceOfType(tabs.TabPages[3].Controls[0], typeof(AdvancedSettingsPage));

                Button save = GetField<Button>(form, "btnSave");
                Button cancel = GetField<Button>(form, "btnCancel");
                Assert.IsFalse(IsDescendantOf(save, tabs));
                Assert.IsFalse(IsDescendantOf(cancel, tabs));
                Assert.AreSame(save, form.AcceptButton);
                Assert.AreSame(cancel, form.CancelButton);
                Assert.AreEqual(DialogResult.Cancel, cancel.DialogResult);
            }
        }

        [TestMethod]
        public void SettingsForm_UsesResizableAccessibleFontScaledLayout()
        {
            using (var form = NewForm())
            {
                form.CreateControl();
                form.PerformLayout();

                Assert.AreEqual(AutoScaleMode.Font, form.AutoScaleMode);
                Assert.AreEqual(FormBorderStyle.Sizable, form.FormBorderStyle);
                Assert.IsTrue(form.MinimumSize.Width >= 640);
                Assert.IsTrue(form.MinimumSize.Height >= 480);

                TabControl tabs = GetField<TabControl>(form, "tabSettings");
                Button save = GetField<Button>(form, "btnSave");
                Button cancel = GetField<Button>(form, "btnCancel");
                Assert.IsFalse(string.IsNullOrWhiteSpace(tabs.AccessibleName));
                Assert.IsFalse(string.IsNullOrWhiteSpace(save.AccessibleName));
                Assert.IsFalse(string.IsNullOrWhiteSpace(cancel.AccessibleName));
                Assert.IsTrue(tabs.Right <= form.ClientSize.Width);
                Assert.IsTrue(cancel.Bottom <= form.ClientSize.Height);
            }
        }

        [TestMethod]
        [DataRow(1.0f)]
        [DataRow(1.5f)]
        public void SettingsForm_PrefixFillsItsColumnAtMinimumWindowSize(float scale)
        {
            using (var form = NewForm())
            {
                TabPage page = ShowPageAtMinimumSize(form, "tabDownloads", scale);
                TextBox prefix = Find<TextBox>(page, "txtIconNamePrefix");
                var table = (TableLayoutPanel)prefix.Parent;
                int columnWidth = table.GetColumnWidths()[table.GetColumn(prefix)];
                Assert.AreEqual(columnWidth - prefix.Margin.Horizontal, prefix.Width,
                    "The prefix editor must expand to the available column width.");
                Assert.IsTrue(prefix.ClientSize.Width >= TextRenderer.MeasureText(prefix.Text, prefix.Font).Width,
                    "The default icon name prefix must fit when the Downloads tab opens.");
                Assert.IsTrue(prefix.Parent.DisplayRectangle.Contains(prefix.Bounds));
            }
        }

        [TestMethod]
        [DataRow(1.0f)]
        [DataRow(1.5f)]
        public void SettingsForm_TimeoutValueFitsAtMinimumWindowSize(float scale)
        {
            using (var form = NewForm())
            {
                TabPage page = ShowPageAtMinimumSize(form, "tabAdvanced", scale);
                NumericUpDown timeout = Find<NumericUpDown>(page, "numTimeout");
                TextBox editor = timeout.Controls.OfType<TextBox>().Single();
                Assert.IsTrue(editor.ClientSize.Width >= TextRenderer.MeasureText("60", editor.Font).Width,
                    "The timeout value must fit beside the spinner buttons.");
                Assert.IsTrue(timeout.Parent.DisplayRectangle.Contains(timeout.Bounds));
            }
        }

        [TestMethod]
        public void SettingsForm_SaveKeepsTheRetiredProfileNoticePending()
        {
            var ace = new AceCustomConfig();
            ace.SetString("KeeFetch.FetchProfileId", "max-coverage");
            ace.SetBool("KeeFetch.HasSeenFirstRunDisclosure", true);
            var migrated = new Configuration(ace);
            Assert.AreEqual("everyday", migrated.FetchProfileId);

            using (var form = new SettingsForm(migrated))
            {
                InvokeHandler(form, "btnSave_Click");
                Assert.AreEqual(DialogResult.OK, form.DialogResult);
            }

            Assert.IsFalse(migrated.HasSeenFirstRunDisclosure,
                "The first download must still explain why Precise is gone.");
            Assert.AreEqual("Precise", migrated.RetiredProfileName);

            var regular = new Configuration(new AceCustomConfig());
            using (var form = new SettingsForm(regular))
                InvokeHandler(form, "btnSave_Click");
            Assert.IsTrue(regular.HasSeenFirstRunDisclosure);
        }

        [TestMethod]
        public void SettingsForm_SaveCommitsDraftAndCancelLeavesConfigurationUntouched()
        {
            var saveConfig = new Configuration(new AceCustomConfig());
            using (var form = new SettingsForm(saveConfig))
            {
                OverviewSettingsPage overview = GetField<OverviewSettingsPage>(form, "overviewPage");
                DownloadSettingsPage downloads = GetField<DownloadSettingsPage>(form, "downloadPage");
                ComboBox profiles = Find<ComboBox>(overview, "cmbProfile");
                profiles.SelectedItem = profiles.Items.Cast<ProfileListItem>()
                    .Single(item => item.Id == "privacy");
                Find<CheckBox>(downloads, "chkAutoSave").Checked = true;

                InvokeHandler(form, "btnSave_Click");

                Assert.AreEqual(DialogResult.OK, form.DialogResult);
                Assert.AreEqual("privacy", saveConfig.FetchProfileId);
                Assert.IsTrue(saveConfig.AutoSave);
            }

            var cancelConfig = new Configuration(new AceCustomConfig());
            using (var form = new SettingsForm(cancelConfig))
            {
                DownloadSettingsPage downloads = GetField<DownloadSettingsPage>(form, "downloadPage");
                Find<CheckBox>(downloads, "chkAutoSave").Checked = true;

                InvokeHandler(form, "btnCancel_Click");

                Assert.AreEqual(DialogResult.Cancel, form.DialogResult);
                Assert.IsFalse(cancelConfig.AutoSave);
            }
        }

        [TestMethod]
        public void SettingsForm_ValidationSelectsErrorPageAndShowsAccessibleSummary()
        {
            using (var form = NewForm())
            {
                OverviewSettingsPage overview = GetField<OverviewSettingsPage>(form, "overviewPage");
                ComboBox profiles = Find<ComboBox>(overview, "cmbProfile");
                profiles.SelectedItem = profiles.Items.Cast<ProfileListItem>()
                    .Single(item => item.Id == "custom");
                form.Show();

                var errors = new[]
                {
                    new SettingsValidationError(
                        "advanced", "timeout", "Connection timeout is invalid.")
                };

                MethodInfo showErrors = typeof(SettingsForm).GetMethod(
                    "ShowValidationErrors", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(showErrors);
                showErrors.Invoke(form, new object[] { errors });

                TabControl tabs = GetField<TabControl>(form, "tabSettings");
                Label summary = GetField<Label>(form, "lblValidationSummary");
                AdvancedSettingsPage advanced = GetField<AdvancedSettingsPage>(form, "advancedPage");
                Assert.AreEqual("Advanced", tabs.SelectedTab.Text);
                Assert.IsTrue(summary.Visible);
                StringAssert.Contains(summary.Text, "Connection timeout is invalid.");
                // Screen readers must hear the errors, not a fixed caption.
                StringAssert.Contains(summary.AccessibilityObject.Name, "Connection timeout is invalid.");
                Assert.IsFalse(string.IsNullOrWhiteSpace(summary.AccessibleDescription));
                Assert.IsTrue(Find<NumericUpDown>(advanced, "numTimeout").ContainsFocus);
            }
        }

        [TestMethod]
        public void SettingsForm_SavePersistsAfterCommitAndValidationFailureDoesNot()
        {
            var saveConfig = new Configuration(new AceCustomConfig());
            int persistCount = 0;
            bool appliedAtPersist = false;
            using (var form = new SettingsForm(saveConfig, delegate
            {
                persistCount++;
                appliedAtPersist = saveConfig.AutoSave;
            }))
            {
                DownloadSettingsPage downloads = GetField<DownloadSettingsPage>(form, "downloadPage");
                Find<CheckBox>(downloads, "chkAutoSave").Checked = true;

                InvokeHandler(form, "btnSave_Click");

                Assert.AreEqual(DialogResult.OK, form.DialogResult);
                Assert.AreEqual(1, persistCount,
                    "A successful Save must persist exactly once.");
                Assert.IsTrue(appliedAtPersist,
                    "Persistence must run after the draft is applied to the configuration.");
            }

            int failedPersistCount = 0;
            using (var form = new SettingsForm(new Configuration(new AceCustomConfig()),
                delegate { failedPersistCount++; }))
            {
                OverviewSettingsPage overview = GetField<OverviewSettingsPage>(form, "overviewPage");
                ProviderSettingsPage providers = GetField<ProviderSettingsPage>(form, "providerPage");
                ComboBox profiles = Find<ComboBox>(overview, "cmbProfile");
                profiles.SelectedItem = profiles.Items.Cast<ProfileListItem>()
                    .Single(item => item.Id == "custom");

                CheckedListBox providerList = Find<CheckedListBox>(providers, "clbProviders");
                Assert.IsTrue(providerList.Enabled,
                    "Custom mode must expose the provider list.");
                for (int i = 0; i < providerList.Items.Count; i++)
                    providerList.SetItemChecked(i, false);

                InvokeHandler(form, "btnSave_Click");

                Assert.AreEqual(0, failedPersistCount,
                    "A Save blocked by validation must not persist.");
                Assert.AreNotEqual(DialogResult.OK, form.DialogResult);
            }
        }

        private static SettingsForm NewForm()
        {
            return new SettingsForm(new Configuration(new AceCustomConfig()));
        }

        private static TabPage ShowPageAtMinimumSize(SettingsForm form, string name, float scale)
        {
            form.Scale(new SizeF(scale, scale));
            form.Size = form.MinimumSize;
            form.Show();
            TabControl tabs = GetField<TabControl>(form, "tabSettings");
            tabs.SelectedTab = tabs.TabPages[name];
            return tabs.SelectedTab;
        }

        private static T GetField<T>(SettingsForm form, string name) where T : class
        {
            FieldInfo field = typeof(SettingsForm).GetField(
                name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Missing field " + name + ".");
            T value = field.GetValue(form) as T;
            Assert.IsNotNull(value, name + " was not a " + typeof(T).Name + ".");
            return value;
        }

        private static T Find<T>(Control root, string name) where T : Control
        {
            Control[] matches = root.Controls.Find(name, true);
            Assert.AreEqual(1, matches.Length);
            T control = matches[0] as T;
            Assert.IsNotNull(control);
            return control;
        }

        private static bool IsDescendantOf(Control control, Control ancestor)
        {
            for (Control current = control.Parent; current != null; current = current.Parent)
            {
                if (current == ancestor)
                    return true;
            }
            return false;
        }

        private static void InvokeHandler(SettingsForm form, string name)
        {
            MethodInfo handler = typeof(SettingsForm).GetMethod(
                name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(handler, "Missing handler " + name + ".");
            handler.Invoke(form, new object[] { form, EventArgs.Empty });
        }
    }
}
