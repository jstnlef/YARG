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
            ProviderException provider => KeyFormat("Settings.Leaderboards.Rejected", (int) provider.Status),
            NotSupportedException => Key("Settings.Leaderboards.Incompatible"),
            InvalidDataException => Key("Settings.Leaderboards.InvalidResponse"),
            TimeoutException => Key("Settings.Leaderboards.Timeout"),
            IOException or HttpRequestException => Key("Settings.Leaderboards.Unreachable"),
            _ => null
        };
    }
}
