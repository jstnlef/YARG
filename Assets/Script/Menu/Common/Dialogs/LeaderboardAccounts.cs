using System;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using YARG.Core.Game;
using YARG.Core.Logging;
using YARG.Leaderboards;
using YARG.Localization;
using YARG.Menu.Data;
using YARG.Menu.Persistent;
using YARG.Player;
using YARG.Settings;

namespace YARG.Menu.Dialogs
{
    public static class LeaderboardAccounts
    {
        private const string KEYS = "Settings.Leaderboards";
        private static LeaderboardSettings Providers => SettingsManager.Settings.Leaderboards;
        private static DialogManager Dialogs => DialogManager.Instance;

        public static bool CanLink(YargProfile profile) => !profile.IsBot && !PlayerContainer.IsGuestProfile(profile);

        public static void ShowForProfile(YargProfile profile)
        {
            if (Providers.OfficialProvider == null && Providers.CustomProviders.Count == 0)
            {
                Dialogs.ShowMessage(Localize.Key(KEYS, "Accounts"), Localize.Key(KEYS, "NoProviders"));
                return;
            }

            var list = Dialogs.ShowList(Localize.KeyFormat((KEYS, "ProfileAccounts"), profile.Name));
            list.Title.richText = false;
            if (Providers.OfficialProvider != null)
            {
                AddAccount(list, Providers.OfficialProvider, profile, Localize.Key(KEYS, "Official"));
            }
            foreach (var provider in Providers.CustomProviders)
            {
                AddAccount(list, provider.Key, profile, provider.Value);
            }
        }

        public static void ShowForProvider(Uri provider)
        {
            var profiles = PlayerContainer.Profiles.Where(CanLink).ToList();
            if (profiles.Count == 0)
            {
                Dialogs.ShowMessage(Localize.Key(KEYS, "Accounts"), Localize.Key(KEYS, "NoProfiles"));
                return;
            }

            var list = Dialogs.ShowList(provider.AbsoluteUri);
            list.Title.richText = false;
            foreach (var profile in profiles)
            {
                AddAccount(list, provider, profile, profile.Name);
            }
        }

        private static void AddAccount(ListDialog list, Uri provider, YargProfile profile, string label)
        {
            var link = Providers.FindLink(provider, profile.Id);
            string status = link?.Account.DisplayName ?? Localize.Key(KEYS, "NotLinked");
            if (link != null && link.RequiresSignIn)
            {
                status = Localize.KeyFormat((KEYS, "RenewAccount"), status);
            }
            if (link != null)
            {
                status += " • " + Localize.Key(KEYS, "Submit" + link.Submissions);
                if (link.PublishReplays)
                {
                    status += " • " + Localize.Key(KEYS, "PublicReplays");
                }
            }
            list.AddListButton($"{label} • {status}", () =>
            {
                Dialogs.ClearDialog();
                ManageAsync(provider, profile, link).Forget();
            }, closeOnClick: false).Text.richText = false;
        }

        private static void AddSubmissionButton(MessageDialog dialog, YargProfile profile, LeaderboardLink link)
        {
            dialog.AddDialogButton(KEYS + ".Submissions", MenuData.Colors.BrightButton, () =>
            {
                Dialogs.ClearDialog();
                string current = Localize.Key(KEYS, "Submit" + link.Submissions);
                string message = Localize.KeyFormat((KEYS, "SubmissionConsent"), link.Account.DisplayName,
                    link.Provider.AbsoluteUri, current);
                var choices = Dialogs.ShowMessage(profile.Name, message);
                choices.Title.richText = choices.Message.richText = false;
                AddChoice(SubmissionMode.Off);
                AddChoice(SubmissionMode.Ask);
                AddChoice(SubmissionMode.Automatic);
                if (link.Submissions != SubmissionMode.Off)
                {
                    choices.AddDialogButton(KEYS + ".ReplaySharing", MenuData.Colors.BrightButton, () =>
                    {
                        Dialogs.ClearDialog();
                        ShowReplaySharing(profile, link);
                    });
                }

                void AddChoice(SubmissionMode mode)
                {
                    if (link.Submissions == mode)
                    {
                        return;
                    }
                    choices.AddDialogButton(KEYS + ".Submit" + mode, MenuData.Colors.BrightButton, () =>
                    {
                        link.Submissions = mode;
                        SettingsManager.SaveSettings();
                        Dialogs.ClearDialog();
                    });
                }
            });
        }

