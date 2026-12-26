using System;
using System.IO;
using System.Net.Http;
using YARG.Leaderboards;

namespace YARG.Localization
{
    public static partial class Localize
    {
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
