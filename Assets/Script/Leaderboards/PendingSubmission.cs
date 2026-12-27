using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using YARG.Core.Logging;
using YARG.Core.Replays;
using YARG.Core.Song;

namespace YARG.Leaderboards
{
    // Only this manifest and the two immutable files go to disk. Sessions are resolved at send time.
    internal sealed class PendingSubmission
    {
        private const int MAX_MANIFEST_BYTES = 128 * 1024;
        private static readonly JsonSerializerSettings JsonSettings = new() { DateParseHandling = DateParseHandling.None };

        [JsonRequired] public Guid Key { get; private set; }
        [JsonRequired] public SubmissionTarget Target { get; private set; }
        [JsonRequired] public Guid[] Profiles { get; private set; }
        [JsonRequired] public string SongHash { get; private set; }
        [JsonRequired] public int ReplayLength { get; private set; }
        [JsonRequired] public int ChartLength { get; private set; }
        [JsonProperty] public string GameVersion { get; private set; }
        [JsonProperty] public SongDisplayMetadata Metadata { get; private set; }
        [JsonProperty] public int Failures { get; private set; }
        [JsonProperty] public DateTimeOffset RetryAt { get; private set; }

        private string _directory;
        private string Manifest => Path.Combine(_directory, "attempt.json");

        internal static void Save(string root, IReadOnlyList<Guid> profiles, SubmissionTarget target, ReplaySubmission submission)
        {
            var item = new PendingSubmission
            {
                Key = submission.Key,
                Profiles = profiles.ToArray(),
                Target = target,
                SongHash = submission.SongHash.ToString(),
                GameVersion = submission.GameVersion,
                Metadata = submission.Metadata == null ? null : JsonConvert.DeserializeObject<SongDisplayMetadata>(
                    Encoding.UTF8.GetString(submission.Metadata), JsonSettings),
                ReplayLength = submission.Replay.Length,
                ChartLength = submission.ScoringChart.Length,
                _directory = Path.Combine(root, submission.Key.ToString("N") + ".tmp")
            };

            // Publish the entire attempt in one rename. A partial write must never be sent.
            Directory.CreateDirectory(item._directory);
            try
            {
                File.WriteAllBytes(Path.Combine(item._directory, "replay"), submission.Replay);
                File.WriteAllBytes(Path.Combine(item._directory, "chart"), submission.ScoringChart);
                File.WriteAllBytes(item.Manifest, item.Serialize());
                Directory.Move(item._directory, Path.Combine(root, item.Key.ToString("N")));
            }
            finally
            {
                if (Directory.Exists(item._directory))
                {
                    Directory.Delete(item._directory, true);
                }
            }
        }

        private byte[] Serialize()
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(this, JsonSettings));
            if (bytes.Length > MAX_MANIFEST_BYTES)
            {
                throw new InvalidDataException("Leaderboard submission manifest too large.");
            }
            return bytes;
        }

        internal static List<PendingSubmission> Load(string root)
        {
            var items = new List<PendingSubmission>();
            if (!Directory.Exists(root))
            {
                return items;
            }

            foreach (string path in Directory.GetDirectories(root))
            {
                if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var key))
                {
                    continue;
                }
                try
                {
                    string manifest = Path.Combine(path, "attempt.json");
                    if (new FileInfo(manifest).Length > MAX_MANIFEST_BYTES)
                    {
                        throw new InvalidDataException();
                    }
                    var item = JsonConvert.DeserializeObject<PendingSubmission>(File.ReadAllText(manifest), JsonSettings);
                    if (item == null || item.Key != key || item.Profiles.Length is < 1 or > 32 ||
                        item.ReplayLength is < 1 or > ReplaySubmission.MAX_REPLAY_BYTES ||
                        item.ChartLength is < 1 or > ScoringChartIO.MaxBytes ||
                        item.SongHash.Length != HashWrapper.HASH_SIZE_IN_BYTES * 2 || !item.SongHash.All(Uri.IsHexDigit))
                    {
                        throw new InvalidDataException();
                    }
                    item._directory = path;
                    items.Add(item);
                }
                catch (Exception)
                {
                    YargLogger.LogWarning("Skipping an unreadable leaderboard submission.");
                }
            }
            return items;
        }

        internal ReplaySubmission Read()
        {
            byte[] ReadFile(string name, int expected)
            {
                string path = Path.Combine(_directory, name);
                if (new FileInfo(path).Length != expected)
                {
                    throw new InvalidDataException("Incomplete leaderboard submission.");
                }
                return File.ReadAllBytes(path);
            }

            return new ReplaySubmission(Target.Provider, Key, HashWrapper.FromString(SongHash), Target.AccountIds,
                ReadFile("replay", ReplayLength), ReadFile("chart", ChartLength), GameVersion, Metadata);
        }

        internal void Retry(TimeSpan? retryAfter)
        {
            var delay = TimeSpan.FromSeconds(15 * (1 << Math.Min(Failures, 6)));
            if (retryAfter > delay)
            {
                delay = retryAfter.Value;
            }
            Failures++;
            var now = DateTimeOffset.UtcNow;
            RetryAt = delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
            string temp = Manifest + ".tmp";
            File.WriteAllBytes(temp, Serialize());
            File.Replace(temp, Manifest, null);
        }

        internal void Delete() => Directory.Delete(_directory, true);
    }
}
