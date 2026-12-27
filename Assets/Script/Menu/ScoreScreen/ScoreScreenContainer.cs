using System;
using System.Collections.Generic;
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
    public sealed class LeaderboardPerformance : IDisposable
    {
        private readonly SubmissionQueue _queue;
        private readonly Queue<(SubmissionTarget Target, ReplaySubmission Submission)> _pending = new();
        private readonly Dictionary<Guid, (Uri Provider, SubmissionStatus Status)> _results = new();

        public IReadOnlyList<Guid> ProfileIds { get; }
        internal IReadOnlyCollection<(Uri Provider, SubmissionStatus Status)> Results => _results.Values;
        internal Uri NextProvider => _pending.Count > 0 ? _pending.Peek().Target.Provider : null;
        internal bool NextReplayPublic => _pending.Count > 0 && _pending.Peek().Target.PublishReplay;
        internal event Action Changed;

        internal LeaderboardPerformance(Guid[] profiles, SubmissionQueue queue)
        {
            ProfileIds = Array.AsReadOnly(profiles);
            _queue = queue;
            _queue.Updated += Update;
        }

        public void Dispose()
        {
            _queue.Updated -= Update;
            _pending.Clear();
        }

        private void Update(Guid key, SubmissionStatus status)
        {
            // Older attempts for this same song and provider can finish during the score screen.
            if (!_results.TryGetValue(key, out var previous) || previous.Status.State == status.State ||
                previous.Status.State is SubmissionState.Completed or SubmissionState.Declined)
            {
                return;
            }
            _results[key] = (previous.Provider, status);
            Changed?.Invoke();
        }

        internal void Add(SubmissionTarget target, ReplaySubmission submission)
        {
            _results.Add(submission.Key, (target.Provider, new SubmissionStatus(SubmissionState.AwaitingConsent)));
            if (target.Mode == SubmissionMode.Automatic)
            {
                _ = _queue.EnqueueAsync(ProfileIds, target, submission);
            }
            else
            {
                _pending.Enqueue((target, submission));
            }
        }

        internal void Resolve(Uri provider, bool accepted)
        {
            if (provider == null || provider != NextProvider)
            {
                return;
            }

            var (target, submission) = _pending.Dequeue();
            if (accepted)
            {
                _ = _queue.EnqueueAsync(ProfileIds, target, submission);
            }
            else
            {
                Update(submission.Key, new SubmissionStatus(SubmissionState.Skipped));
            }
        }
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
