using System;
using System.Collections.Generic;

namespace YARG.Leaderboards
{
    // Preferences and ownership at song start. Tokens are resolved separately at upload time.
    public sealed class SubmissionTarget
    {
        public Uri Provider { get; }
        public SubmissionMode Mode { get; }
        public IReadOnlyList<string> AccountIds { get; }

        internal SubmissionTarget(Uri provider, SubmissionMode mode, string[] accounts)
        {
            Provider = provider;
            Mode = mode;
            AccountIds = Array.AsReadOnly(accounts);
        }

        public bool IsCurrent(LeaderboardSettings settings, IReadOnlyList<Guid> profiles)
        {
            if (profiles.Count != AccountIds.Count || settings.GetSubmissionMode(Provider, profiles) != Mode)
            {
                return false;
            }
            for (int i = 0; i < profiles.Count; i++)
            {
                if (settings.FindLink(Provider, profiles[i])?.Account.AccountId != AccountIds[i])
                {
                    return false;
                }
            }
            return true;
        }
    }
}
