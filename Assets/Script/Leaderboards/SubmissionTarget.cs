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
            if (Mode is not (SubmissionMode.Ask or SubmissionMode.Automatic) ||
                profiles.Count != AccountIds.Count || profiles.Count != ConsentIds.Count ||
                settings.GetSubmissionMode(Provider, profiles) != Mode)
            {
                return false;
            }
            for (int i = 0; i < profiles.Count; i++)
            {
                var link = settings.FindLink(Provider, profiles[i]);
                if (link?.Account.AccountId != AccountIds[i] || link?.ConsentFor(PublishReplay) != ConsentIds[i] ||
                    (PublishReplay && link?.PublishReplays != true))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