        private static void ShowReplaySharing(YargProfile profile, LeaderboardLink link)
        {
            bool publish = !link.PublishReplays;
            string message = Localize.KeyFormat((KEYS, publish ? "AllowDownloadsPrompt" : "StopDownloadsPrompt"),
                link.Account.DisplayName, link.Provider.AbsoluteUri);
            var dialog = Dialogs.ShowMessage(profile.Name, message);
            dialog.Title.richText = dialog.Message.richText = false;
            dialog.AddDialogButton(KEYS + (publish ? ".AllowDownloads" : ".StopDownloads"), MenuData.Colors.BrightButton, () =>
            {
                link.PublishReplays = publish;
                SettingsManager.SaveSettings();
                Dialogs.ClearDialog();
            });
        }

        private static async UniTask ManageAsync(Uri provider, YargProfile profile, LeaderboardLink link)
        {
            var dialog = Dialogs.ShowMessage(profile.Name, Localize.Key(KEYS, "Testing"));
            dialog.Title.richText = dialog.Message.richText = false;
            var token = dialog.destroyCancellationToken;
            string details = link == null ? provider.AbsoluteUri : $"{provider.AbsoluteUri}\n{link.Account.DisplayName}";

            void ShowUnavailable(string reason)
            {
                if (!dialog.IsOpen)
                {
                    return;
                }
                dialog.Message.text = $"{details}\n\n{reason}";
                if (link != null)
                {
                    dialog.AddDialogButton(KEYS + ".Unlink", MenuData.Colors.CancelButton, () => Unlink(link));
                }
            }

            // Consent is local and can be revoked even when a provider is unreachable.
            if (link != null)
            {
                AddSubmissionButton(dialog, profile, link);
            }
            if (GlobalVariables.OfflineMode)
            {
                ShowUnavailable(Localize.Key(KEYS, "OfflineMode"));
                return;
            }

            try
            {
                using var client = await LeaderboardClient.ConnectAsync(provider, token);
                if (!dialog.IsOpen)
                {
                    return;
                }
                if (!client.Provider.SupportsAccounts)
                {
                    ShowUnavailable(Localize.Key(KEYS, "NoAccounts"));
                    return;
                }
                if (link != null)
                {
                    var session = await VerifySessionAsync(client, link, token);
                    if (!dialog.IsOpen)
                    {
                        return;
                    }
                    if (session != null)
                    {
                        await ShowSignedInAsync(dialog, client, link, session);
                        return;
                    }

                    ShowUnavailable(Localize.Key(KEYS, "SignInAgain"));
                    if (!await Requested(dialog, "SignIn", MenuData.Colors.ConfirmButton))
                    {
                        return;
                    }
                }

                Dialogs.ClearDialog();
                await SignInForm(client, profile, link);
            }
            catch (OperationCanceledException) when (!dialog.IsOpen)
            {
            }
            catch (Exception e) when (Localize.LeaderboardError(e) is string message)
            {
                ShowUnavailable(message);
            }
        }

        private static async UniTask ShowSignedInAsync(MessageDialog dialog, LeaderboardClient client,
            LeaderboardLink link, LeaderboardSession session)
        {
            string status = Localize.KeyFormat((KEYS, "SignedIn"), session.Account.DisplayName);
            dialog.Message.text = $"{client.BaseAddress.AbsoluteUri}\n\n{status}";
            if (!await Requested(dialog, "SignOut", MenuData.Colors.CancelButton))
            {
                return;
            }

            dialog.ClearButtons();
            dialog.AddDialogButton("Menu.Common.Close", MenuData.Colors.BrightButton, Dialogs.ClearDialog);
            dialog.Message.text = Localize.Key(KEYS, "SigningOut");
            try
            {
                await client.LogoutAsync(session, dialog.destroyCancellationToken);
            }
            catch (ProviderException e) when (e.Code == "session_expired")
            {
                // The provider already discarded this session.
            }
            Providers.Unlink(link);
            SettingsManager.SaveSettings();
            if (dialog.IsOpen)
            {
                Dialogs.ClearDialog();
            }
        }

