using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using YARG.Core.Replays;

namespace YARG.Leaderboards
{
    public static class ReplayDownload
    {
        private static readonly ReplayReadOptions ReadOptions = new()
        {
            RequireCurrentVersions = true,
            Limits = new ReplayReadLimits
            {
                MaxFileBytes = ReplaySubmission.MAX_REPLAY_BYTES,
                MaxHeaderBytes = 1024 * 1024,
                MaxStringBytes = 1024 * 1024,
                MaxPlayers = 32,
                MaxPresetsPerType = 32,
                MaxPauses = 16_384,
                MaxInputs = 2_000_000
            }
        };

        public static Task<ReplayInfo> DownloadAsync(Uri provider, Standing entry, string path, CancellationToken token) =>
            DownloadAsync(provider, entry, path, token, null);

        internal static async Task<ReplayInfo> DownloadAsync(Uri provider, Standing entry, string path,
            CancellationToken token, HttpMessageHandler handler)
        {
            if (entry.ReplayUrl == null)
            {
                throw new InvalidOperationException("This standing has no replay link.");
            }

            // Public file requests never share a connection or credentials with account requests.
            using var client = LeaderboardClient.CreateClient(provider, handler, TimeSpan.FromSeconds(60));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(client.Timeout);
            try
            {
                using var response = await client.GetAsync(entry.ReplayUrl, HttpCompletionOption.ResponseHeadersRead,
                    deadline.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK ||
                    !string.Equals(response.Content?.Headers.ContentType?.MediaType, "application/octet-stream",
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Expected a replay file.");
                }
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await LeaderboardClient.CopyBodyAsync(response.Content, file, ReadOptions.Limits.MaxFileBytes,
                        deadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The replay download timed out.", ex);
            }

            var (result, info, data) = ReplayIO.TryDeserialize(path, ReadOptions);
            token.ThrowIfCancellationRequested();
            // A provider may award a solo standing from a multiplayer performance.
            if (result != ReplayReadResult.Valid || !info.SongChecksum.Equals(entry.SongHash) ||
                data.PlayerCount == 0 || data.PlayerCount != info.Stats.Length ||
                !float.IsFinite(info.SongSpeed) || info.SongSpeed <= 0 ||
                !double.IsFinite(info.ReplayLength) || info.ReplayLength <= 0)
            {
                throw new InvalidDataException("Invalid or incompatible replay for this song.");
            }
            foreach (var frame in data.Frames)
            {
                double speed = frame.EngineParameters.SongSpeed;
                if (!double.IsFinite(speed) || speed <= 0)
                {
                    throw new InvalidDataException("Invalid replay speed.");
                }
                foreach (var input in frame.Inputs)
                {
                    if (!double.IsFinite(input.Time))
                    {
                        throw new InvalidDataException("Invalid replay input time.");
                    }
                }
            }
            foreach (var pause in info.Pauses)
            {
                if (!double.IsFinite(pause.PauseTime) || !double.IsFinite(pause.PauseLength) || pause.PauseLength < 0)
                {
                    throw new InvalidDataException("Invalid replay pause.");
                }
            }
            return info;
        }
    }
}
