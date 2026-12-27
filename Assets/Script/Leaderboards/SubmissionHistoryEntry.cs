using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using YARG.Core.Logging;
using YARG.Core.Song;

namespace YARG.Leaderboards
{
    // The local record describes the decision at submission time. Only the queue can supply upload data.
    public sealed class SubmissionHistoryEntry
    {
        [JsonRequired] public Guid Key { get; private set; }
        [JsonRequired] public DateTimeOffset CreatedAt { get; private set; }
        [JsonRequired] public Uri Provider { get; private set; }
        [JsonRequired] public string SongHash { get; private set; }
        [JsonRequired] public SubmissionState State { get; private set; }
        [JsonProperty] public string Reason { get; private set; }
        [JsonProperty] public string SubmissionId { get; private set; }
        [JsonProperty] public IReadOnlyList<SubmissionResultSummary> Results { get; private set; }
        [JsonIgnore] public DateTimeOffset RetryAt { get; private set; }
        [JsonIgnore] public bool CanRetry { get; private set; }

        [JsonConstructor]
        private SubmissionHistoryEntry() { }

        internal SubmissionHistoryEntry(PendingSubmission item, SubmissionState state, string reason = null,
            SubmissionReceipt receipt = null)
        {
            Key = item.Key;
            CreatedAt = item.CreatedAt;
            Provider = item.Target.Provider;
            SongHash = item.SongHash;
            State = state;
            Reason = reason;
            SubmissionId = receipt?.SubmissionId;
            Results = receipt?.Results.Select(result => new SubmissionResultSummary(result)).ToArray();
        }

        internal static SubmissionHistoryEntry Pending(PendingSubmission item, LeaderboardSettings settings,
            DateTimeOffset providerDelay, bool uploading)
        {
            var state = SubmissionState.Queued;
            if (!item.HasConsent(settings))
            {
                state = SubmissionState.Skipped;
            }
            else if (item.Incomplete)
            {
                state = SubmissionState.Failed;
            }
            else if (uploading)
            {
                state = SubmissionState.Uploading;
            }
            else if (item.Links(settings).Any(link => link?.RequiresSignIn == true))
            {
                state = SubmissionState.SignInRequired;
            }
            else if (item.ManualRetryOnly)
            {
                state = SubmissionState.Failed;
            }
            else if (item.Failures > 0 || providerDelay > DateTimeOffset.UtcNow)
            {
                state = SubmissionState.Retrying;
            }

            return new SubmissionHistoryEntry(item, state, item.FailureCode)
            {
                RetryAt = item.RetryAt > providerDelay ? item.RetryAt : providerDelay,
                CanRetry = providerDelay <= DateTimeOffset.UtcNow &&
                    (state is SubmissionState.Queued or SubmissionState.Retrying || state == SubmissionState.Failed && !item.Incomplete)
            };
        }

        internal static IEnumerable<SubmissionHistoryEntry> Read(string root, int skip, int count)
        {
            if (!Directory.Exists(root))
            {
                yield break;
            }

            var files = Directory.GetFiles(root, "*.result").OrderByDescending(p => p, StringComparer.Ordinal);
            foreach (string path in files.Skip(skip).Take(count))
            {
                SubmissionHistoryEntry entry;
                try
                {
                    entry = JsonConvert.DeserializeObject<SubmissionHistoryEntry>(File.ReadAllText(path),
                        new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
                    if (entry == null || !entry.Provider.IsAbsoluteUri || entry.SongHash.Length != 2 * HashWrapper.HASH_SIZE_IN_BYTES ||
                        !entry.SongHash.All(Uri.IsHexDigit) || entry.State is not (SubmissionState.Completed or SubmissionState.Declined or SubmissionState.Failed) ||
                        entry.State == SubmissionState.Completed && (entry.Results is not { Count: > 0 } ||
                            entry.Results.Any(result => !result.IsValid())))
                    {
                        throw new InvalidDataException();
                    }
                }
                catch (Exception)
                {
                    YargLogger.LogWarning("Skipping an unreadable leaderboard result.");
                    continue;
                }
                yield return entry;
            }
        }
    }

    public struct SubmissionResultSummary
    {
        [JsonProperty] public int? Slot { get; private set; }
        [JsonProperty] public IReadOnlyList<string> Reasons { get; private set; }
        [JsonProperty] public bool? PersonalBest { get; private set; }
        [JsonProperty] public string Player { get; private set; }
        [JsonProperty] public int? Rank { get; private set; }
        [JsonProperty] public long? Score { get; private set; }
        [JsonProperty] public double? ExpertPercentage { get; private set; }

        public SubmissionResultSummary(SubmissionResult result)
        {
            // A slot identifies the performance. Credit and the ranked score come from the returned standing.
            Slot = result.Slot;
            Reasons = result.Reasons;
            PersonalBest = result.PersonalBest;
            Player = result.Standing is { IsBand: false } solo ? solo.Slots[0].DisplayName : null;
            Rank = result.Standing?.Rank;
            Score = result.Standing?.Score;
            ExpertPercentage = result.Standing?.ExpertPercentage;
        }

        internal bool IsValid() => Rank.HasValue
            ? Rank > 0 && Score.HasValue && PersonalBest.HasValue
            : Reasons is { Count: > 0 } && !Reasons.Any(string.IsNullOrEmpty);
    }
}