        private static async UniTask<bool> Requested(MessageDialog dialog, string action, Color color)
        {
            bool requested = false;
            dialog.AddDialogButton(KEYS + "." + action, color, () => requested = true);
            await UniTask.WaitUntil(() => requested || !dialog.IsOpen);
            return dialog.IsOpen && requested;
        }

        private static async UniTask<LeaderboardSession> VerifySessionAsync(LeaderboardClient client, LeaderboardLink link,
            CancellationToken token)
        {
            var session = await Providers.GetSessionAsync(link);
            if (session == null)
            {
                return null;
            }

            try
            {
                string previous = link.Account.DisplayName;
                var account = await client.GetProfileAsync(session, token);
                if (previous != account.DisplayName)
                {
                    SettingsManager.SaveSettings();
                }
                return session;
            }
            catch (ProviderException e) when (e.Code == "session_expired")
            {
                Providers.ForgetSession(link);
                SettingsManager.SaveSettings();
                return null;
            }
        }

        private static async UniTask SignInForm(LeaderboardClient client, YargProfile profile, LeaderboardLink previous)
        {
            int pending = 0;
            LeaderboardProviderDialog form = null;
            form = Dialogs.ShowLeaderboardSignIn(profile.Name, client.BaseAddress,
                previous == null && client.Provider.SupportsAccountRegistration,
                (username, password, register) => Submit(username, password, register).Forget());
            // Keep the client alive until any unclaimed sessions have been revoked.
            await UniTask.WaitUntil(() => !form.IsOpen && pending == 0);

            async UniTask Submit(string username, string password, bool register)
            {
                var token = form.destroyCancellationToken;
                LeaderboardSession unclaimed = null;
                pending++;
                try
                {
                    // Once submitted, let login finish even if the form closes so we can revoke its token.
                    unclaimed = await client.SignInAsync(username, password, register);
                    if (!form.IsOpen)
                    {
                        return;
                    }
                    if (previous != null && previous.Account.AccountId != unclaimed.Account.AccountId)
                    {
                        form.ShowError(Localize.Key(KEYS, "DifferentAccount"));
                        return;
                    }

                    var link = await Providers.LinkAsync(profile.Id, unclaimed, token);
                    unclaimed = null;
                    SettingsManager.SaveSettings();
                    if (form.IsOpen)
                    {
                        Dialogs.ClearDialog();
                        string message = Localize.KeyFormat((KEYS, "SignedIn"), link.Account.DisplayName);
                        if (!link.IsSessionSaved)
                        {
                            message += "\n\n" + Localize.Key(KEYS, "SessionOnly");
                        }
                        var result = Dialogs.ShowMessage(profile.Name, message);
                        result.Title.richText = result.Message.richText = false;
                        AddSubmissionButton(result, profile, link);
                    }
                }
                catch (OperationCanceledException) when (!form.IsOpen)
                {
                }
                catch (Exception e)
                {
                    string message = Localize.LeaderboardError(e);
                    if (message == null)
                    {
                        YargLogger.LogError($"Leaderboard sign-in failed ({e.GetType().Name}).");
                        message = Localize.Key(KEYS, "SignInFailed");
                    }
                    if (form.IsOpen)
                    {
                        form.ShowError(message);
                    }
                }
                finally
                {
                    if (unclaimed != null)
                    {
                        try
                        {
                            await client.LogoutAsync(unclaimed);
                        }
                        catch (Exception e)
                        {
                            // A failed cleanup must not replace the sign-in error or interrupt a retry.
                            YargLogger.LogWarning($"Could not revoke an unused leaderboard session ({e.GetType().Name}).");
                        }
                    }
                    pending--;
                }
            }
        }

        private static void Unlink(LeaderboardLink link)
        {
            Providers.Unlink(link);
            SettingsManager.SaveSettings();
            Dialogs.ClearDialog();
            Dialogs.ShowMessage(Localize.Key(KEYS, "Accounts"), Localize.Key(KEYS, "Unlinked"));
        }
    }
}
