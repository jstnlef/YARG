using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using YARG.Leaderboards;
using YARG.Localization;
using YARG.Menu.Data;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;
using YARG.Menu.Settings;
using Object = UnityEngine.Object;
using Button = YARG.Menu.Settings.SettingsButton.CustomButton;

namespace YARG.Settings.Metadata
{
    public sealed class LeaderboardTab : Tab
    {
        private const string KEYS = "Settings.Leaderboards";
        private static LeaderboardSettings Providers => SettingsManager.Settings.Leaderboards;

        public LeaderboardTab() : base("Leaderboards")
        {
        }

        public override void BuildSettingTab(Transform settingContainer, NavigationGroup navGroup)
        {
            string status = GlobalVariables.OfflineMode ? "OfflineMode" :
                Providers.EnabledProviders.Count == 0 ? "Offline" : "Help";
            AddText(Localize.Key(KEYS, status));
            AddButtons(new[] { new Button("Add", () => DialogManager.Instance.ShowLeaderboardProviderDialog()) });

            if (Providers.OfficialProvider != null)
            {
                AddProvider(Providers.OfficialProvider, Localize.Key(KEYS, "Official"));
            }
            foreach (var provider in Providers.CustomProviders)
            {
                AddProvider(provider.Key, Localize.KeyFormat((KEYS, "Custom"), provider.Value));
            }

            void AddProvider(Uri address, string label)
            {
                bool enabled = Providers.EnabledProviders.Contains(address);
                string title = Localize.KeyFormat((KEYS, enabled ? "Enabled" : "Disabled"), label);
                AddText($"{title}\n{address.AbsoluteUri}");
                var buttons = new List<Button>
                {
                    new(enabled ? "Disable" : "Enable", () =>
                    {
                        Providers.SetEnabled(address, !enabled);
                        SettingsMenu.Instance.RefreshSettingsKeepPosition();
                    })
                };
                if (!GlobalVariables.OfflineMode)
                {
                    buttons.Add(new Button("Test", () => TestConnection(address).Forget()));
                }
                if (address != Providers.OfficialProvider)
                {
                    buttons.Add(new Button("Edit", () => DialogManager.Instance.ShowLeaderboardProviderDialog(address)));
                    buttons.Add(new Button("Remove", () => ConfirmRemove(address)));
                }
                AddButtons(buttons);
            }

            void AddText(string value)
            {
                var row = Object.Instantiate(TextRowPrefab, settingContainer);
                var text = row.GetComponentInChildren<TextMeshProUGUI>();
                text.richText = false;
                text.text = value;
                var rect = (RectTransform) row.transform;
                rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, text.preferredHeight + 24);
            }

            void AddButtons(IEnumerable<Button> buttons)
            {
                var row = Object.Instantiate(ButtonRowPrefab, settingContainer).GetComponent<SettingsButton>();
                row.SetCustomButtons(buttons, localize: true, localizationKey: KEYS);
                navGroup.AddNavigatable(row);
            }
        }

        private static void ConfirmRemove(Uri address)
        {
            var dialogs = DialogManager.Instance;
            var dialog = dialogs.ShowMessage(Localize.Key(KEYS, "ConfirmRemove"),
                $"{Providers.CustomProviders[address]}\n{address.AbsoluteUri}");
            dialog.Message.richText = false;
            dialog.ClearButtons();
            dialog.AddDialogButton("Menu.Common.Cancel", MenuData.Colors.BrightButton, dialogs.ClearDialog);
            dialog.AddDialogButton(KEYS + ".Remove", MenuData.Colors.CancelButton, () =>
            {
                Providers.Remove(address);
                dialogs.ClearDialog();
                SettingsMenu.Instance.RefreshSettingsKeepPosition();
            });
        }

        private static async UniTask TestConnection(Uri address)
        {
            var dialog = DialogManager.Instance.ShowMessage(Localize.Key(KEYS, "Test"), Localize.Key(KEYS, "Testing"));
            dialog.Message.richText = false;
            string result;
            try
            {
                using var client = await LeaderboardClient.ConnectAsync(address, dialog.destroyCancellationToken);
                result = Describe(client.Provider);
            }
            catch (OperationCanceledException) when (!dialog || !dialog.IsOpen)
            {
                return;
            }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException or IOException or
                TimeoutException or ProviderException or HttpRequestException)
            {
                result = e switch
                {
                    NotSupportedException => Localize.Key(KEYS, "Incompatible"),
                    InvalidDataException => Localize.Key(KEYS, "InvalidResponse"),
                    TimeoutException => Localize.Key(KEYS, "Timeout"),
                    ProviderException error => Localize.KeyFormat((KEYS, "Rejected"), (int) error.Status),
                    _ => Localize.Key(KEYS, "Unreachable")
                };
            }
            if (dialog && dialog.IsOpen)
            {
                dialog.Message.text = $"{address.AbsoluteUri}\n\n{result}";
            }
        }

        private static string Describe(ProviderInfo info)
        {
            var features = new List<string>();
            if (info.SupportsLeaderboardRead)
            {
                features.Add(Localize.Key(KEYS, "Read"));
            }
            if (info.SupportsBand)
            {
                features.Add(Localize.Key(KEYS, "Band"));
            }
            if (info.SupportsReplayUpload)
            {
                features.Add(Localize.Key(KEYS, "Upload"));
            }
            if (info.SupportsAccounts)
            {
                features.Add(Localize.Key(KEYS, "Accounts"));
            }
            if (info.SupportsAccountRegistration)
            {
                features.Add(Localize.Key(KEYS, "Registration"));
            }
            string versions = Localize.KeyFormat((KEYS, "Connected"), info.ApiVersion, info.EngineVersion, info.ReplayVersion);
            string supported = features.Count == 0 ? Localize.Key(KEYS, "None") : Localize.List(features);
            return $"{versions}\n{Localize.Key(KEYS, "Features")}\n{supported}";
        }
    }
}
