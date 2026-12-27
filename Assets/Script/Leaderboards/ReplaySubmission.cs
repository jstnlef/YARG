using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YARG.Core.Replays;
using YARG.Core.Song;

namespace YARG.Leaderboards
{
    // One attempt at one destination. Keep the original file buffers unchanged across retries.
    public sealed class ReplaySubmission
    {
        public const int MAX_REPLAY_BYTES = 32 * 1024 * 1024;

        public Uri Provider { get; }
        public Guid Key { get; }
        public HashWrapper SongHash { get; }
        public IReadOnlyList<string> AccountIds { get; }

        internal readonly byte[] Replay;
        internal readonly byte[] ScoringChart;
        internal readonly string GameVersion;
        internal readonly byte[] Metadata;

        // Account IDs follow replay slot order. A null slot is an explicit guest.
        public ReplaySubmission(Uri provider, Guid key, HashWrapper songHash, IReadOnlyList<string> accountIds,
            byte[] replay, byte[] scoringChart, string gameVersion = null, SongDisplayMetadata metadata = null)
        {
            if (key == Guid.Empty)
            {
                throw new ArgumentException("A submission requires a stable key.", nameof(key));
            }
            if (accountIds == null || accountIds.Count is < 1 or > 32)
            {
                throw new ArgumentOutOfRangeException(nameof(accountIds));
            }
            var linked = new HashSet<string>();
            foreach (string id in accountIds)
            {
                if (id != null && (string.IsNullOrWhiteSpace(id) || !linked.Add(id)))
                {
                    throw new ArgumentException("Invalid or repeated leaderboard account.", nameof(accountIds));
                }
            }
            if (linked.Count == 0)
            {
                throw new ArgumentException("At least one account must be linked.", nameof(accountIds));
            }
            if (replay == null || replay.Length is 0 or > MAX_REPLAY_BYTES)
            {
                throw new ArgumentOutOfRangeException(nameof(replay));
            }
            if (scoringChart == null || scoringChart.Length is 0 or > ScoringChartIO.MaxBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(scoringChart));
            }
            if (gameVersion != null && Encoding.UTF8.GetByteCount(gameVersion) > 1024)
            {
                throw new ArgumentOutOfRangeException(nameof(gameVersion));
            }

            Provider = LeaderboardSettings.NormalizeAddress(provider);
            Key = key;
            SongHash = songHash;
            AccountIds = Array.AsReadOnly(accountIds.ToArray());
            Replay = replay;
            ScoringChart = scoringChart;
            GameVersion = gameVersion;
            if (metadata != null)
            {
                byte[] json = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(metadata));
                if (json.Length <= 8 * 1024)
                {
                    Metadata = json;
                }
            }
        }

        internal HttpRequestMessage CreateRequest(IReadOnlyList<LeaderboardSession> sessions, bool publishReplay = false)
        {
            if (sessions == null || sessions.Count != AccountIds.Count)
            {
                throw new ArgumentException("Expected one session or guest per replay slot.", nameof(sessions));
            }
            publishReplay &= !AccountIds.Contains(null);
            var participants = new JArray();
            for (int i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session?.Account.AccountId != AccountIds[i])
                {
                    throw new ArgumentException("The original submission roster changed.", nameof(sessions));
                }
                if (session == null)
                {
                    participants.Add(JValue.CreateNull());
                    continue;
                }
                session.ValidateFor(Provider);
                var claim = new JObject { ["accountId"] = AccountIds[i], ["token"] = session.Token };
                if (publishReplay)
                {
                    claim["publishReplay"] = true;
                }
                participants.Add(claim);
            }
            byte[] claims = Encoding.UTF8.GetBytes(participants.ToString(Formatting.None));
            if (claims.Length > 16 * 1024)
            {
                throw new ArgumentOutOfRangeException(nameof(sessions));
            }

            var form = new MultipartFormDataContent();
            form.Add(Part(claims, "application/json"), "participants");
            if (Metadata != null)
            {
                form.Add(Part(Metadata, "application/json"), "songMetadata");
            }
            if (GameVersion != null)
            {
                form.Add(new StringContent(GameVersion), "gameVersion");
            }
            form.Add(Part(Replay, "application/octet-stream"), "replayFile", "attempt.replay");
            form.Add(Part(ScoringChart, "application/octet-stream"), "scoringChart", "scoring.bin");

            var request = new HttpRequestMessage(HttpMethod.Post, "submissions") { Content = form };
            request.Headers.Add("Idempotency-Key", Key.ToString("D"));
            return request;
        }

        private static ByteArrayContent Part(byte[] bytes, string mediaType)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return content;
        }
    }

    [JsonObject(MemberSerialization.OptIn)]
    public sealed class SongDisplayMetadata
    {
        [JsonProperty("album")] public string Album { get; set; }
        [JsonProperty("year")] public string Year { get; set; }
        [JsonProperty("genre")] public string Genre { get; set; }
        [JsonProperty("source")] public string Source { get; set; }
        [JsonProperty("playlist")] public string Playlist { get; set; }

        // SongEntry.Playlist can be a local folder. Only include a known authored label.
        public static SongDisplayMetadata FromSong(SongEntry song, string authoredPlaylist = null) => new()
        {
            Album = song.Album.Original == SongMetadata.DEFAULT_ALBUM ? null : song.Album.Original,
            Year = song.UnmodifiedYear == SongMetadata.DEFAULT_YEAR ? null : song.UnmodifiedYear,
            Genre = song.RawGenre.Length == 0 ? null : song.RawGenre.Original,
            Source = song.Source.Original == SongMetadata.DEFAULT_SOURCE ? null : song.Source.Original,
            Playlist = authoredPlaylist
        };
    }
}
