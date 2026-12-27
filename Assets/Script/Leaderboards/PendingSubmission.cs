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

        [JsonRequired] public DateTimeOffset CreatedAt { get; private set; }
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
        [JsonProperty] public DateTimeOffset RetryAfter { get; private set; }
        [JsonProperty] public string FailureCode { get; private set; }

        [JsonProperty] public bool? SentPublishReplay { get; private set; }
        [JsonProperty] public bool ManualRetryOnly { get; private set; }
        [JsonProperty] public bool ConnectionFailed { get; private set; }

        internal bool HasConsent(LeaderboardSettings settings) => Target.HasConsent(settings, Profiles, queued: true);

        internal LeaderboardLink[] Links(LeaderboardSettings settings) => Profiles.Select((id, i) =>
            Target.AccountIds[i] == null ? null : settings.FindLink(Target.Provider, id)).ToArray();

        internal bool Incomplete { get; private set; }

        private string _directory;
        private string ResultPath => Path.Combine(Path.GetDirectoryName(_directory), $"{CreatedAt.UtcDateTime.Ticks:D19}-{Key:N}.result");
        private string Manifest => Path.Combine(_directory, "attempt.json");

        internal static void Save(string root, IReadOnlyList<Guid> profiles, SubmissionTarget target, ReplaySubmission submission)
        {
            var item = new PendingSubmission
            {
                CreatedAt = DateTimeOffset.UtcNow,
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

        internal static List<PendingSubmission> Load(string root, bool forHistory = false)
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
                    if (File.Exists(item.ResultPath))
                    {
                        // The decision made it to disk before an interrupted payload cleanup.
                        if (!forHistory)
                        {
                            item.Delete();
                        }
                        continue;
                    }
                    if (forHistory)
                    {
                        item.Incomplete = !item.HasFile("replay", item.ReplayLength) || !item.HasFile("chart", item.ChartLength);
                    }
                    items.Add(item);
                }
                catch (Exception)
                {
                    YargLogger.LogWarning("Skipping an unreadable leaderboard submission.");
                }
            }
            return items;
        }

        private bool HasFile(string name, int expected)
        {
            var file = new FileInfo(Path.Combine(_directory, name));
            return file.Exists && file.Length == expected;
        }

        internal ReplaySubmission Read()
        {
            byte[] ReadFile(string name, int expected)
            {
                // Preserve transient access errors. Only missing or truncated payloads are irrecoverable.
                if (new FileInfo(Path.Combine(_directory, name)).Length != expected)
                {
                    throw new InvalidDataException("Incomplete leaderboard submission.");
                }
                return File.ReadAllBytes(Path.Combine(_directory, name));
            }

            return new ReplaySubmission(Target.Provider, Key, HashWrapper.FromString(SongHash), Target.AccountIds,
                ReadFile("replay", ReplayLength), ReadFile("chart", ChartLength), GameVersion, Metadata);
        }

        internal void PrepareUpload(bool publishReplay)
        {
            // A lost response or shutdown can leave the provider with a decision for this exact request.
            SentPublishReplay = publishReplay;
            SaveManifest();
        }

        internal void Hold(string failureCode)
        {
            FailureCode = failureCode;
            ManualRetryOnly = true;
            RetryAt = RetryAfter = default;
            ConnectionFailed = false;
            SaveManifest();
        }

        internal void Retry(TimeSpan? retryAfter, string failureCode, bool connectionFailed)
        {
            ManualRetryOnly = false;
            ConnectionFailed = connectionFailed;
            var delay = TimeSpan.FromSeconds(15 * (1 << Math.Min(Failures, 6)));
            var now = DateTimeOffset.UtcNow;
            // Bound a broken provider's Retry-After so it cannot silence the queue indefinitely.
            var limit = TimeSpan.FromHours(24);
            RetryAfter = retryAfter is { } value ? now + (value > limit ? limit : value) : default;
            RetryAt = RetryAfter > now + delay ? RetryAfter : now + delay;
            FailureCode = failureCode;
            Failures++;
            SaveManifest();
        }

        private void SaveManifest()
        {
            string temp = Manifest + ".tmp";
            File.WriteAllBytes(temp, Serialize());
            File.Replace(temp, Manifest, null);
        }

        internal void Finish(SubmissionHistoryEntry entry)
        {
            string temp = Path.Combine(_directory, "result.tmp");
            File.WriteAllText(temp, JsonConvert.SerializeObject(entry));
            File.Move(temp, ResultPath);
            Delete();
        }

        internal void Delete() => Directory.Delete(_directory, true);
    }
}
