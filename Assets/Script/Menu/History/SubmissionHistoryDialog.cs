using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cysharp.Threading.Tasks;
using YARG.Core.Song;
using YARG.Leaderboards;
using YARG.Localization;
using YARG.Menu.Dialogs;
using YARG.Menu.Persistent;
using YARG.Settings;
using YARG.Song;

namespace YARG.Menu.History
{
    internal sealed class SubmissionHistoryDialog : LeaderboardDialog
    {
        private const string KEYS = "Menu.History.Submissions.";
        private const string RESULTS = "Menu.ScoreScreen.Leaderboards.";
        private const int PAGE_SIZE = 20;
        private readonly SubmissionQueue _queue;
        private int _offset;

        private SubmissionHistoryDialog(SubmissionQueue queue) : base(Localize.Key(KEYS + "Title"))
        {
            _queue = queue;
        }

        public static void Open() => new SubmissionHistoryDialog(GlobalVariables.Instance.Submissions).Reload();

        private void Reload() => LoadAsync().Forget();

        private async UniTask LoadAsync()
        {
            string title = Localize.Key(KEYS + "Title");
            Reset(title);
            Label(Localize.Key(KEYS + "Loading"));
            IReadOnlyList<SubmissionHistoryEntry> entries;
            try
            {
                entries = await _queue.HistoryAsync(_offset, PAGE_SIZE + 1);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (_dialog.IsOpen)
                {
                    Reset(title);
                    Label(Localize.Key(KEYS + "Unavailable"));
                    Footer(KEYS + "Refresh", Reload);
                }
                return;
            }

            if (!_dialog.IsOpen)
            {
                return;
            }
            Reset(title);
            Footer(KEYS + "Refresh", Reload);
            if (_offset > 0)
            {
                Footer("Menu.Common.Previous", () =>
                {
                    _offset -= PAGE_SIZE;
                    Reload();
                });
            }
            if (entries.Count > PAGE_SIZE)
            {
                Footer("Menu.Common.Next", () =>
                {
                    _offset += PAGE_SIZE;
                    Reload();
                });
            }
            if (entries.Count == 0)
            {
                Label(Localize.Key(KEYS + "Empty"));
            }
            foreach (var entry in entries.Take(PAGE_SIZE))
            {
                var name = Localize.ProviderName(SettingsManager.Settings.Leaderboards, entry.Provider);
                Choice($"{Summary(entry)}   ·   {name}   ·   {SongName(entry)}   ·   {entry.CreatedAt.LocalDateTime:g}",
                    () => Show(entry));
            }
        }

        private static string SongName(SubmissionHistoryEntry entry)
        {
            if (SongContainer.SongsByHash.TryGetValue(HashWrapper.FromString(entry.SongHash), out var songs))
            {
                return songs[0].Name.Original;
            }
            return Localize.KeyFormat(KEYS + "MissingSong", entry.SongHash.Substring(0, 8));
        }

        private static string Summary(SubmissionHistoryEntry entry)
        {
            if (entry.State != SubmissionState.Completed)
            {
                return Localize.SubmissionLabel(new SubmissionStatus(entry.State, reason: entry.Reason));
            }
            int ranked = entry.Results.Count(result => result.Rank.HasValue);
            if (ranked == 0)
            {
                return Localize.Key(RESULTS + "Declined");
            }
            if (ranked < entry.Results.Count)
            {
                return Localize.Key(RESULTS + "Mixed");
            }
            return ranked == 1 ? Localize.LeaderboardRank(entry.Results[0]) : Localize.KeyFormat(RESULTS + "RankedCount", ranked);
        }

        private void Show(SubmissionHistoryEntry entry)
        {
            Reset(SongName(entry), Reload);
            Label(Localize.ProviderName(SettingsManager.Settings.Leaderboards, entry.Provider) + "   ·   " + entry.Provider.AbsoluteUri);
            Label(entry.CreatedAt.LocalDateTime.ToString("g"));
            if (entry.State == SubmissionState.Completed)
            {
                Label(Localize.Key(KEYS + "Decision"));
                foreach (var result in entry.Results)
                {
                    Label(Localize.SubmissionDetail(result));
                }
                return;
            }

            Label(Summary(entry));
            if (entry.State is SubmissionState.Retrying or SubmissionState.Failed)
            {
                if (entry.Reason != null)
                {
                    Label(Localize.SubmissionReason(entry.Reason));
                }
                if (entry.RetryAt > DateTimeOffset.UtcNow)
                {
                    Label(Localize.KeyFormat(KEYS + "RetryAt", entry.RetryAt.LocalDateTime.ToString("G")));
                }
            }
            if (GlobalVariables.OfflineMode)
            {
                return;
            }
            if (entry.State == SubmissionState.SignInRequired)
            {
                Footer("Settings.Leaderboards.SignIn", () =>
                {
                    DialogManager.Instance.ClearDialog();
                    LeaderboardAccounts.ShowForProvider(entry.Provider);
                });
            }
            else if (entry.CanRetry)
            {
                Footer(KEYS + "Retry", () =>
                {
                    _queue.RequestRetry(entry);
                    Reset(SongName(entry), Reload);
                    Label(Localize.Key(KEYS + "Requested"));
                    Footer(KEYS + "Refresh", Reload);
                });
            }
        }
    }
}
