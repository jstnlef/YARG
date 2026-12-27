using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using YARG.Core.Engine;
using YARG.Core.Replays;
using YARG.Leaderboards;
using YARG.Player;
using YARG.Replays;

namespace YARG.Menu.ScoreScreen
{
    public struct PlayerScoreCard
    {
        public bool  IsHighScore;
        public bool  IsReplay;

        public YargPlayer Player;
        public BaseStats  Stats;
    }

    // Profile IDs are local-only and follow replay slot order, including guests.
    public sealed class LeaderboardPerformance
    {
        public IReadOnlyList<Guid> ProfileIds { get; }
        private readonly Func<IReadOnlyList<Guid>, SubmissionTarget, ReplaySubmission, Task> _enqueue;
        private readonly Queue<(SubmissionTarget Target, ReplaySubmission Submission)> _pending = new();

        internal Uri NextProvider => _pending.Count > 0 ? _pending.Peek().Target.Provider : null;

        internal LeaderboardPerformance(Guid[] profiles,
            Func<IReadOnlyList<Guid>, SubmissionTarget, ReplaySubmission, Task> enqueue)
        {
            ProfileIds = Array.AsReadOnly(profiles);
            _enqueue = enqueue;
        }

        internal void Add(SubmissionTarget target, ReplaySubmission submission)
        {
            if (target.Mode == SubmissionMode.Automatic)
            {
                _ = _enqueue(ProfileIds, target, submission);
            }
            else if (target.Mode == SubmissionMode.Ask)
            {
                _pending.Enqueue((target, submission));
            }
        }

        internal void Resolve(Uri provider, bool accepted, LeaderboardSettings settings)
        {
            if (provider == null || provider != NextProvider)
            {
                return;
            }

            var (target, submission) = _pending.Dequeue();
            if (accepted && target.IsCurrent(settings, ProfileIds))
            {
                _ = _enqueue(ProfileIds, target, submission);
            }
        }

        internal void DiscardPending() => _pending.Clear();
    }

    public struct ScoreScreenStats
    {
        public PlayerScoreCard[] PlayerScores;

        public int BandStars;
        public int BandScore;

        public double MeanAverageOffset;

#nullable enable
        public ReplayInfo? ReplayInfo;
        public LeaderboardPerformance? LeaderboardPerformance;
        public bool? ReplayWasConsistent;
#nullable disable
    }
}
