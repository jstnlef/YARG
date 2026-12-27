using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using YARG.Core.Logging;
using YARG.Core.Replays;
using YARG.Leaderboards;
using YARG.Menu.ScoreScreen;
using YARG.Settings;

namespace YARG.Gameplay
{
    public partial class GameManager
    {
        private Guid[] _submissionProfiles;
        private List<SubmissionTarget> _submissionTargets;
        private byte[] _scoringChart;

        private void PrepareSubmissions()
        {
            if (IsPractice || ReplayInfo != null || GlobalVariables.State.PlayingWithReplay)
            {
                return;
            }

            try
            {
                var settings = SettingsManager.Settings.Leaderboards;
                if (!settings.HasSubmissionPreferences)
                {
                    return;
                }

                // SaveReplay omits bots. Never present a bot-assisted band as a human-only performance.
                var players = YargPlayers.Where(player => !player.SittingOut).ToArray();
                if (players.Any(player => player.IsReplay || player.Profile.IsBot))
                {
                    return;
                }

                var profiles = players.Select(player => player.Profile.Id).ToArray();
                var targets = settings.CaptureTargets(profiles);
                if (targets.Count > 0)
                {
                    _submissionProfiles = profiles;
                    _submissionTargets = targets;
                }
            }
            catch (Exception ex)
            {
                YargLogger.LogException(ex, "Could not prepare leaderboard submissions. Continuing locally.");
            }
        }

        // Runs on the chart-loading worker before censorship or gameplay modifiers touch the chart.
        private void CaptureScoringChart()
        {
            if (_submissionTargets == null)
            {
                return;
            }
            try
            {
                _scoringChart = ScoringChartIO.Serialize(Chart);
            }
            catch (Exception ex)
            {
                YargLogger.LogException(ex, "Could not export the scoring chart. Continuing locally.");
            }
        }

        // Only EndSong calls this. A manual pause-menu save must never consume the attempt.
        private LeaderboardPerformance CompleteSubmissions(ReplayInfo replay, string gameVersion,
            Func<IReadOnlyList<Guid>, SubmissionTarget, ReplaySubmission, Task> enqueue)
        {
            var chart = _scoringChart;
            _scoringChart = null;
            if (chart == null || replay == null || PlayerHasFailed || !replay.SongChecksum.Equals(Song.Hash) ||
                replay.Stats.Length != _submissionProfiles.Length)
            {
                return null;
            }

            try
            {
                // Use the actual replay writer's player order. Replay profiles do not serialize local IDs.
                if (_players.Any(p => !p.IsActive || p.IsBot || p.Player.IsReplay) ||
                    !_players.Select(p => p.Player.Profile.Id).SequenceEqual(_submissionProfiles))
                {
                    return null;
                }

                var settings = SettingsManager.Settings.Leaderboards;
                _submissionTargets.RemoveAll(target => !target.IsCurrent(settings, _submissionProfiles));
                if (_submissionTargets.Count == 0)
                {
                    return null;
                }

                if (new FileInfo(replay.FilePath).Length > ReplaySubmission.MAX_REPLAY_BYTES)
                {
                    return null;
                }
                var bytes = File.ReadAllBytes(replay.FilePath);
                var metadata = SongDisplayMetadata.FromSong(Song);
                var performance = new LeaderboardPerformance(_submissionProfiles, enqueue);
                foreach (var target in _submissionTargets)
                {
                    performance.Add(target, new ReplaySubmission(target.Provider, Guid.NewGuid(), replay.SongChecksum,
                        target.AccountIds, bytes, chart, gameVersion, metadata));
                }
                return performance;
            }
            catch (Exception ex)
            {
                YargLogger.LogException(ex, "Could not prepare the saved performance for leaderboards.");
                return null;
            }
        }
    }
}
