using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using YARG.Core.Song;

namespace YARG.Leaderboards
{
    public sealed class SubmissionReceipt
    {
        [JsonRequired] public string SubmissionId { get; private set; }
        [JsonRequired] public HashWrapper SongHash { get; private set; }
        [JsonRequired] public IReadOnlyList<SubmissionResult> Results { get; private set; }

        internal void Validate(ReplaySubmission submission, ProviderInfo provider)
        {
            if (SubmissionId.Length == 0 || !SongHash.Equals(submission.SongHash) || Results.Count == 0)
            {
                throw new InvalidDataException("Invalid submission receipt.");
            }

            var targets = new HashSet<int?>();
            foreach (var result in Results)
            {
                if (result == null || !targets.Add(result.Slot) || !result.IsValid(submission, provider))
                {
                    throw new InvalidDataException("Invalid or repeated submission result.");
                }
            }
        }
    }

    public sealed class SubmissionResult
    {
        // Null denotes the entire band. Individual targets are zero-based replay slots.
        [JsonProperty(Required = Required.AllowNull)] public int? Slot { get; private set; }
        [JsonRequired] public string Outcome { get; private set; }
        [JsonProperty(Required = Required.DisallowNull)] public bool? PersonalBest { get; private set; }
        [JsonProperty(Required = Required.DisallowNull)] public Standing Standing { get; private set; }
        [JsonProperty(Required = Required.DisallowNull)] public IReadOnlyList<string> Reasons { get; private set; }

        internal bool IsValid(ReplaySubmission submission, ProviderInfo provider)
        {
            var accounts = submission.AccountIds;
            if (Slot.HasValue ? Slot < 0 || Slot >= accounts.Count : accounts.Count < 2)
            {
                return false;
            }
            if (Outcome == "rejected")
            {
                return !PersonalBest.HasValue && Standing == null && Reasons is { Count: > 0 } &&
                    Reasons.All(reason => !string.IsNullOrEmpty(reason));
            }
            if (Outcome != "credited" || !PersonalBest.HasValue || Reasons != null || Standing == null ||
                !Standing.SongHash.Equals(submission.SongHash) || !Standing.IsValid())
            {
                return false;
            }

            if (Slot.HasValue)
            {
                // A provider may credit several individual results to a single uploader.
                return !Standing.IsBand && accounts.Contains(Standing.Slots[0].AccountId) &&
                    (provider.EnginePresets.Count == 0 || provider.EnginePresets.Contains(Standing.EnginePreset));
            }

            // An earlier band best can have a different slot order. Preserve every account and guest.
            return Standing.IsBand && Standing.Slots.Count == accounts.Count &&
                Standing.Slots.Select(slot => slot.AccountId).OrderBy(id => id, StringComparer.Ordinal)
                    .SequenceEqual(accounts.OrderBy(id => id, StringComparer.Ordinal));
        }
    }
}
