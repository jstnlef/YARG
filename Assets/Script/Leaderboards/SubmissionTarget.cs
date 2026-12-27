using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace YARG.Leaderboards
{
    // Preferences and ownership at song start. Tokens are resolved separately at upload time.
    public sealed class SubmissionTarget
    {
        public Uri Provider { get; }
        public SubmissionMode Mode { get; }
        public bool PublishReplay { get; }
        public IReadOnlyList<string> AccountIds { get; }

        [JsonProperty] internal IReadOnlyList<Guid?> ConsentIds { get; }

        [JsonConstructor]
        internal SubmissionTarget(Uri provider, SubmissionMode mode, string[] accountIds, Guid?[] consentIds,
            bool publishReplay)
        {
            Provider = LeaderboardSettings.NormalizeAddress(provider);
            Mode = mode;
            PublishReplay = publishReplay;
            AccountIds = Array.AsReadOnly(accountIds);
            ConsentIds = Array.AsReadOnly(consentIds);
        }

        public bool IsCurrent(LeaderboardSettings settings, IReadOnlyList<Guid> profiles)
        {
            // A change before approval must never turn a prompt into automatic sharing.
            return settings.GetSubmissionMode(Provider, profiles) == Mode &&
                HasConsent(settings, profiles, queued: false);
        }

        internal bool HasConsent(LeaderboardSettings settings, IReadOnlyList<Guid> profiles, bool queued)
        {
            if (Mode is not (SubmissionMode.Ask or SubmissionMode.Automatic) ||
                profiles.Count != AccountIds.Count || profiles.Count != ConsentIds.Count)
            {
                return false;
            }
            for (int i = 0; i < profiles.Count; i++)
            {
                // An approved guest slot stays anonymous even if the person later links an account.
                if (queued && AccountIds[i] == null && ConsentIds[i] == null && !PublishReplay)
                {
                    continue;
                }
                var link = settings.FindLink(Provider, profiles[i]);
                if (link?.Submissions == SubmissionMode.Off || link?.Account.AccountId != AccountIds[i] ||
                    link?.ConsentFor(PublishReplay) != ConsentIds[i] || (PublishReplay && link?.PublishReplays != true))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
