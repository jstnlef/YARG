using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using YARG.Core;
using YARG.Leaderboards;

namespace YARG.Localization
{
    public static partial class Localize
    {
        private const string RESULTS = "Menu.ScoreScreen.Leaderboards.";

        public static string ProviderName(LeaderboardSettings settings, Uri address) =>
            address == settings.OfficialProvider ? Key("Settings.Leaderboards.Official") :
            settings.CustomProviders.TryGetValue(address, out var name) ? name : address.Host;

        public static string SubmissionLabel(SubmissionStatus status)
        {
            if (status.State == SubmissionState.Queued && GlobalVariables.OfflineMode)
            {
                return Key(RESULTS + "Offline");
            }
            if (status.State == SubmissionState.Declined && status.Reason != null)
            {
                return SubmissionReason(status.Reason);
            }
            return Key(RESULTS + status.State);
        }

        public static string SubmissionReason(string code)
        {
            if (code.Length > 64 || code.Any(char.IsControl))
            {
                return Key(RESULTS + "Declined");
            }
            return LocalizationManager.TryGetLocalizedKey(RESULTS + "Reasons." + code, out var label)
                ? label : code.Replace('_', ' ');
        }

        public static string LeaderboardRank(SubmissionResultSummary result) =>
            KeyFormat(RESULTS + (result.PersonalBest == true ? "NewBest" : "PreviousBest"), result.Rank.Value);

        public static string SubmissionDetail(SubmissionResultSummary result)
        {
            string target = result.Slot is int slot ? KeyFormat(RESULTS + "Player", slot + 1)
                : Instrument.Band.ToLocalizedName();
            if (!result.Rank.HasValue)
            {
                string reasons = List(result.Reasons.Select(SubmissionReason));
                return $"{target}   ·   {Key(RESULTS + "Declined")}   ·   {reasons}";
            }
            if (result.Player != null)
            {
                target += "   ·   " + result.Player;
            }
            string score = result.ExpertPercentage is { } percentage ? $"{percentage:N2}%" :
                KeyFormat("Menu.MusicLibrary.Leaderboards.Score", result.Score.Value);
            return $"{target}   ·   {LeaderboardRank(result)}   ·   {score}";
        }

        public static string LeaderboardError(Exception error) => error switch
        {
            ProviderException { Code: "board_not_found" } => Key("Menu.MusicLibrary.Leaderboards.NoSong"),
            ProviderException { Code: "invalid_board" } => Key("Menu.MusicLibrary.Leaderboards.NoBoard"),
            ProviderException { Code: "invalid_credentials" } => Key("Settings.Leaderboards.WrongCredentials"),
            ProviderException { Code: "invalid_username" } => Key("Settings.Leaderboards.InvalidUsername"),
            ProviderException { Code: "invalid_password" } => Key("Settings.Leaderboards.InvalidPassword"),
            ProviderException { Code: "username_taken" } => Key("Settings.Leaderboards.UsernameTaken"),
            ProviderException { Code: "session_expired" } => Key("Settings.Leaderboards.SignInAgain"),
            ProviderException { Status: System.Net.HttpStatusCode.TooManyRequests } => Key("Settings.Leaderboards.RateLimit"),
            ProviderException provider => KeyFormat("Settings.Leaderboards.Rejected", (int) provider.Status),
            NotSupportedException => Key("Settings.Leaderboards.Incompatible"),
            InvalidDataException => Key("Settings.Leaderboards.InvalidResponse"),
            TimeoutException => Key("Settings.Leaderboards.Timeout"),
            IOException or HttpRequestException => Key("Settings.Leaderboards.Unreachable"),
            _ => null
        };
    }
}
