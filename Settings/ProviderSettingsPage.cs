using System;
using System.Collections.Generic;
using System.Windows.Forms;
using KeeFetch.FetchProfiles;

namespace KeeFetch.Settings
{
    internal sealed partial class ProviderSettingsPage : UserControl
    {
        private bool isLoading;
        private bool isCustom;
        private string profileHint;

        /// <summary>Raised when the user asks to edit providers of a managed profile.</summary>
        public event EventHandler CustomizeRequested;

        public ProviderSettingsPage()
        {
            InitializeComponent();
        }

        public void LoadFromDraft(SettingsDraft draft)
        {
            if (draft == null)
                throw new ArgumentNullException("draft");

            isLoading = true;
            clbProviders.Items.Clear();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string providerId in draft.ProviderOrder)
                AddProvider(draft, providerId, added);
            foreach (ProviderDefinition provider in FetchProfileCatalog.Providers)
                AddProvider(draft, provider.Id, added);

            if (clbProviders.Items.Count > 0)
                clbProviders.SelectedIndex = 0;

            isCustom = string.Equals(draft.ProfileId, "custom", StringComparison.OrdinalIgnoreCase);
            btnProviderReset.Visible = isCustom;
            btnCustomize.Visible = !isCustom;
            profileHint = isCustom
                ? "Check the providers KeeFetch may use. KeeFetch asks every checked provider for each entry, in this order, and keeps the best icon. Third-party services receive the entry's domain."
                : ProfilePresentation.DisplayName(draft.ProfileId) +
                  " uses the checked providers, in this order. Choose Customize to pick your own.";
            isLoading = false;
            SetStrictSameOrigin(draft.StrictSameOrigin);
        }

        internal void SetStrictSameOrigin(bool strict)
        {
            clbProviders.Enabled = isCustom && !strict;
            btnProviderReset.Enabled = isCustom && !strict;
            btnCustomize.Enabled = !strict;
            lblProviderHint.Text = strict
                ? "Strict same-origin mode uses only Direct Site. Your saved provider choices are shown below."
                : profileHint;
            UpdateMoveButtons();
        }

        public void SaveToDraft(SettingsDraft draft)
        {
            if (draft == null)
                throw new ArgumentNullException("draft");
            if (!string.Equals(draft.ProfileId, "custom", StringComparison.OrdinalIgnoreCase))
                return;

            draft.ProviderOrder.Clear();
            for (int i = 0; i < clbProviders.Items.Count; i++)
            {
                ProfileListItem item = clbProviders.Items[i] as ProfileListItem;
                if (item == null)
                    continue;
                draft.ProviderOrder.Add(item.Id);
                draft.SetProviderEnabled(item.Id, clbProviders.GetItemChecked(i));
            }
        }

        public void FocusControl(string controlKey)
        {
            if (string.Equals(controlKey, "provider-order", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(controlKey, "enabled-providers", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(controlKey, "third-party-providers", StringComparison.OrdinalIgnoreCase))
            {
                clbProviders.Focus();
            }
        }

        private void AddProvider(SettingsDraft draft, string providerId, HashSet<string> added)
        {
            ProviderDefinition provider = FetchProfileCatalog.FindProvider(providerId);
            if (provider == null || !added.Add(provider.Id))
                return;

            int index = clbProviders.Items.Add(
                new ProfileListItem(provider.Id, DescribeProvider(provider)));
            clbProviders.SetItemChecked(index, draft.IsProviderEnabled(provider.Id));
        }

        internal static string DescribeProvider(ProviderDefinition provider)
        {
            if (provider == null)
                throw new ArgumentNullException("provider");
            if (provider.Id.Equals("direct-site", StringComparison.OrdinalIgnoreCase))
                return provider.DisplayName + " (the entry's own website)";
            return provider.IsThirdParty
                ? provider.DisplayName + " (third-party service)"
                : provider.DisplayName;
        }

        private void btnCustomize_Click(object sender, EventArgs e)
        {
            EventHandler handler = CustomizeRequested;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        private void btnProviderUp_Click(object sender, EventArgs e)
        {
            MoveSelectedProvider(-1);
        }

        private void btnProviderDown_Click(object sender, EventArgs e)
        {
            MoveSelectedProvider(1);
        }

        private void btnProviderReset_Click(object sender, EventArgs e)
        {
            isLoading = true;
            clbProviders.Items.Clear();
            foreach (ProviderDefinition provider in FetchProfileCatalog.Providers)
            {
                int index = clbProviders.Items.Add(
                    new ProfileListItem(provider.Id, DescribeProvider(provider)));
                clbProviders.SetItemChecked(index, true);
            }
            if (clbProviders.Items.Count > 0)
                clbProviders.SelectedIndex = 0;
            isLoading = false;
            UpdateMoveButtons();
        }

        private void clbProviders_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (!isLoading)
                UpdateMoveButtons();
        }

        private void MoveSelectedProvider(int delta)
        {
            int index = clbProviders.SelectedIndex;
            int newIndex = index + delta;
            if (!isCustom || index < 0 || newIndex < 0 || newIndex >= clbProviders.Items.Count)
                return;

            object item = clbProviders.Items[index];
            bool isChecked = clbProviders.GetItemChecked(index);
            isLoading = true;
            clbProviders.Items.RemoveAt(index);
            clbProviders.Items.Insert(newIndex, item);
            clbProviders.SetItemChecked(newIndex, isChecked);
            clbProviders.SelectedIndex = newIndex;
            isLoading = false;
            UpdateMoveButtons();
        }

        private void UpdateMoveButtons()
        {
            int index = clbProviders.SelectedIndex;
            btnProviderUp.Enabled = clbProviders.Enabled && index > 0;
            btnProviderDown.Enabled = clbProviders.Enabled && index >= 0 && index < clbProviders.Items.Count - 1;
        }
    }
}
